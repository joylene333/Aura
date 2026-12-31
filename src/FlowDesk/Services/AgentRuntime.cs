using FlowDesk.Agent;
using FlowDesk.Agent.Hosting;
using FlowDesk.Agent.Routines;
using FlowDesk.Agent.Search;
using FlowDesk.Agent.Linux;
using FlowDesk.Agent.MacOS;
using FlowDesk.Agent.Windows;
using FlowDesk.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowDesk.Services;

/// <summary>What the window needs of FlowDesk's connection and work. Its events fire on background threads.</summary>
public interface IAgentRuntime
{
    event Action<ConnectionState, string?>? ConnectionStateChanged;
    event Action<RunningTask>? TaskStarted;
    event Action<TaskProgress>? ProgressReported;
    event Action<TaskResult>? TaskFinished;
    event Action<WebRunStarted>? WebRunStarted;
    event Action<WebRunProgress>? WebRunProgressed;
    event Action<WebRunFinished>? WebRunFinished;
    event Action<ComputerSettings>? SettingsReceived;

    bool IsBusy { get; }
    int ActiveWebRuns { get; }
    bool PairingRefused { get; }
    Task ApplyAsync(FlowDeskSettings settings);
    void CancelCurrentTask();
    int StopWebRuns();
}

/// <summary>
/// Owns the <see cref="SocketAgentHost"/> for the current settings and rebuilds it when the
/// settings change. Its events fire on background threads.
/// </summary>
public sealed class AgentRuntime : IAgentRuntime, IAsyncDisposable
{
    private readonly IComputer _computer;
    private readonly ILoggerFactory _loggers;
    private readonly ILogger _log;
    private IAgentHost? _host;
    private IScreenOverlay? _overlay;
    private readonly IUiAutomation? _uiAutomation;
    private readonly IFocusReader? _focusReader;
    private readonly bool _linuxDesktop;

    // Web searches, in FlowDesk's own hidden browser (the installed Edge or Chrome); kept across reconnections, so its
    // recent answers and its open browser survive a change of settings.
    private PlaywrightBrowser? _browser;
    private WebSearcher? _searcher;
    private WebRoutineRunner? _routines;

    /// <summary>Where task recordings go when "Record each task" is on.</summary>
    public static string RecordingsDirectory { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "FlowDesk", "recordings");

    public AgentRuntime(ILoggerFactory? loggers = null)
    {
        _loggers = loggers ?? NullLoggerFactory.Instance;
        _log = _loggers.CreateLogger<AgentRuntime>();
        if (OperatingSystem.IsWindows())
        {
            WindowsComputer.EnsureDpiAwareness();
            _computer = new WindowsComputer();
            _uiAutomation = new WindowsUiAutomation(_loggers.CreateLogger<WindowsUiAutomation>());
            _focusReader = new WindowsFocusReader(_loggers.CreateLogger<WindowsFocusReader>());
        }
        else if (OperatingSystem.IsMacOS())
        {
            // macOS asks the person once for Screen Recording and Accessibility; until both are granted tasks
            // fail with a message that says where to turn them on.
            MacPermissions.RequestMissing();
            _computer = new MacComputer();
            _focusReader = new MacFocusReader(_loggers.CreateLogger<MacFocusReader>());
            _uiAutomation = new MacUiAutomation(_loggers.CreateLogger<MacUiAutomation>());
        }
        else if (OperatingSystem.IsLinux())
        {
            // FlowDesk controls X11 desktop sessions. In a Wayland session tasks fail with a message that says how
            // to log in to an X11 session instead.
            if (LinuxSession.Problem() is { } problem)
            {
                _log.LogWarning("FlowDesk cannot control this Linux session: {Problem}", problem);
                _computer = new UnsupportedComputer(problem);
            }
            else
            {
                _computer = new LinuxComputer();
                var reader = LinuxFocusReader.Create(_loggers.CreateLogger<LinuxFocusReader>());
                _focusReader = reader;
                _uiAutomation = new LinuxUiAutomation(reader);
                _linuxDesktop = true;
            }
        }
        else
        {
            _log.LogWarning("This is not Windows, macOS or Linux: FlowDesk can connect, but tasks will fail because it cannot control this screen");
            _computer = new UnsupportedComputer();
        }
    }

    public event Action<ConnectionState, string?>? ConnectionStateChanged;
    public event Action<RunningTask>? TaskStarted;
    public event Action<TaskProgress>? ProgressReported;
    public event Action<TaskResult>? TaskFinished;
    public event Action<WebRunStarted>? WebRunStarted;
    public event Action<WebRunProgress>? WebRunProgressed;
    public event Action<WebRunFinished>? WebRunFinished;

    /// <summary>The running task asked the web app's chat something (null once it has the answer).</summary>
    public event Action<UserInputRequest?>? WaitingForUser;

    /// <summary>The server sent this computer's settings (on every connect, and when the admin page changes them).
    /// Raised on the connection's thread.</summary>
    public event Action<ComputerSettings>? SettingsReceived;

    public bool IsBusy => _host?.CurrentTask is not null;

    /// <summary>How many web searches and web routines are running now (beside any desktop task).</summary>
    public int ActiveWebRuns => (_host as SocketAgentHost)?.ActiveWebRuns ?? 0;

    /// <summary>The server refused this computer's pairing: only a new pairing key helps.</summary>
    public bool PairingRefused => (_host as SocketAgentHost)?.PairingRefused ?? false;

    public async Task ApplyAsync(FlowDeskSettings settings)
    {
        await StopAsync();

        if (!settings.IsPaired)
        {
            _log.LogInformation("Not paired yet: waiting for a server address and pairing token");
            ConnectionStateChanged?.Invoke(ConnectionState.Disconnected, "Not paired yet.");
            return;
        }

        // FlowDesk opens what is in the Start menu (command shells and system tools left out) and what is listed in
        // its settings, or only the listed applications if the settings say so.
        IInstalledApplications? installed = settings.OnlyListedApplications ? null
            : OperatingSystem.IsWindows() ? new WindowsInstalledApplications(_loggers.CreateLogger<WindowsInstalledApplications>())
            : OperatingSystem.IsMacOS() ? new MacInstalledApplications(_loggers.CreateLogger<MacInstalledApplications>())
            : OperatingSystem.IsLinux() ? new LinuxInstalledApplications(_loggers.CreateLogger<LinuxInstalledApplications>())
            : null;
        var launcher = new ApplicationLauncher(settings.Applications, installed, settings.OnlyListedApplications,
            _loggers.CreateLogger<ApplicationLauncher>());
        _ = Task.Run(() => launcher.Installed()); // read the Start menu now, not when the first task needs it
        var agentLogger = _loggers.CreateLogger<ComputerUseAgent>();

        // FlowDesk may only click and type inside the listed applications and the ones the task opens.
        IWindowGuard? guard = OperatingSystem.IsWindows()
            ? new WindowsWindowGuard(settings.Applications, _loggers.CreateLogger<WindowsWindowGuard>())
            : OperatingSystem.IsMacOS() ? new MacWindowGuard(settings.Applications, _loggers.CreateLogger<MacWindowGuard>())
            : OperatingSystem.IsLinux() && _linuxDesktop ? new LinuxWindowGuard(settings.Applications, _loggers.CreateLogger<LinuxWindowGuard>())
            : null;
        // Started applications open behind the browser unless FlowDesk brings them forward.
        IApplicationWindows? appWindows = OperatingSystem.IsWindows()
            ? new WindowsApplicationWindows(_loggers.CreateLogger<WindowsApplicationWindows>())
            : OperatingSystem.IsMacOS() ? new MacApplicationWindows(_loggers.CreateLogger<MacApplicationWindows>())
            : OperatingSystem.IsLinux() && _linuxDesktop ? new LinuxApplicationWindows(_loggers.CreateLogger<LinuxApplicationWindows>())
            : null;
        ISessionRecorder? recorder = settings.RecordSessions
            ? new FileSessionRecorder(RecordingsDirectory, _loggers.CreateLogger<FileSessionRecorder>())
            : null;
        _log.LogInformation("Agent set-up: UI Automation {Ui}, focus read-back {Focus}, window limit {Limit}, recording {Recording}",
            _uiAutomation is null ? "unavailable" : "on",
            _focusReader is null ? "unavailable" : "on",
            guard is null ? "off" : guard.AllowedNames.Count > 0 ? $"{string.Join(", ", guard.AllowedNames)} and what each task opens" : "what each task opens",
            recorder is null ? "off" : "on");
        var overlay = CreateOverlay(settings);
        // Text on the screen is read on this computer: Windows' own OCR, Apple's Vision framework, or Tesseract on Linux.
        var screenText = ScreenTextReader.For(CurrentPlatform, _loggers.CreateLogger<ScreenTextReader>());
        if (screenText.Problem is { } noText) _log.LogWarning("Reading text from the screen is off: {Problem}", noText);

        // The server passes the run on to whoever asked for it, so send it what the screen looks like at each step.
        var serverUrl = PairingKey.ToWebSocketUrl(settings.ServerUrl);
        _log.LogInformation("Connecting to {Server}", serverUrl);
        var agent = new ComputerUseAgent(_computer, new AgentFactory(), launcher,
            new ComputerUseOptions { ReportScreenshots = true, CheckPositionScale = true, Platform = CurrentPlatform }, agentLogger, overlay, _uiAutomation, guard, recorder, appWindows,
            _focusReader, screenText, (search, token) => Searcher().SearchAsync(search, token));
        var socketHost = new SocketAgentHost(new SocketAgentHostOptions
        {
            ServerUrl = serverUrl,
            DeviceToken = settings.DeviceToken,
            LocalSettings = ManagedSettings.Local(settings),
            SettingsProblem = settings.SettingsProblem,
        }, agent, launcher, _loggers.CreateLogger<SocketAgentHost>(), Searcher(), Routines(settings),
            // Web searches and routines are recorded beside the desktop tasks, when recording is on.
            settings.RecordSessions ? new FileWebRunRecorder(RecordingsDirectory, _loggers.CreateLogger<FileWebRunRecorder>()) : null);
        socketHost.WaitingForUser += r => WaitingForUser?.Invoke(r);
        socketHost.WebRunStarted += r => WebRunStarted?.Invoke(r);
        socketHost.WebRunProgressed += p => WebRunProgressed?.Invoke(p);
        socketHost.WebRunFinished += r => WebRunFinished?.Invoke(r);
        socketHost.SettingsReceived += s => SettingsReceived?.Invoke(s);
        _host = socketHost;

        _host.ConnectionStateChanged += (s, m) => ConnectionStateChanged?.Invoke(s, m);
        _host.TaskStarted += t => TaskStarted?.Invoke(t);
        _host.ProgressReported += p => ProgressReported?.Invoke(p);
        _host.TaskFinished += r => TaskFinished?.Invoke(r);

        await _host.StartAsync();
    }

    public void CancelCurrentTask() => _host?.CancelCurrentTask();

    /// <summary>Stops the web searches and web routines running now; how many were stopped.</summary>
    public int StopWebRuns() => (_host as SocketAgentHost)?.StopWebRuns() ?? 0;

    /// <summary>The kind of computer this is, for the wording and shortcuts the agent uses.</summary>
    public static DesktopPlatform CurrentPlatform =>
        OperatingSystem.IsMacOS() ? DesktopPlatform.MacOS : OperatingSystem.IsLinux() ? DesktopPlatform.Linux : DesktopPlatform.Windows;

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

    private WebSearcher Searcher()
    {
        _browser ??= new PlaywrightBrowser(logger: _loggers.CreateLogger<PlaywrightBrowser>());
        return _searcher ??= new WebSearcher(_browser, new AgentFactory(), new WebSearchOptions
        {
            // Engines that asked for a captcha are remembered across restarts, and tried last for an hour.
            Memory = new EngineMemory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FlowDesk",
                "search-engines.json")),
        }, _loggers.CreateLogger<WebSearcher>());
    }

    /// <summary>Web routines, in the same hidden browser as web search, saving into the folder set for this computer.</summary>
    private WebRoutineRunner Routines(FlowDeskSettings settings)
    {
        _browser ??= new PlaywrightBrowser(logger: _loggers.CreateLogger<PlaywrightBrowser>());
        var folder = string.IsNullOrWhiteSpace(settings.RoutineFolder) ? WebRoutineOptions.DefaultDownloadFolder() : settings.RoutineFolder.Trim();
        if (_routines is null || _routines.Options.DownloadFolder != folder)
            _routines = new WebRoutineRunner(_browser, new AgentFactory(), new WebRoutineOptions { DownloadFolder = folder },
                _loggers.CreateLogger<WebRoutineRunner>());
        return _routines;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        if (_browser is not null) await _browser.DisposeAsync();
    }
}
