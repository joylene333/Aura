using Aura.Agent;
using Aura.Agent.Hosting;
using Aura.Agent.Windows;
using Aura.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aura.Services;

/// <summary>
/// Owns the <see cref="AuraAgentHost"/> for the current settings and rebuilds it when the
/// settings change. Its events fire on background threads.
/// </summary>
public sealed class AgentRuntime : IAsyncDisposable
{
    private readonly IComputer _computer;
    private readonly ILoggerFactory _loggers;
    private readonly ILogger _log;
    private IAgentHost? _host;
    private IScreenOverlay? _overlay;
    private readonly IUiAutomation? _uiAutomation;

    /// <summary>Where task recordings go when "Record each task" is on.</summary>
    public static string RecordingsDirectory { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Aura", "recordings");

    public AgentRuntime(ILoggerFactory? loggers = null)
    {
        _loggers = loggers ?? NullLoggerFactory.Instance;
        _log = _loggers.CreateLogger<AgentRuntime>();
        if (OperatingSystem.IsWindows())
        {
            WindowsComputer.EnsureDpiAwareness();
            _computer = new WindowsComputer();
            _uiAutomation = new WindowsUiAutomation(_loggers.CreateLogger<WindowsUiAutomation>());
        }
        else
        {
            _log.LogWarning("This is not Windows: Aura can connect, but tasks will fail because it cannot control this screen");
            _computer = new UnsupportedComputer();
        }
    }

    public event Action<ConnectionState, string?>? ConnectionStateChanged;
    public event Action<RunningTask>? TaskStarted;
    public event Action<TaskProgress>? ProgressReported;
    public event Action<TaskResult>? TaskFinished;

    /// <summary>The running task asked the web app's chat something (null once it has the answer).</summary>
    public event Action<UserInputRequest?>? WaitingForUser;

    public bool IsBusy => _host?.CurrentTask is not null;

    public async Task ApplyAsync(AuraSettings settings)
    {
        await StopAsync();

        if (!settings.IsPaired)
        {
            _log.LogInformation("Not paired yet: waiting for a server address and pairing token");
            ConnectionStateChanged?.Invoke(ConnectionState.Disconnected, "Not paired yet. Enter the server address and pairing token in Settings.");
            return;
        }

        var launcher = new AllowListApplicationLauncher(settings.Applications, _loggers.CreateLogger<AllowListApplicationLauncher>());
        var agentLogger = _loggers.CreateLogger<ComputerUseAgent>();

        // With an allow-list, Aura may only click and type inside those applications.
        IWindowGuard? guard = OperatingSystem.IsWindows() && settings.Applications.Count > 0
            ? new WindowsWindowGuard(settings.Applications, _loggers.CreateLogger<WindowsWindowGuard>())
            : null;
        ISessionRecorder? recorder = settings.RecordSessions
            ? new FileSessionRecorder(RecordingsDirectory, _loggers.CreateLogger<FileSessionRecorder>())
            : null;
        _log.LogInformation("Agent set-up: UI Automation {Ui}, window limit {Limit}, recording {Recording}",
            _uiAutomation is null ? "unavailable" : "on",
            guard is null ? "off (no applications listed)" : string.Join(", ", guard.AllowedNames),
            recorder is null ? "off" : "on");
        var overlay = CreateOverlay(settings);

        if (PairingKey.IsWebSocketUrl(settings.ServerUrl))
        {
            // Plain WebSocket servers (such as the LangGraph integration) show the run in their chat,
            // so send them what the screen looks like at each step.
            _log.LogInformation("Connecting to {Server} over a plain WebSocket", settings.ServerUrl);
            var agent = new ComputerUseAgent(_computer, new AgentFactory(), launcher,
                new ComputerUseOptions { ReportScreenshots = true }, agentLogger, overlay, _uiAutomation, guard, recorder);
            var socketHost = new SocketAgentHost(new SocketAgentHostOptions
            {
                ServerUrl = settings.ServerUrl,
                DeviceToken = settings.DeviceToken,
            }, agent, launcher, _loggers.CreateLogger<SocketAgentHost>());
            socketHost.WaitingForUser += r => WaitingForUser?.Invoke(r);
            _host = socketHost;
        }
        else
        {
            _log.LogInformation("Connecting to {Server} over SignalR", settings.ServerUrl);
            var agent = new ComputerUseAgent(_computer, new AgentFactory(), launcher, logger: agentLogger, overlay: overlay,
                uiAutomation: _uiAutomation, windowGuard: guard, recorder: recorder);
            _host = new AuraAgentHost(new AgentHostOptions
            {
                ServerUrl = settings.ServerUrl,
                DeviceToken = settings.DeviceToken,
            }, agent, launcher, _loggers.CreateLogger<AuraAgentHost>());
        }

        _host.ConnectionStateChanged += (s, m) => ConnectionStateChanged?.Invoke(s, m);
        _host.TaskStarted += t => TaskStarted?.Invoke(t);
        _host.ProgressReported += p => ProgressReported?.Invoke(p);
        _host.TaskFinished += r => TaskFinished?.Invoke(r);

        await _host.StartAsync();
    }

    public void CancelCurrentTask() => _host?.CancelCurrentTask();

    /// <summary>The frame shown around the screen while a task runs, like a meeting app's screen-share border.</summary>
    private IScreenOverlay? CreateOverlay(AuraSettings settings)
    {
        if (!settings.ShowOverlay || !OperatingSystem.IsWindowsVersionAtLeast(10)) return null;
        _overlay = new WindowsScreenOverlay(settings.OverlayColor, _loggers.CreateLogger<WindowsScreenOverlay>());
        return _overlay;
    }

    private async Task StopAsync()
    {
        if (_host is not null)
        {
            var host = _host;
            _host = null;
            await host.DisposeAsync();
        }

        (_overlay as IDisposable)?.Dispose();
        _overlay = null;
    }

    public ValueTask DisposeAsync() => new(StopAsync());
}
