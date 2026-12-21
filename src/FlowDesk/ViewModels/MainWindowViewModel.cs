using System.Collections.ObjectModel;
using FlowDesk.Agent;
using FlowDesk.Agent.Hosting;
using FlowDesk.Contracts;
using FlowDesk.Services;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace FlowDesk.ViewModels;

public sealed record ActivityItem(DateTimeOffset Time, string Kind, string Message)
{
    public string TimeText => Time.ToLocalTime().ToString("HH:mm:ss");
}

public partial class MainWindowViewModel : ViewModelBase
{
    private const int MaxActivityItems = 500;
    private readonly AgentRuntime _runtime;
    private readonly SettingsStore _store;
    private readonly ILogger _log = AppLogging.For<MainWindowViewModel>();
    private FlowDeskSettings _settings;
    private bool _restartWhenIdle;

    public MainWindowViewModel(AgentRuntime runtime, SettingsStore store, FlowDeskSettings settings)
    {
        _runtime = runtime;
        _store = store;
        _settings = settings;
        LoadSettingsIntoForm(settings);
        SelectedTab = settings.IsPaired ? 0 : 1;

        _runtime.SettingsReceived += s => Dispatcher.UIThread.Post(() => _ = ApplyServerSettingsAsync(s));
        _runtime.ConnectionStateChanged += (state, message) => Dispatcher.UIThread.Post(() => OnConnectionChanged(state, message));
        _runtime.TaskStarted += task => Dispatcher.UIThread.Post(() => OnTaskStarted(task));
        _runtime.ProgressReported += p =>
        {
            // Screenshots go to the server for the chat; the activity log stays text only.
            if (p.Kind == ProgressKind.Screenshot) return;
            Dispatcher.UIThread.Post(() => AddActivity(p.Kind.ToString(), $"#{p.Step} {p.Message}"));
        };
        _runtime.TaskFinished += r => Dispatcher.UIThread.Post(() => OnTaskFinished(r));
        // Web searches and web routines run in FlowDesk's hidden browser, beside any task: they are listed here too.
        _runtime.WebRunStarted += r => Dispatcher.UIThread.Post(() => OnWebRunStarted(r));
        _runtime.WebRunProgressed += p => Dispatcher.UIThread.Post(() => OnWebRunProgress(p));
        _runtime.WebRunFinished += r => Dispatcher.UIThread.Post(() => OnWebRunFinished(r));
    }

    /// <summary>Raised when a task starts, so the window can get out of the way of the app being driven.</summary>
    public event Action? TaskStartedRequestHide;

    /// <summary>Raised whenever the one-line status changes, for the tray tooltip.</summary>
    public event Action<string>? StatusChanged;

    public ObservableCollection<ActivityItem> Activity { get; } = [];

    [ObservableProperty] private int _selectedTab;

    // Connection
    [ObservableProperty] private string _connectionText = "Starting…";
    [ObservableProperty] private string _connectionDetail = "";
    [ObservableProperty] private string _connectionColor = "#9E9AAE";

    // Current task
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StopCommand))]
    [NotifyPropertyChangedFor(nameof(IsWorking))]
    private bool _isBusy;

    /// <summary>The web searches and web routines running now.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StopCommand))]
    [NotifyPropertyChangedFor(nameof(IsWorking))]
    private int _webRunCount;

    private readonly Dictionary<string, WebRunStarted> _webRuns = [];

    /// <summary>A desktop task, a web search or a web routine is running.</summary>
    public bool IsWorking => IsBusy || WebRunCount > 0;
    [ObservableProperty] private string _currentTaskTitle = "Waiting for work";
    [ObservableProperty] private string _currentTaskDetail = "Tasks from the chat will appear here.";
    [ObservableProperty] private string? _lastResult;

    // Settings form
    [ObservableProperty] private string _pairingKeyInput = "";
    [ObservableProperty] private string _pairedWith = "Not paired yet.";
    [ObservableProperty] private string _serverUrl = "";
    [ObservableProperty] private string _deviceToken = "";
    [ObservableProperty] private string? _settingsMessage;

    // What the server's admin page set for this computer, shown read-only.
    [ObservableProperty] private string _managedHeading = "";
    [ObservableProperty] private string _managedApplications = "";
    [ObservableProperty] private string _managedRecording = "";
    [ObservableProperty] private string _managedOverlay = "";
    [ObservableProperty] private string _managedStart = "";
    [ObservableProperty] private string _managedFolder = "";
    [ObservableProperty] private string? _managedProblem;

    /// <summary>Where web routines save files when no folder is set.</summary>
    private static string DefaultRoutineFolder => FlowDesk.Agent.Routines.WebRoutineOptions.DefaultDownloadFolder();

    public string LogFolder => AppLogging.Directory;

    public string Version => $"v{AgentInfo.Version.Split('+')[0]}";

    public string StatusLine => IsBusy ? $"FlowDesk: working on a task ({ConnectionText})"
        : WebRunCount > 0 ? $"FlowDesk: {WebRunsTitle()} ({ConnectionText})"
        : $"FlowDesk: {ConnectionText}";

    /// <summary>Stops the desktop task and every web search and web routine running now.</summary>
    [RelayCommand(CanExecute = nameof(IsWorking))]
    private void Stop()
    {
        _log.LogInformation("Stop requested from the window");
        _runtime.CancelCurrentTask();
        var web = _runtime.StopWebRuns();
        AddActivity("Info", web == 0 ? "Stop requested." : $"Stop requested (and for {web} web run(s)).");
    }

    [RelayCommand]
    private async Task SaveSettingsAsync()
    {
        if (!string.IsNullOrWhiteSpace(PairingKeyInput))
        {
            if (!PairingKey.TryParse(PairingKeyInput, out var keyServer, out var keyToken))
            {
                SettingsMessage = "That isn't a FlowDesk pairing key. Copy it again from the admin page of your FlowDesk server (/flowdesk/).";
                return;
            }
            ServerUrl = keyServer;
            DeviceToken = keyToken;
        }

        if (!string.IsNullOrWhiteSpace(ServerUrl) &&
            (!Uri.TryCreate(ServerUrl.Trim(), UriKind.Absolute, out var uri) || !PairingKey.IsSupportedScheme(uri.Scheme)))
        {
            SettingsMessage = "The server address must look like https://flowdesk.example.com (or wss://flowdesk.example.com).";
            return;
        }

        if (_runtime.IsBusy || _runtime.ActiveWebRuns > 0)
        {
            SettingsMessage = "Wait for the current task or web run to finish, or stop it, before changing settings.";
            return;
        }

        // Only the pairing is set here; everything else comes from the server's admin page.
        var settings = new FlowDeskSettings
        {
            ServerUrl = ServerUrl.Trim(),
            DeviceToken = DeviceToken.Trim(),
            Applications = _settings.Applications,
            StartWithWindows = _settings.StartWithWindows,
            ShowOverlay = _settings.ShowOverlay,
            OverlayColor = _settings.OverlayColor,
            DetailedLogging = _settings.DetailedLogging,
            RecordSessions = _settings.RecordSessions,
            RoutineFolder = _settings.RoutineFolder,
            OnlyListedApplications = _settings.OnlyListedApplications,
            ManagedByServer = _settings.ManagedByServer,
            SettingsProblem = _settings.SettingsProblem,
        };

        try
        {
            _store.Save(settings);
            WindowsStartup.Apply(settings.StartWithWindows);
            MacStartup.Apply(settings.StartWithWindows);
            LinuxStartup.Apply(settings.StartWithWindows);
            AppLogging.Apply(settings);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Could not save the settings");
            SettingsMessage = $"Could not save: {ex.Message}";
            return;
        }

        _settings = settings;
        PairingKeyInput = "";
        PairedWith = settings.IsPaired ? $"Paired with {settings.ServerUrl}" : "Not paired yet.";
        SettingsMessage = "Saved. Connecting…";
        try
        {
            await _runtime.ApplyAsync(settings);
        }
        catch (Exception ex)
        {
            // A command's error would otherwise end the app: the settings are saved, so say what failed.
            _log.LogError(ex, "Saved the settings but could not apply them");
            SettingsMessage = $"Saved, but could not connect with them: {ex.Message}";
            return;
        }
        if (settings.IsPaired) SelectedTab = 0;
    }

    [RelayCommand]
    private void ClearActivity() => Activity.Clear();

    [RelayCommand]
    private void OpenLogFolder()
    {
        try
        {
            AppLogging.OpenFolder();
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not open the log folder");
            SettingsMessage = $"Could not open {AppLogging.Directory}: {ex.Message}";
        }
    }

    [RelayCommand]
    private void OpenRecordingsFolder()
    {
        try
        {
            Directory.CreateDirectory(AgentRuntime.RecordingsDirectory);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(AgentRuntime.RecordingsDirectory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not open the recordings folder");
            SettingsMessage = $"Could not open {AgentRuntime.RecordingsDirectory}: {ex.Message}";
        }
    }

    /// <summary>Every message the Settings page shows (validation errors included) also goes to the log.</summary>
    partial void OnSettingsMessageChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) _log.LogInformation("Settings: {Message}", value);
    }

    private void LoadSettingsIntoForm(FlowDeskSettings settings)
    {
        ServerUrl = settings.ServerUrl;
        DeviceToken = settings.DeviceToken;
        PairedWith = settings.IsPaired ? $"Paired with {settings.ServerUrl}" : "Not paired yet.";
        ShowManaged(settings);
    }

    /// <summary>Shows what the admin page set (or, before it has, what this computer uses).</summary>
    private void ShowManaged(FlowDeskSettings settings)
    {
        ManagedHeading = settings.ManagedByServer
            ? "Set on the FlowDesk server's admin page (Computers → Settings)."
            : "These come from the FlowDesk server's admin page once this computer is paired and connected.";
        var names = settings.Applications.Select(a => a.Name).ToList();
        ManagedApplications = settings.OnlyListedApplications
            ? $"Applications: only {(names.Count == 0 ? "the listed ones (none listed)" : string.Join(", ", names))}"
            : names.Count == 0 ? "Applications: the installed ones" : $"Applications: the installed ones, and {string.Join(", ", names)}";
        ManagedRecording = $"Recording each task and web run: {(settings.RecordSessions ? "on" : "off")} · Detailed logging: {(settings.DetailedLogging ? "on" : "off")}";
        ManagedOverlay = !OperatingSystem.IsWindows() ? "" :
            settings.ShowOverlay ? $"Screen frame: {settings.OverlayColor.ToString().ToLowerInvariant()}" : "Screen frame: off";
        ManagedStart = $"Starts at sign-in: {(settings.StartWithWindows ? "yes" : "no")}";
        ManagedFolder = $"Web routine downloads: {(string.IsNullOrWhiteSpace(settings.RoutineFolder) ? DefaultRoutineFolder : settings.RoutineFolder)}";
        ManagedProblem = settings.SettingsProblem;
    }

    /// <summary>Uses the settings the server sent: saves them, applies what needs no reconnection at once, and sets up
    /// the connection again for the rest (after the running task, if there is one).</summary>
    private async Task ApplyServerSettingsAsync(ComputerSettings received)
    {
        try
        {
            var next = ManagedSettings.Apply(_settings, received);
            if (!ManagedSettings.Differ(_settings, next)) return;
            var restart = ManagedSettings.NeedsRestart(_settings, next);
            _store.Save(next);
            WindowsStartup.Apply(next.StartWithWindows);
            MacStartup.Apply(next.StartWithWindows);
            LinuxStartup.Apply(next.StartWithWindows);
            AppLogging.Apply(next);
            _settings = next;
            ShowManaged(next);
            AddActivity("Settings", next.SettingsProblem is null
                ? "Received this computer's settings from the server."
                : $"Received this computer's settings from the server. {next.SettingsProblem}");
            if (next.SettingsProblem is not null) _log.LogWarning("Settings from the server: {Problem}", next.SettingsProblem);
            if (!restart) return;
            // Connecting again would end what is running: wait for the task and the web runs to finish.
            if (_runtime.IsBusy || _runtime.ActiveWebRuns > 0 || _webRuns.Count > 0) { _restartWhenIdle = true; return; }
            await _runtime.ApplyAsync(next);
        }
        catch (Exception ex)
        {
            // A handler's error would otherwise end the app: keep the settings FlowDesk has and say what failed.
            _log.LogError(ex, "Could not apply the settings from the server");
            AddActivity("Settings", $"Could not apply the settings from the server: {ex.Message}");
        }
    }

    private void OnConnectionChanged(ConnectionState state, string? message)
    {
        (ConnectionText, ConnectionColor) = state switch
        {
            ConnectionState.Connected => ("Connected", "#2E9E5B"),
            ConnectionState.Connecting => ("Connecting", "#D69A00"),
            ConnectionState.Reconnecting => ("Reconnecting", "#D69A00"),
            _ => ("Offline", "#C2413B"),
        };
        ConnectionDetail = message ?? "";
        if (state == ConnectionState.Connected) SettingsMessage = null;
        AddActivity("Connection", message ?? state.ToString());
        RaiseStatus();
    }

    private void OnTaskStarted(RunningTask task)
    {
        IsBusy = true;
        LastResult = null;
        CurrentTaskTitle = task.Application is null ? "Working on a task" : $"Working in {task.Application}";
        CurrentTaskDetail = Abbreviate(task.Instructions, 240);
        AddActivity("Task", $"Started task {task.TaskId[..Math.Min(8, task.TaskId.Length)]} with {task.Model}.");
        RaiseStatus();
        TaskStartedRequestHide?.Invoke();
    }

    private void OnTaskFinished(TaskResult result)
    {
        IsBusy = false;
        CurrentTaskTitle = "Waiting for work";
        CurrentTaskDetail = "Tasks from the chat will appear here.";
        LastResult = $"{Describe(result.Outcome)}: {result.Summary}";
        AddActivity("Result", $"{result.Outcome} after {result.StepsTaken} steps in {result.Duration:mm\\:ss}. {result.Summary}");
        if (_webRuns.Count > 0) ShowWebRuns(null);
        RaiseStatus();
        RestartIfIdle();
    }

    private void OnWebRunStarted(WebRunStarted run)
    {
        _webRuns[run.RunId] = run;
        WebRunCount = _webRuns.Count;
        AddActivity(KindName(run.Kind), $"[{run.ShortId}] Started: {run.Request}");
        if (!IsBusy)
        {
            LastResult = null;
            ShowWebRuns(null);
        }
        RaiseStatus();
    }

    private void OnWebRunProgress(WebRunProgress line)
    {
        AddActivity(KindName(line.Kind), $"[{line.ShortId}] {line.Text}");
        if (!IsBusy && _webRuns.ContainsKey(line.RunId)) ShowWebRuns(line.Text);
    }

    private void OnWebRunFinished(WebRunFinished run)
    {
        _webRuns.Remove(run.RunId);
        WebRunCount = _webRuns.Count;
        AddActivity(KindName(run.Kind), $"[{run.ShortId}] {run.Summary}");
        if (!IsBusy)
        {
            LastResult = $"{KindName(run.Kind)} {DescribeWeb(run.Outcome)}: {run.Summary}";
            if (_webRuns.Count > 0) ShowWebRuns(null);
            else
            {
                CurrentTaskTitle = "Waiting for work";
                CurrentTaskDetail = "Tasks from the chat will appear here.";
            }
        }
        RaiseStatus();
        RestartIfIdle();
    }

    /// <summary>The NOW card while only web runs are going on: what runs, and the latest line of what it does.</summary>
    private void ShowWebRuns(string? latest)
    {
        CurrentTaskTitle = WebRunsTitle();
        var newest = _webRuns.Values.OrderByDescending(r => r.Started).FirstOrDefault();
        CurrentTaskDetail = Abbreviate(latest ?? newest?.Request ?? "", 240);
    }

    private string WebRunsTitle()
    {
        var searches = _webRuns.Values.Count(r => r.Kind == WebRunKind.Search);
        var routines = _webRuns.Count - searches;
        return (searches, routines) switch
        {
            (0, 1) => "Running a web routine",
            (1, 0) => "Searching the web",
            (0, _) => $"Running {routines} web routines",
            (_, 0) => $"Running {searches} web searches",
            _ => $"Running {routines} web routine(s) and {searches} web search(es)",
        };
    }

    private static string KindName(WebRunKind kind) => kind == WebRunKind.Search ? "Web search" : "Web routine";

    private static string DescribeWeb(string outcome) => outcome switch
    {
        "Succeeded" => "done",
        "Cancelled" => "stopped",
        "NothingFound" => "found nothing",
        _ => "failed",
    };

    /// <summary>Settings from the server that came while something ran: use them once nothing does.</summary>
    private void RestartIfIdle()
    {
        if (IsBusy || _webRuns.Count > 0) return;
        if (_restartWhenIdle)
        {
            // Settings from the server that came during the task: use them now it is over.
            _restartWhenIdle = false;
            Dispatcher.UIThread.Post(async () =>
            {
                try { await _runtime.ApplyAsync(_settings); }
                catch (Exception ex) { _log.LogError(ex, "Could not apply the settings from the server"); }
            });
        }
    }

    private void AddActivity(string kind, string message)
    {
        Activity.Insert(0, new ActivityItem(DateTimeOffset.Now, kind, message));
        while (Activity.Count > MaxActivityItems) Activity.RemoveAt(Activity.Count - 1);
    }

    private void RaiseStatus()
    {
        OnPropertyChanged(nameof(StatusLine));
        StatusChanged?.Invoke(StatusLine);
    }

    private static string Describe(TaskOutcome outcome) => outcome switch
    {
        TaskOutcome.Succeeded => "Done",
        TaskOutcome.InterruptedByUser => "Stopped because you moved the mouse",
        TaskOutcome.Cancelled => "Cancelled",
        TaskOutcome.Rejected => "Rejected",
        _ => "Failed",
    };

    private static string Abbreviate(string text, int max)
    {
        var oneLine = text.ReplaceLineEndings(" ").Trim();
        return oneLine.Length <= max ? oneLine : oneLine[..max] + "…";
    }
}
