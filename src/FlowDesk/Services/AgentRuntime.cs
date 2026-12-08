using FlowDesk.Agent;
using FlowDesk.Agent.Hosting;
using FlowDesk.Agent.Windows;
using FlowDesk.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowDesk.Services;

/// <summary>
/// Owns the <see cref="SocketAgentHost"/> for the current settings and rebuilds it when the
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
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FlowDesk", "recordings");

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
            _log.LogWarning("This is not Windows: FlowDesk can connect, but tasks will fail because it cannot control this screen");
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

    public async Task ApplyAsync(FlowDeskSettings settings)
    {
        await StopAsync();

        if (!settings.IsPaired)
        {
            _log.LogInformation("Not paired yet: waiting for a server address and pairing token");
            ConnectionStateChanged?.Invoke(ConnectionState.Disconnected, "Not paired yet. Enter the server address and pairing token in Settings.");
            return;
        }

        // FlowDesk opens what is in the Start menu (command shells and system tools left out) and what is listed in
        // its settings, or only the listed applications if the settings say so.
        IInstalledApplications? installed = OperatingSystem.IsWindows() && !settings.OnlyListedApplications
            ? new WindowsInstalledApplications(_loggers.CreateLogger<WindowsInstalledApplications>())
            : null;
        var launcher = new ApplicationLauncher(settings.Applications, installed, settings.OnlyListedApplications,
            _loggers.CreateLogger<ApplicationLauncher>());
        _ = Task.Run(() => launcher.Installed()); // read the Start menu now, not when the first task needs it
        var agentLogger = _loggers.CreateLogger<ComputerUseAgent>();

        // FlowDesk may only click and type inside the listed applications and the ones the task opens.
        IWindowGuard? guard = OperatingSystem.IsWindows()
            ? new WindowsWindowGuard(settings.Applications, _loggers.CreateLogger<WindowsWindowGuard>())
            : null;
        // Started applications open behind the browser unless FlowDesk brings them forward.
        IApplicationWindows? appWindows = OperatingSystem.IsWindows()
            ? new WindowsApplicationWindows(_loggers.CreateLogger<WindowsApplicationWindows>())
            : null;
        ISessionRecorder? recorder = settings.RecordSessions
            ? new FileSessionRecorder(RecordingsDirectory, _loggers.CreateLogger<FileSessionRecorder>())
            : null;
        _log.LogInformation("Agent set-up: UI Automation {Ui}, window limit {Limit}, recording {Recording}",
            _uiAutomation is null ? "unavailable" : "on",
            guard is null ? "off" : guard.AllowedNames.Count > 0 ? $"{string.Join(", ", guard.AllowedNames)} and what each task opens" : "what each task opens",
            recorder is null ? "off" : "on");
        var overlay = CreateOverlay(settings);

        // The LangGraph server shows the run in its chat, so send it what the screen looks like at each step.
        var serverUrl = PairingKey.ToWebSocketUrl(settings.ServerUrl);
        _log.LogInformation("Connecting to {Server}", serverUrl);
        var agent = new ComputerUseAgent(_computer, new AgentFactory(), launcher,
            new ComputerUseOptions { ReportScreenshots = true }, agentLogger, overlay, _uiAutomation, guard, recorder, appWindows);
        var socketHost = new SocketAgentHost(new SocketAgentHostOptions
        {
            ServerUrl = serverUrl,
            DeviceToken = settings.DeviceToken,
        }, agent, launcher, _loggers.CreateLogger<SocketAgentHost>());
        socketHost.WaitingForUser += r => WaitingForUser?.Invoke(r);
        _host = socketHost;

        _host.ConnectionStateChanged += (s, m) => ConnectionStateChanged?.Invoke(s, m);
        _host.TaskStarted += t => TaskStarted?.Invoke(t);
        _host.ProgressReported += p => ProgressReported?.Invoke(p);
        _host.TaskFinished += r => TaskFinished?.Invoke(r);

        await _host.StartAsync();
    }

    public void CancelCurrentTask() => _host?.CancelCurrentTask();

    /// <summary>The frame shown around the screen while a task runs, like a meeting app's screen-share border.</summary>
    private IScreenOverlay? CreateOverlay(FlowDeskSettings settings)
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
