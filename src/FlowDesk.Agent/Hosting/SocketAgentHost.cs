using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using FlowDesk.Agent.Logging;
using FlowDesk.Agent.Routines;
using FlowDesk.Agent.Search;
using FlowDesk.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowDesk.Agent.Hosting;

public sealed class SocketAgentHostOptions
{
    /// <summary>
    /// WebSocket address of the server, e.g. <c>wss://agents.example.com</c>. When it has no path,
    /// <see cref="AgentSocketProtocol.DefaultPath"/> is used.
    /// </summary>
    public required string ServerUrl { get; init; }

    /// <summary>Pairing token issued by the server for this computer, sent as a bearer token.</summary>
    public required string DeviceToken { get; init; }

    public string MachineName { get; init; } = Environment.MachineName;

    /// <summary>Delay before the first reconnect attempt; doubles up to <see cref="MaxReconnectDelay"/>.</summary>
    public TimeSpan ReconnectDelay { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan MaxReconnectDelay { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Test hook for socket options (proxy, certificates, ...).</summary>
    public Action<ClientWebSocketOptions>? ConfigureSocket { get; init; }

    /// <summary>
    /// Settings changed on this computer before the server sent any, carried in each hello until it does (so the
    /// server can keep them as this computer's own). Null once the server has sent settings, or when nothing changed.
    /// </summary>
    public ComputerSettings? LocalSettings { get; init; }

    /// <summary>A setting from the server that could not be used, reported in the status (null when none).</summary>
    public string? SettingsProblem { get; init; }
}

/// <summary>
/// Connects to the server over a plain WebSocket (<see cref="AgentSocketProtocol"/>), runs tasks one
/// at a time, streams progress (including screenshots) and relays the agent's questions and
/// approval requests to the server, which shows them in its chat.
/// </summary>
public sealed class SocketAgentHost : IAgentHost, IUserInteraction
{
    private const int UnauthorizedCloseCode = 4401;

    private readonly SocketAgentHostOptions _options;
    private readonly ComputerUseAgent _agent;
    private readonly IApplicationLauncher _launcher;
    private readonly ILogger _logger;
    private readonly Uri _uri;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Lock _gate = new();
    private readonly Channel<SocketMessage> _outbox = Channel.CreateUnbounded<SocketMessage>(); // not SingleReader: DisposeAsync reads Count
    private readonly ConcurrentDictionary<string, PendingQuestion> _pending = new();

    private SocketMessage? _carry;
    private Task? _runLoop;
    private Task? _currentRun;
    private RunningTask? _current;
    private CancellationTokenSource? _currentCts;
    private ClientWebSocket? _socket;
    private readonly IDisposable _tokenSecret;

    private readonly WebSearcher? _searcher;
    private readonly WebRoutineRunner? _routines;
    private readonly IWebRunRecorder? _webRecorder;

    /// <param name="searcher">Answers web searches the server sends, beside any task; null when this FlowDesk does not search.</param>
    /// <param name="routines">Runs and learns web routines the server sends, beside any task; null when this FlowDesk does not.</param>
    /// <param name="webRecorder">Records each web search and web routine (when recording is on); null when off.</param>
    public SocketAgentHost(SocketAgentHostOptions options, ComputerUseAgent agent, IApplicationLauncher launcher, ILogger<SocketAgentHost>? logger = null,
        WebSearcher? searcher = null, WebRoutineRunner? routines = null, IWebRunRecorder? webRecorder = null)
    {
        _webRecorder = webRecorder;
        _searcher = searcher;
        _routines = routines;
        _options = options;
        _agent = agent;
        _launcher = launcher;
        _logger = logger ?? NullLogger<SocketAgentHost>.Instance;
        _uri = BuildUri(options.ServerUrl, options.MachineName);
        _tokenSecret = LogSecrets.Register(options.DeviceToken); // never written to the log, even inside error messages
    }

    public ConnectionState State { get; private set; } = ConnectionState.Disconnected;

    /// <summary>The server refused this computer's pairing, so FlowDesk stopped trying: it needs a new pairing key.</summary>
    public bool PairingRefused { get; private set; }
    public string? StateMessage { get; private set; }
    public RunningTask? CurrentTask { get { lock (_gate) return _current; } }

    public event Action<ConnectionState, string?>? ConnectionStateChanged;
    public event Action<RunningTask>? TaskStarted;
    public event Action<TaskProgress>? ProgressReported;
    public event Action<TaskResult>? TaskFinished;

    /// <summary>Raised when a web search or web routine starts, with each line of what it does, and when it ends. Raised on
    /// the run's own thread: handlers must not wait for this host.</summary>
    public event Action<WebRunStarted>? WebRunStarted;
    public event Action<WebRunProgress>? WebRunProgressed;
    public event Action<WebRunFinished>? WebRunFinished;

    /// <summary>Raised when the agent asks the chat something, and with null when it has its answer.</summary>
    public event Action<UserInputRequest?>? WaitingForUser;

    /// <summary>Raised when the server sends the settings this computer should use (on every connect, and on each
    /// change on the admin page). Raised on the connection's thread: handlers must not wait for this host.</summary>
    public event Action<ComputerSettings>? SettingsReceived;

    public static Uri BuildUri(string serverUrl, string machineName)
    {
        if (!Uri.TryCreate(serverUrl?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("ws" or "wss"))
            throw new ArgumentException("The server address must start with ws:// or wss://.", nameof(serverUrl));

        var builder = new UriBuilder(uri);
        if (string.IsNullOrEmpty(builder.Path) || builder.Path == "/") builder.Path = AgentSocketProtocol.DefaultPath;
        var machine = $"{AgentSocketProtocol.MachineNameQueryKey}={Uri.EscapeDataString(machineName)}";
        builder.Query = string.IsNullOrEmpty(builder.Query) ? machine : builder.Query.TrimStart('?') + "&" + machine;
        return builder.Uri;
    }

    public Task StartAsync()
    {
        _runLoop = Task.Run(() => RunAsync(_lifetime.Token));
        return Task.CompletedTask;
    }

    public void CancelCurrentTask()
    {
        lock (_gate) _currentCts?.Cancel();
    }

    public Task WhenIdleAsync() { lock (_gate) return _currentRun ?? Task.CompletedTask; }

    // ---- connection ---------------------------------------------------------------------------

    private async Task RunAsync(CancellationToken ct)
    {
        var delay = _options.ReconnectDelay;
        var display = _options.ServerUrl.TrimEnd('/');

        while (!ct.IsCancellationRequested)
        {
            using var socket = new ClientWebSocket();
            socket.Options.SetRequestHeader("Authorization", "Bearer " + _options.DeviceToken);
            socket.Options.CollectHttpResponseDetails = true;
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            _options.ConfigureSocket?.Invoke(socket.Options);

            try
            {
                SetState(ConnectionState.Connecting, $"Connecting to {display}…");
                await socket.ConnectAsync(_uri, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (socket.HttpStatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                StopUnauthorized(ex);
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not connect to {Server}", display);
                SetState(ConnectionState.Disconnected, $"{ex.Message} Retrying in {delay.TotalSeconds:0}s.");
                if (!await DelayAsync(delay, ct)) return;
                delay = Next(delay);
                continue;
            }

            delay = _options.ReconnectDelay;
            _socket = socket;
            SetState(ConnectionState.Connected, $"Connected to {display}.");

            using var connection = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var closeStatus = default(WebSocketCloseStatus?);
            try
            {
                await SendAsync(socket, new SocketMessage
                {
                    Type = AgentSocketProtocol.MessageTypes.Hello, Status = BuildStatus(), Settings = _options.LocalSettings,
                }, ct);
                // Web search's browser starts now, in the background, so the first search does not wait for it.
                if (_searcher is not null) _ = Task.Run(() => _searcher.WarmUpAsync(_lifetime.Token));

                // Questions still waiting for an answer survive reconnects; the server ignores duplicates.
                foreach (var pending in _pending.Values)
                    await SendAsync(socket, new SocketMessage { Type = AgentSocketProtocol.MessageTypes.InputRequest, Request = pending.Request }, ct);

                var sender = Task.Run(() => PumpOutboxAsync(socket, connection.Token));
                closeStatus = await ReceiveLoopAsync(socket, connection.Token);
                connection.Cancel();
                await sender;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                await CloseQuietlyAsync(socket);
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Connection to {Server} failed", display);
            }
            finally
            {
                connection.Cancel();
                _socket = null;
            }

            if (closeStatus is not null)
                _logger.LogInformation("The server closed the connection ({CloseStatus}: {Description})",
                    (int)closeStatus.Value, socket.CloseStatusDescription ?? "");

            if ((int?)closeStatus == UnauthorizedCloseCode)
            {
                StopUnauthorized(null);
                return;
            }

            SetState(ConnectionState.Reconnecting, $"Connection to {display} lost. Reconnecting…");
            if (!await DelayAsync(delay, ct)) return;
            delay = Next(delay);
        }
    }

    private void StopUnauthorized(Exception? ex)
    {
        // A revoked or wrong token will not start working by itself: stop and wait for new settings.
        _logger.LogWarning(ex, "The server rejected the pairing token for {Server}", _options.ServerUrl);
        PairingRefused = true;
        SetState(ConnectionState.Disconnected,
            "The server no longer accepts this computer's pairing. It may have been removed: pair it again on the server's FlowDesk admin page.");
    }

    private TimeSpan Next(TimeSpan delay) =>
        TimeSpan.FromTicks(Math.Min(_options.MaxReconnectDelay.Ticks, delay.Ticks * 2));

    private static async Task<bool> DelayAsync(TimeSpan delay, CancellationToken ct)
    {
        try { await Task.Delay(delay, ct); return true; }
        catch (OperationCanceledException) { return false; }
    }

    private async Task<WebSocketCloseStatus?> ReceiveLoopAsync(ClientWebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();

        while (!ct.IsCancellationRequested)
        {
            var result = await socket.ReceiveAsync(buffer, ct);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                await CloseQuietlyAsync(socket);
                return result.CloseStatus;
            }

            message.Write(buffer, 0, result.Count);
            if (!result.EndOfMessage) continue;

            if (result.MessageType == WebSocketMessageType.Text)
            {
                try
                {
                    var frame = JsonSerializer.Deserialize<SocketMessage>(message.GetBuffer().AsSpan(0, (int)message.Length), AgentSocketProtocol.JsonOptions);
                    if (frame is not null)
                    {
                        _logger.LogDebug("Received {Type}", frame.Type);
                        Dispatch(frame);
                    }
                }
                catch (JsonException ex)
                {
                    _logger.LogWarning(ex, "Ignoring a message the server sent that is not valid");
                }
            }
            message.SetLength(0);
        }

        return null;
    }

    private void Dispatch(SocketMessage frame)
    {
        switch (frame.Type)
        {
            case AgentSocketProtocol.MessageTypes.Start when frame.Task is not null:
                OnStartTask(frame.Task);
                break;
            case AgentSocketProtocol.MessageTypes.Cancel when frame.TaskId is not null:
                lock (_gate)
                {
                    if (_current?.TaskId == frame.TaskId)
                    {
                        _logger.LogInformation("The server cancelled task {TaskId}", frame.TaskId);
                        _currentCts?.Cancel();
                    }
                    else
                    {
                        _logger.LogDebug("Ignoring a cancel for task {TaskId}, which is not running", frame.TaskId);
                    }
                }
                break;
            case AgentSocketProtocol.MessageTypes.SearchStart when frame.Search is not null:
                // Its own lane: a search uses FlowDesk's hidden browser, not the screen, so it runs beside a task.
                _ = Task.Run(() => RunSearchAsync(frame.Search));
                break;
            case AgentSocketProtocol.MessageTypes.RoutineStart when frame.Routine is not null:
                // Its own lane too: a routine uses FlowDesk's hidden browser, not the screen.
                _ = Task.Run(() => RunRoutineAsync(frame.Routine));
                break;
            case AgentSocketProtocol.MessageTypes.RoutineCancel when frame.RunId is not null:
                if (_routineRuns.TryGetValue(frame.RunId, out var run))
                {
                    _logger.LogInformation("The server stopped web routine {RunId}", frame.RunId);
                    run.Cancel();
                }
                break;
            case AgentSocketProtocol.MessageTypes.SettingsApply when frame.Settings is not null:
                _logger.LogInformation("Received this computer's settings from the server");
                Guard.Raise(SettingsReceived, frame.Settings, _logger, "Applying the settings from the server");
                break;
            case AgentSocketProtocol.MessageTypes.Reply when frame.Reply is not null:
                if (_pending.TryGetValue(frame.Reply.RequestId, out var pending) && pending.Request.TaskId == frame.Reply.TaskId)
                {
                    _logger.LogInformation("Received the reply to question {RequestId} of task {TaskId}: {Reply}",
                        frame.Reply.RequestId, frame.Reply.TaskId, frame.Reply.Kind);
                    pending.Completion.TrySetResult(frame.Reply);
                }
                else
                {
                    _logger.LogWarning("Ignoring a reply to question {RequestId}, which is not waiting for one", frame.Reply.RequestId);
                }
                break;
            default:
                _logger.LogDebug("Ignoring message of type {Type}", frame.Type);
                break;
        }
    }

    private async Task PumpOutboxAsync(ClientWebSocket socket, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var next = _carry ?? await _outbox.Reader.ReadAsync(ct);
                _carry = next;
                await SendAsync(socket, next, ct);
                _carry = null;
                _logger.LogDebug("Sent {Type}", next.Type);
            }
        }
        catch (OperationCanceledException) { /* connection closing */ }
        catch (ChannelClosedException) { /* shutting down */ }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or InvalidOperationException)
        {
            // _carry keeps the message; it goes out first after the reconnect.
            _logger.LogDebug(ex, "Send failed; will retry after reconnecting");
        }
    }

    private static Task SendAsync(ClientWebSocket socket, SocketMessage message, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, AgentSocketProtocol.JsonOptions);
        return socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct);
    }

    private static async Task CloseQuietlyAsync(ClientWebSocket socket)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", timeout.Token);
        }
        catch { /* best effort */ }
    }

    private void Enqueue(SocketMessage message) => _outbox.Writer.TryWrite(message);

    // ---- tasks --------------------------------------------------------------------------------

    private void OnStartTask(ComputerUseTaskRequest request)
    {
        lock (_gate)
        {
            // The server may repeat a start after a reconnect: the task is already running.
            if (_current?.TaskId == request.TaskId)
            {
                _logger.LogDebug("Ignoring a repeated start for task {TaskId}, which is already running", request.TaskId);
                return;
            }

            if (_current is not null)
            {
                _logger.LogWarning("Rejected task {TaskId}: busy with task {CurrentTaskId}", request.TaskId, _current.TaskId);
                Enqueue(new SocketMessage
                {
                    Type = AgentSocketProtocol.MessageTypes.Result,
                    Result = new TaskResult
                    {
                        TaskId = request.TaskId,
                        Outcome = TaskOutcome.Rejected,
                        Summary = $"This computer is busy with task {_current.TaskId}.",
                        Metadata = request.Metadata,
                    },
                });
                return;
            }

            _logger.LogInformation("Received task {TaskId} ({Provider} {Model})", request.TaskId, request.Llm.Provider, request.Llm.Model);
            _current = new RunningTask(request.TaskId, request.Instructions, request.Application, request.Llm.Model, DateTimeOffset.Now);
            _currentCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            var running = _current;
            var token = _currentCts.Token;
            _currentRun = Task.Run(() => RunTaskAsync(request, running, token));
        }
    }

    private async Task RunTaskAsync(ComputerUseTaskRequest request, RunningTask running, CancellationToken ct)
    {
        Guard.Raise(TaskStarted, running, _logger, "Showing that the task started");
        SendStatus();

        var progress = new InlineProgress<TaskProgress>(p =>
        {
            Guard.Raise(ProgressReported, p, _logger, "Showing the task's progress");
            // Screenshots are only useful live; do not queue them up while offline.
            if (p.Kind == ProgressKind.Screenshot && State != ConnectionState.Connected) return;
            Enqueue(new SocketMessage { Type = AgentSocketProtocol.MessageTypes.Progress, Progress = p });
        });

        TaskResult result;
        try
        {
            result = await _agent.RunAsync(request, progress, ct, interaction: this);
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

        Guard.Raise(TaskFinished, result, _logger, "Showing the task's result");
        Enqueue(new SocketMessage { Type = AgentSocketProtocol.MessageTypes.Result, Result = result });
        SendStatus();
    }

    async Task<UserInputReply> IUserInteraction.AskAsync(UserInputRequest request, CancellationToken cancellationToken)
    {
        var pending = new PendingQuestion(request);
        _pending[request.RequestId] = pending;
        Guard.Raise(WaitingForUser, request, _logger, "Showing the question");
        try
        {
            Enqueue(new SocketMessage { Type = AgentSocketProtocol.MessageTypes.InputRequest, Request = request });
            _logger.LogInformation("Sent question {RequestId} of task {TaskId} to the chat; waiting for a reply", request.RequestId, request.TaskId);
            // Continue on the thread pool: a cancel arrives on the receive loop, which must not run the agent.
            return await pending.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        }
        finally
        {
            _pending.TryRemove(request.RequestId, out _);
            Guard.Raise(WaitingForUser, (UserInputRequest?)null, _logger, "Clearing the question");
        }
    }

    private readonly ConcurrentDictionary<string, CancellationTokenSource> _searchRuns = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _routineRuns = new();
    private readonly ConcurrentDictionary<string, bool> _stoppedHere = new();

    /// <summary>How many web searches and web routines are running now.</summary>
    public int ActiveWebRuns => _searchRuns.Count + _routineRuns.Count;

    /// <summary>
    /// Stops every web search and web routine running now (FlowDesk's Stop button). Each ends as stopped, and the
    /// server gets its result as usual.
    /// </summary>
    public int StopWebRuns()
    {
        var stopped = 0;
        foreach (var (id, run) in _searchRuns.Concat(_routineRuns))
        {
            _stoppedHere[id] = true;
            try { run.Cancel(); stopped++; }
            catch (ObjectDisposedException) { /* it has just ended */ }
        }
        if (stopped > 0) _logger.LogInformation("Stopping {Count} web run(s): Stop was pressed in FlowDesk", stopped);
        return stopped;
    }

    private async Task RunSearchAsync(WebSearchRequest request)
    {
        var id = request.SearchId;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        if (!_searchRuns.TryAdd(id, stop))
        {
            _logger.LogDebug("Ignoring a repeated start for web search {RunId}, which is already running", id);
            return;
        }
        using var scope = _logger.BeginScope("web search {Run}", WebRunText.ShortId(id));
        using var recording = StartRecording(WebRunKind.Search, id, new
        {
            request.SearchId, request.Query, request.MaxPages,
            Model = request.Llm is { } llm ? new { llm.Provider, llm.Model, llm.Endpoint } : null, // never the key
        });
        var started = DateTimeOffset.Now;
        WebSearchResult result;
        WebRunFinished? finished = null;
        try
        {
            Started(new WebRunStarted(id, WebRunKind.Search, WebRunText.OneLine(request.Query, 300), started));
            if (_searcher is null)
            {
                result = new WebSearchResult
                {
                    SearchId = id, Outcome = WebSearchOutcome.Failed, Answer = "Web search is not available in FlowDesk on this computer.",
                };
            }
            else
            {
                try
                {
                    result = await _searcher.SearchAsync(request, stop.Token, line => Line(WebRunKind.Search, id, line, recording));
                }
                catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
                {
                    return; // FlowDesk is closing
                }
                catch (OperationCanceledException)
                {
                    result = new WebSearchResult
                    {
                        SearchId = id, Outcome = WebSearchOutcome.Failed, Answer = "The search was stopped on the computer.",
                        Duration = DateTimeOffset.Now - started,
                    };
                }
            }
            var summary = WebRunSummary.Search(result);
            _logger.LogInformation("Web search ended: {Outcome} in {Seconds:0.0}s; {Summary}", result.Outcome,
                result.Duration.TotalSeconds, summary);
            recording.Finish(result.Outcome.ToString(), summary, result);
            finished = new WebRunFinished(id, WebRunKind.Search, result.Outcome.ToString(), summary, result.Duration);
        }
        finally
        {
            _searchRuns.TryRemove(id, out _);
            _stoppedHere.TryRemove(id, out _);
            if (finished is null) Ended(id, WebRunKind.Search, started);
        }
        // The server gets the result before the window shows it, so nothing waiting on the window can lose it.
        Enqueue(new SocketMessage { Type = AgentSocketProtocol.MessageTypes.SearchResult, SearchResult = result });
        Finished(finished!);
    }

    private async Task RunRoutineAsync(WebRoutineRequest request)
    {
        var id = request.RunId;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        if (!_routineRuns.TryAdd(id, stop))
        {
            _logger.LogDebug("Ignoring a repeated start for web routine {RunId}, which is already running", id);
            return;
        }
        using var scope = _logger.BeginScope("web routine {Run}", WebRunText.ShortId(id));
        var asked = WebRunText.OneLine(request.Prompt ?? request.Learn ?? request.Routine?.Name ?? request.Name, 300);
        var mode = !string.IsNullOrWhiteSpace(request.Prompt)
            ? request.Routine is null ? "first time: done with the model, and the steps are kept" : "done before: the learned steps run without the model"
            : !string.IsNullOrWhiteSpace(request.Learn) ? "learning a routine with the model" : "running a saved routine";
        using var recording = StartRecording(WebRunKind.Routine, id, new
        {
            request.RunId, request.Prompt, request.Learn, request.Name, request.Folder, request.Inputs, Mode = mode,
            Routine = request.Routine, // the learned steps the server sent, if any
            Model = request.Llm is { } llm ? new { llm.Provider, llm.Model, llm.Endpoint } : null, // never the key
        });
        // The routine's own tab takes a picture for the recording after each step (see WebPage).
        WebRunRecording.Current = recording is NullWebRunRecording ? null : recording;
        var started = DateTimeOffset.Now;
        WebRoutineResult result;
        WebRunFinished? finished = null;
        try
        {
            _logger.LogInformation("Web routine started ({Mode}), saving into {Folder}: {Request}", mode,
                _routines?.Options.DownloadFolder ?? "(none)", Sensitive.Text(asked));
            Started(new WebRunStarted(id, WebRunKind.Routine, asked, started));
            if (_routines is null)
            {
                result = new WebRoutineResult
                {
                    RunId = id, Outcome = WebRoutineOutcome.Failed, Message = "Web routines are not available in FlowDesk on this computer.",
                };
            }
            else
            {
                try
                {
                    result = await _routines.RunAsync(request, stop.Token, line =>
                    {
                        Line(WebRunKind.Routine, id, line, recording);
                        Enqueue(new SocketMessage
                        {
                            Type = AgentSocketProtocol.MessageTypes.RoutineProgress,
                            RoutineProgress = new WebRoutineProgress { RunId = id, Text = line.Length > 1000 ? line[..1000] + "…" : line },
                        });
                    });
                }
                catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
                {
                    return; // FlowDesk is closing
                }
                catch (OperationCanceledException)
                {
                    result = new WebRoutineResult { RunId = id, Outcome = WebRoutineOutcome.Cancelled, Message = "The routine was stopped." };
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Web routine {RunId} failed", id);
                    result = new WebRoutineResult { RunId = id, Outcome = WebRoutineOutcome.Failed, Message = $"The routine failed: {ex.Message}" };
                }
            }
            if (result.Outcome == WebRoutineOutcome.Cancelled && _stoppedHere.ContainsKey(id))
                result = WebRunSummary.With(result, "Stopped with Stop in FlowDesk on the computer. " + result.Message);
            var duration = result.Duration > TimeSpan.Zero ? result.Duration : DateTimeOffset.Now - started;
            var summary = WebRunSummary.Routine(result, duration);
            _logger.LogInformation("Web routine ended: {Outcome} in {Seconds:0}s, {Calls} model call(s), {Files} file(s){Folder}; {Message}",
                result.Outcome, duration.TotalSeconds, result.ModelCalls, result.Files.Count,
                result.Folder is { Length: > 0 } folder ? $" in {folder}" : "", Sensitive.Text(result.Message));
            recording.Finish(result.Outcome.ToString(), summary, result);
            finished = new WebRunFinished(id, WebRunKind.Routine, result.Outcome.ToString(), summary, duration);
        }
        finally
        {
            WebRunRecording.Current = null;
            _routineRuns.TryRemove(id, out _);
            _stoppedHere.TryRemove(id, out _);
            if (finished is null) Ended(id, WebRunKind.Routine, started);
        }
        Enqueue(new SocketMessage { Type = AgentSocketProtocol.MessageTypes.RoutineResult, RoutineResult = result });
        Finished(finished!);
    }

    private IWebRunRecording StartRecording(WebRunKind kind, string id, object request)
    {
        try { return _webRecorder?.Start(kind, id, request) ?? NullWebRunRecording.Instance; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not start recording the web run");
            return NullWebRunRecording.Instance;
        }
    }

    /// <summary>A line of a web run, to the window and the recording (the parts that do the work log it themselves).</summary>
    private void Line(WebRunKind kind, string id, string line, IWebRunRecording recording)
    {
        recording.Line(line);
        Guard.Raise(WebRunProgressed, new WebRunProgress(id, kind, WebRunText.OneLine(line, 1000)), _logger, "Showing the web run's progress");
    }

    private void Started(WebRunStarted run) => Guard.Raise(WebRunStarted, run, _logger, "Showing that the web run started");

    private void Finished(WebRunFinished run) => Guard.Raise(WebRunFinished, run, _logger, "Showing the web run's result");

    /// <summary>A run that ended without a result (FlowDesk closing or connecting again): the window must not show it as running.</summary>
    private void Ended(string id, WebRunKind kind, DateTimeOffset started)
    {
        _logger.LogInformation("Web {Kind} ended without a result: FlowDesk stopped its connection to the server", WebRunText.Name(kind));
        Finished(new WebRunFinished(id, kind, "Cancelled", "Ended: FlowDesk stopped its connection to the server (it was closing, or connecting again).",
            DateTimeOffset.Now - started));
    }

    private void SendStatus() => Enqueue(new SocketMessage { Type = AgentSocketProtocol.MessageTypes.Status, Status = BuildStatus() });

    private AgentStatus BuildStatus()
    {
        var current = CurrentTask;
        return new AgentStatus
        {
            MachineName = _options.MachineName,
            State = current is null ? AgentState.Idle : AgentState.Busy,
            CurrentTaskId = current?.TaskId,
            AgentVersion = AgentInfo.Version,
            Applications = _launcher.Applications.Select(a => a.Name).ToList(),
            // Names only (no paths), so the admin page can map the names people use to them.
            InstalledApplications = _launcher.Installed().Select(a => a.Name).Take(1000).ToList(),
            OnlyListedApplications = _launcher.OnlyListed,
            Platform = OperatingSystem.IsMacOS() ? "macos" : OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsLinux() ? "linux" : "other",
            Features = [.. _searcher is null ? Array.Empty<string>() : [AgentSocketProtocol.Features.WebSearch],
                        .. _routines is null ? Array.Empty<string>() : [AgentSocketProtocol.Features.WebRoutines, AgentSocketProtocol.Features.WebRoutinePrompts],
                        .. SettingsReceived is null ? Array.Empty<string>() : [AgentSocketProtocol.Features.ManagedSettings]],
            SettingsProblem = _options.SettingsProblem,
        };
    }

    private void SetState(ConnectionState state, string? message)
    {
        if (state != State || message != StateMessage)
            _logger.Log(state == ConnectionState.Disconnected ? LogLevel.Warning : LogLevel.Information,
                "Connection {State}: {Message}", state, message ?? "");
        State = state;
        StateMessage = message;
        Guard.Raise(ConnectionStateChanged, state, message, _logger, "Showing the connection state");
    }

    public async ValueTask DisposeAsync()
    {
        CancelCurrentTask();
        try { await WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* shutting down */ }

        // Give the final result a moment to reach the server.
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while ((_outbox.Reader.Count > 0 || _carry is not null) && _socket is not null && DateTime.UtcNow < deadline)
            await Task.Delay(50);

        if (_outbox.Reader.Count > 0 || _carry is not null)
            _logger.LogWarning("Stopping with {Count} messages the server has not received", _outbox.Reader.Count + (_carry is null ? 0 : 1));
        _outbox.Writer.TryComplete();
        _lifetime.Cancel();
        if (_runLoop is not null)
            await Task.WhenAny(_runLoop, Task.Delay(TimeSpan.FromSeconds(3)));
        _lifetime.Dispose();
        _logger.LogInformation("Stopped the connection to {Server}", _options.ServerUrl);
        _tokenSecret.Dispose();
    }

    private sealed class PendingQuestion(UserInputRequest request)
    {
        public UserInputRequest Request { get; } = request;
        public TaskCompletionSource<UserInputReply> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>Reports on the calling thread so ordering is preserved.</summary>
    private sealed class InlineProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
