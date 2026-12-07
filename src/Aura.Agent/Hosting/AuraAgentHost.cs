using System.Reflection;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Aura.Agent.Logging;
using Aura.Contracts;
using Microsoft.AspNetCore.Http.Connections.Client;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aura.Agent.Hosting;

public enum ConnectionState { Disconnected, Connecting, Connected, Reconnecting }

public sealed class AgentHostOptions
{
    /// <summary>Base URL of the web app, e.g. https://app.example.com.</summary>
    public required string ServerUrl { get; init; }

    /// <summary>Pairing token issued by the web app for this computer.</summary>
    public required string DeviceToken { get; init; }

    public string HubPath { get; init; } = AgentHubProtocol.DefaultHubPath;
    public string MachineName { get; init; } = Environment.MachineName;

    /// <summary>Test hook: lets tests route the connection through an in-memory server.</summary>
    public Action<HttpConnectionOptions>? ConfigureHttpConnection { get; init; }
}

/// <summary>A task as shown in the UI: the request without its credentials.</summary>
public sealed record RunningTask(string TaskId, string Instructions, string? Application, string Model, DateTimeOffset StartedAt);

/// <summary>
/// Keeps a SignalR connection open to the web app, receives tasks, runs them one at a time with
/// <see cref="ComputerUseAgent"/>, and streams progress and the final result back.
/// </summary>
public sealed class AuraAgentHost : IAgentHost
{
    private readonly AgentHostOptions _options;
    private readonly ComputerUseAgent _agent;
    private readonly IApplicationLauncher _launcher;
    private readonly ILogger _logger;
    private readonly HubConnection _connection;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Lock _gate = new();

    private readonly Channel<Func<Task>> _outbox = Channel.CreateUnbounded<Func<Task>>(new UnboundedChannelOptions { SingleReader = true });
    private Task? _outboxPump;
    private Task? _connectLoop;
    private Task? _currentRun;
    private RunningTask? _current;
    private CancellationTokenSource? _currentCts;
    private readonly IDisposable _tokenSecret;

    public AuraAgentHost(AgentHostOptions options, ComputerUseAgent agent, IApplicationLauncher launcher, ILogger<AuraAgentHost>? logger = null)
    {
        _options = options;
        _agent = agent;
        _launcher = launcher;
        _logger = logger ?? NullLogger<AuraAgentHost>.Instance;
        _tokenSecret = LogSecrets.Register(options.DeviceToken); // never written to the log, even inside error messages

        var hubUrl = new Uri(new Uri(options.ServerUrl.TrimEnd('/') + "/"), options.HubPath.TrimStart('/'));
        var query = $"?{AgentHubProtocol.MachineNameQueryKey}={Uri.EscapeDataString(options.MachineName)}";

        _connection = new HubConnectionBuilder()
            .WithUrl(new Uri(hubUrl + query), http =>
            {
                http.AccessTokenProvider = () => Task.FromResult<string?>(options.DeviceToken);
                options.ConfigureHttpConnection?.Invoke(http);
            })
            .AddJsonProtocol(json => json.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()))
            .WithAutomaticReconnect(new ForeverRetryPolicy())
            .Build();

        _connection.On<ComputerUseTaskRequest>(AgentHubProtocol.ClientMethods.StartTask, OnStartTask);
        _connection.On<string>(AgentHubProtocol.ClientMethods.CancelTask, OnCancelTask);

        _connection.Reconnecting += ex =>
        {
            SetState(ConnectionState.Reconnecting, ex?.Message ?? "Connection lost. Reconnecting…");
            return Task.CompletedTask;
        };
        _connection.Reconnected += async _ =>
        {
            SetState(ConnectionState.Connected, "Reconnected.");
            await SendStatusAsync();
        };
        _connection.Closed += ex =>
        {
            if (!_lifetime.IsCancellationRequested)
            {
                SetState(ConnectionState.Disconnected, ex?.Message ?? "Disconnected.");
                _connectLoop = Task.Run(() => ConnectLoopAsync(_lifetime.Token));
            }
            return Task.CompletedTask;
        };
    }

    public ConnectionState State { get; private set; } = ConnectionState.Disconnected;
    public string? StateMessage { get; private set; }
    public RunningTask? CurrentTask { get { lock (_gate) return _current; } }

    public event Action<ConnectionState, string?>? ConnectionStateChanged;
    public event Action<RunningTask>? TaskStarted;
    public event Action<TaskProgress>? ProgressReported;
    public event Action<TaskResult>? TaskFinished;

    public static string AgentVersion { get; } =
        typeof(AuraAgentHost).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";

    /// <summary>Starts connecting in the background; retries until the server is reachable.</summary>
    public Task StartAsync()
    {
        _outboxPump = Task.Run(PumpOutboxAsync);
        _connectLoop = Task.Run(() => ConnectLoopAsync(_lifetime.Token));
        return Task.CompletedTask;
    }

    /// <summary>Stops the running task (from the tray menu, the window, or a hotkey).</summary>
    public void CancelCurrentTask()
    {
        lock (_gate) _currentCts?.Cancel();
    }

    /// <summary>Waits for the running task, if any, to finish. Mainly for tests.</summary>
    public Task WhenIdleAsync() { lock (_gate) return _currentRun ?? Task.CompletedTask; }

    private async Task ConnectLoopAsync(CancellationToken ct)
    {
        var delay = TimeSpan.FromSeconds(2);
        while (!ct.IsCancellationRequested && _connection.State == HubConnectionState.Disconnected)
        {
            try
            {
                SetState(ConnectionState.Connecting, $"Connecting to {_options.ServerUrl}…");
                await _connection.StartAsync(ct);
                SetState(ConnectionState.Connected, $"Connected to {_options.ServerUrl}.");
                await SendStatusAsync();
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (IsUnauthorized(ex))
            {
                // A revoked or wrong token will not start working by itself: stop and wait for new settings.
                SetState(ConnectionState.Disconnected,
                    "The web app no longer accepts this computer's pairing. It may have been removed: pair it again from the web app.");
                _logger.LogWarning("The server rejected the pairing token for {Server}", _options.ServerUrl);
                return;
            }
            catch (Exception ex)
            {
                var reason = ex.Message;
                SetState(ConnectionState.Disconnected, $"{reason} Retrying in {delay.TotalSeconds:0}s.");
                _logger.LogWarning(ex, "Could not connect to {Server}", _options.ServerUrl);
                try { await Task.Delay(delay, ct); } catch (OperationCanceledException) { return; }
                delay = TimeSpan.FromSeconds(Math.Min(60, delay.TotalSeconds * 2));
            }
        }
    }

    private void OnStartTask(ComputerUseTaskRequest request)
    {
        lock (_gate)
        {
            if (_current is not null)
            {
                _logger.LogWarning("Rejected task {TaskId}: busy with task {CurrentTaskId}", request.TaskId, _current.TaskId);
                Enqueue(() => _connection.InvokeAsync(AgentHubProtocol.ServerMethods.ReportResult, new TaskResult
                {
                    TaskId = request.TaskId,
                    Outcome = TaskOutcome.Rejected,
                    Summary = $"This computer is busy with task {_current.TaskId}.",
                    Metadata = request.Metadata,
                }));
                return;
            }

            _logger.LogInformation("Received task {TaskId} ({Provider} {Model})", request.TaskId, request.Llm.Provider, request.Llm.Model);
            _current = new RunningTask(request.TaskId, request.Instructions, request.Application, request.Llm.Model, DateTimeOffset.Now);
            _currentCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _currentRun = Task.Run(() => RunTaskAsync(request, _current, _currentCts.Token));
        }
    }

    private void OnCancelTask(string taskId)
    {
        lock (_gate)
        {
            if (_current?.TaskId == taskId)
            {
                _logger.LogInformation("The server cancelled task {TaskId}", taskId);
                _currentCts?.Cancel();
            }
            else
            {
                _logger.LogDebug("Ignoring a cancel for task {TaskId}, which is not running", taskId);
            }
        }
    }

    private async Task RunTaskAsync(ComputerUseTaskRequest request, RunningTask running, CancellationToken ct)
    {
        TaskStarted?.Invoke(running);
        await SendStatusAsync();

        var progress = new InlineProgress<TaskProgress>(p =>
        {
            ProgressReported?.Invoke(p);
            Enqueue(() => _connection.InvokeAsync(AgentHubProtocol.ServerMethods.ReportProgress, p));
        });

        TaskResult result;
        try
        {
            result = await _agent.RunAsync(request, progress, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Task {TaskId} stopped with an unexpected error", request.TaskId);
            result = new TaskResult { TaskId = request.TaskId, Outcome = TaskOutcome.Failed, Summary = ex.Message, Metadata = request.Metadata };
        }

        lock (_gate)
        {
            _current = null;
            _currentCts?.Dispose();
            _currentCts = null;
        }

        TaskFinished?.Invoke(result);
        Enqueue(() => _connection.InvokeAsync(AgentHubProtocol.ServerMethods.ReportResult, result));
        await SendStatusAsync();
    }

    private Task SendStatusAsync()
    {
        var current = CurrentTask;
        var status = new AgentStatus
        {
            MachineName = _options.MachineName,
            State = current is null ? AgentState.Idle : AgentState.Busy,
            CurrentTaskId = current?.TaskId,
            AgentVersion = AgentVersion,
            Applications = _launcher.Applications.Select(a => a.Name).ToList(),
        };
        Enqueue(() => _connection.InvokeAsync(AgentHubProtocol.ServerMethods.ReportStatus, status));
        return Task.CompletedTask;
    }

    /// <summary>Messages go out one at a time, in order, and wait out short disconnections.</summary>
    private void Enqueue(Func<Task> send) => _outbox.Writer.TryWrite(send);

    private async Task PumpOutboxAsync()
    {
        await foreach (var send in _outbox.Reader.ReadAllAsync())
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    if (_connection.State != HubConnectionState.Connected)
                        throw new InvalidOperationException("Not connected.");
                    await send();
                    break;
                }
                catch (Exception ex) when (attempt < 30 && !_lifetime.IsCancellationRequested)
                {
                    _logger.LogDebug(ex, "Send failed, retrying");
                    try { await Task.Delay(TimeSpan.FromSeconds(2), _lifetime.Token); } catch (OperationCanceledException) { return; }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Dropping a message to the server after repeated failures");
                    break;
                }
            }
        }
    }

    private void SetState(ConnectionState state, string? message)
    {
        if (state != State || message != StateMessage)
            _logger.Log(state == ConnectionState.Disconnected ? LogLevel.Warning : LogLevel.Information,
                "Connection {State}: {Message}", state, message ?? "");
        State = state;
        StateMessage = message;
        ConnectionStateChanged?.Invoke(state, message);
    }

    public async ValueTask DisposeAsync()
    {
        CancelCurrentTask();
        try { await WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* shutting down */ }

        // Give the final result a moment to reach the server.
        _outbox.Writer.TryComplete();
        if (_outboxPump is not null)
            await Task.WhenAny(_outboxPump, Task.Delay(TimeSpan.FromSeconds(3)));

        _lifetime.Cancel();
        await _connection.DisposeAsync();
        _lifetime.Dispose();
        _logger.LogInformation("Stopped the connection to {Server}", _options.ServerUrl);
        _tokenSecret.Dispose();
    }

    internal static bool IsUnauthorized(Exception? ex) =>
        ex is HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized } ||
        ex?.InnerException is HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized };

    /// <summary>
    /// Reconnects forever after network trouble, but gives up at once if the pairing was revoked,
    /// so the connection closes and the reconnect loop can tell the user why.
    /// </summary>
    private sealed class ForeverRetryPolicy : IRetryPolicy
    {
        public TimeSpan? NextRetryDelay(RetryContext context) => IsUnauthorized(context.RetryReason)
            ? null
            : TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, Math.Min(context.PreviousRetryCount, 5))));
    }

    /// <summary>Unlike <see cref="Progress{T}"/>, reports on the calling thread so ordering is preserved.</summary>
    private sealed class InlineProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
