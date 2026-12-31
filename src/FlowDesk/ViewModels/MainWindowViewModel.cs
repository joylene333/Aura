using System.Collections.ObjectModel;
using FlowDesk.Agent;
using FlowDesk.Agent.Hosting;
using FlowDesk.Contracts;
using FlowDesk.Services;
using Avalonia.Styling;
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
    private const string IdleDetail = "Work sent to this computer starts by itself. Move the mouse at any time to take back control.";
    private readonly IAgentRuntime _runtime;
    private readonly SettingsStore _store;
    private readonly ILogger _log = AppLogging.For<MainWindowViewModel>();
    private readonly Action<FlowDeskSettings> _applyToComputer;
    private FlowDeskSettings _settings;
    private FlowDeskSettings? _before; // the pairing to go back to while a new one is being tried
    private bool _restartWhenIdle;

    public MainWindowViewModel(IAgentRuntime runtime, SettingsStore store, FlowDeskSettings settings,
        Action<FlowDeskSettings>? applyToComputer = null)
    {
        _applyToComputer = applyToComputer ?? ComputerSetup.Apply;
        _runtime = runtime;
        _store = store;
        _settings = settings;
        _theme = settings.Theme;
        ShowSettings(settings);
        IsConnectScreen = !settings.IsPaired;
        ConnectProblem = settings.IsPaired ? null : store.LoadProblem;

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

    /// <summary>Connects with the saved settings. A failure is shown and logged: the window must not stay on "Starting…".</summary>
    public async Task StartAsync()
    {
        if (SettingsStore.LostNames().Count > 0)
        {
            // Nothing the server and FlowDesk tell each other would be understood (the log has the names).
            OnConnectionChanged(ConnectionState.Disconnected, KeptNames.Problem);
            return;
        }
        try { await _runtime.ApplyAsync(_settings); }
        catch (Exception ex)
        {
            _log.LogError(ex, "FlowDesk could not start working with the server");
            OnConnectionChanged(ConnectionState.Disconnected, "FlowDesk could not start. The log file says why.");
        }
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
    [ObservableProperty] private bool _isOnline;
    [ObservableProperty] private bool _isOffline;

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
    [ObservableProperty] private string _currentTaskDetail = IdleDetail;
    [ObservableProperty] private string? _lastResult;

    // The connect screen: shown in place of everything else until this computer is paired and connected.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoBack))]
    private bool _isConnectScreen;

    /// <summary>A pairing is being tried: FlowDesk keeps trying until it connects, is refused or is cancelled.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoBack))]
    private bool _isPairing;

    /// <summary>The new pairing is saved, so trying it can be cancelled.</summary>
    [ObservableProperty] private bool _canCancelPairing;

    /// <summary>The new pairing is still being saved: what the connection reports is about the one before it.</summary>
    private bool IsSavingPairing => IsPairing && !CanCancelPairing;

    /// <summary>The address and token are typed in, rather than one pairing key.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(KeyHint))]
    private bool _isManualEntry;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(KeyHint))]
    private string _pairingKeyInput = "";
    [ObservableProperty] private string _serverUrl = "";
    [ObservableProperty] private string _deviceToken = "";
    [ObservableProperty] private string _pairingWith = "";
    [ObservableProperty] private string? _connectProblem;

    /// <summary>This computer has a pairing, so the connect screen can be left without a new one.</summary>
    public bool CanGoBack => IsConnectScreen && !IsPairing && (_before ?? _settings).IsPaired;

    /// <summary>Where the key in the box leads, so a key for another server is seen before it is used.</summary>
    public string KeyHint => PairingKey.TryParse(PairingKeyInput, out var server, out _)
        ? $"This key connects to {server}"
        : "You get it when you add this computer, on the server's admin page or in the FlowDesk menu. It is shown only once.";

    // Settings
    [ObservableProperty] private string _pairedWith = "";
    [ObservableProperty] private string? _settingsMessage;

    /// <summary>How the window looks: used at once, and kept for the next start.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLightTheme), nameof(IsDarkTheme), nameof(IsSystemTheme), nameof(ThemeVariant))]
    private WindowTheme _theme;

    // One for each of the three buttons, of which one is always pressed.
    public bool IsLightTheme { get => Theme == WindowTheme.Light; set { if (value) Theme = WindowTheme.Light; } }
    public bool IsDarkTheme { get => Theme == WindowTheme.Dark; set { if (value) Theme = WindowTheme.Dark; } }
    public bool IsSystemTheme { get => Theme == WindowTheme.System; set { if (value) Theme = WindowTheme.System; } }

    /// <summary>The theme as the window takes it; its default is the computer's own.</summary>
    public ThemeVariant ThemeVariant => Theme switch
    {
        WindowTheme.Light => ThemeVariant.Light,
        WindowTheme.Dark => ThemeVariant.Dark,
        _ => ThemeVariant.Default,
    };

    partial void OnThemeChanged(WindowTheme value)
    {
        _settings.Theme = value;
        try { _store.Save(_settings); }
        catch (Exception ex)
        {
            _log.LogError(ex, "Could not save the theme");
            SettingsMessage = $"The theme is used now, but could not be saved for the next start: {ex.Message}";
        }
    }

    // What the server's admin page set for this computer, shown read-only.
    [ObservableProperty] private string _managedHeading = "";
    [ObservableProperty] private string _managedApplications = "";
    [ObservableProperty] private string _managedRecording = "";
    [ObservableProperty] private string _managedLogging = "";
    [ObservableProperty] private string _managedOverlay = "";
    [ObservableProperty] private string _managedStart = "";
    [ObservableProperty] private string _managedFolder = "";
    [ObservableProperty] private string? _managedProblem;

    /// <summary>Where web routines save files when no folder is set.</summary>
    private static string DefaultRoutineFolder => FlowDesk.Agent.Routines.WebRoutineOptions.DefaultDownloadFolder();

    public string ComputerName => Environment.MachineName;

    public string LogFolder => AppLogging.Directory;

    public string RecordingsFolder => AgentRuntime.RecordingsDirectory;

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

    /// <summary>Saves the pairing on the connect screen and connects with it. The screen stays until the server accepts it.</summary>
    [RelayCommand]
    private async Task ConnectAsync()
    {
        string server, token;
        if (IsManualEntry)
        {
            (server, token) = (ServerUrl.Trim(), DeviceToken.Trim());
            if (!Uri.TryCreate(server, UriKind.Absolute, out var uri) || !PairingKey.IsSupportedScheme(uri.Scheme))
            {
                ConnectProblem = "The server address must look like https://flowdesk.example.com (or wss://flowdesk.example.com).";
                return;
            }
            if (token.Length == 0)
            {
                ConnectProblem = "Enter the device token too.";
                return;
            }
        }
        else if (string.IsNullOrWhiteSpace(PairingKeyInput))
        {
            ConnectProblem = "Paste the pairing key first.";
            return;
        }
        else if (!PairingKey.TryParse(PairingKeyInput, out server, out token))
        {
            ConnectProblem = "That is not a FlowDesk pairing key. It starts with \"flowdesk1.\": copy the whole key again.";
            return;
        }

        if (_runtime.IsBusy || _runtime.ActiveWebRuns > 0)
        {
            ConnectProblem = "FlowDesk is still working. Wait until it is done, or stop it, and connect then.";
            return;
        }

        // Only the pairing is set here; everything else comes from the server's admin page.
        var before = _before ?? _settings; // after a refused key, still the pairing that worked
        ConnectProblem = null;
        PairingWith = $"Connecting to {server}";
        IsPairing = true;
        if (!await TryUseAsync(WithPairing(_settings, server, token)))
        {
            IsPairing = false;
            return;
        }
        _before = before;
        CanCancelPairing = true;
        await StartConnectionAsync();
    }

    /// <summary>Stops trying the new pairing and goes back to the one there was, if any.</summary>
    [RelayCommand]
    private async Task CancelPairingAsync()
    {
        if (!IsPairing || !CanCancelPairing) return;
        IsPairing = false;
        ConnectProblem = null;
        await RestoreAsync();
    }

    private async Task RestoreAsync()
    {
        if (_before is not { } before) return;
        before.Theme = _settings.Theme; // the pairing goes back, the look does not
        if (!await TryUseAsync(before)) return;
        _before = null;
        OnPropertyChanged(nameof(CanGoBack));
        await StartConnectionAsync();
    }

    /// <summary>Opens the connect screen for another pairing key; the pairing there is stays until that one is used.</summary>
    [RelayCommand]
    private void ChangePairing()
    {
        ConnectProblem = null;
        IsConnectScreen = true;
    }

    [RelayCommand]
    private async Task GoBackAsync()
    {
        ClearPairingInput();
        ConnectProblem = null;
        IsConnectScreen = false;
        await RestoreAsync(); // when a new key was refused
    }

    [RelayCommand]
    private void SwitchEntry()
    {
        IsManualEntry = !IsManualEntry;
        ConnectProblem = null;
    }

    private static FlowDeskSettings WithPairing(FlowDeskSettings settings, string server, string token) => new()
    {
        ServerUrl = server,
        DeviceToken = token,
        Applications = settings.Applications,
        StartWithWindows = settings.StartWithWindows,
        ShowOverlay = settings.ShowOverlay,
        OverlayColor = settings.OverlayColor,
        DetailedLogging = settings.DetailedLogging,
        RecordSessions = settings.RecordSessions,
        RoutineFolder = settings.RoutineFolder,
        Theme = settings.Theme,
        OnlyListedApplications = settings.OnlyListedApplications,
        ManagedByServer = settings.ManagedByServer,
        SettingsProblem = settings.SettingsProblem,
    };

    private async Task<bool> TryUseAsync(FlowDeskSettings settings)
    {
        try
        {
            // Beside the window: the system's keyring may ask the person for a password first.
            await Task.Run(() => _store.Save(settings));
            _applyToComputer(settings);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Could not save the settings");
            ConnectProblem = $"Could not save the pairing: {ex.Message}";
            return false;
        }
        _settings = settings;
        ShowSettings(settings);
        OnPropertyChanged(nameof(CanGoBack));
        return true;
    }

    private async Task StartConnectionAsync()
    {
        try
        {
            await _runtime.ApplyAsync(_settings);
        }
        catch (Exception ex)
        {
            // A command's error would otherwise end the app: the pairing is saved, so say what failed.
            _log.LogError(ex, "Saved the pairing but could not connect with it");
            ConnectProblem = $"The pairing is saved, but FlowDesk could not connect with it: {ex.Message}";
            IsPairing = false;
        }
    }

    /// <summary>Keys do not stay in the window once they are used.</summary>
    private void ClearPairingInput() => (PairingKeyInput, ServerUrl, DeviceToken) = ("", "", "");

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

    /// <summary>What the window says went wrong also goes to the log.</summary>
    partial void OnSettingsMessageChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) _log.LogInformation("Settings: {Message}", value);
    }

    partial void OnIsPairingChanged(bool value) => CanCancelPairing = false;

    partial void OnConnectProblemChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) _log.LogInformation("Connect screen: {Message}", value);
    }

    /// <summary>Shows the pairing, and what the admin page set (or, before it has, what this computer uses).</summary>
    private void ShowSettings(FlowDeskSettings settings)
    {
        PairedWith = settings.IsPaired ? settings.ServerUrl : "Not paired";
        ManagedHeading = settings.ManagedByServer
            ? "Your FlowDesk server sets these for this computer: admin page, Computers, Settings."
            : "You can change these on your FlowDesk server's admin page: Computers, Settings.";
        var names = string.Join(", ", settings.Applications.Select(a => a.Name));
        ManagedApplications = settings.OnlyListedApplications ? names.Length == 0 ? "None" : $"Only {names}"
            : names.Length == 0 ? "All installed" : $"All installed, and {names}";
        ManagedRecording = OnOrOff(settings.RecordSessions);
        ManagedLogging = OnOrOff(settings.DetailedLogging);
        ManagedOverlay = !OperatingSystem.IsWindows() ? "" : settings.ShowOverlay ? settings.OverlayColor.ToString() : "Off";
        ManagedStart = OnOrOff(settings.StartWithWindows);
        ManagedFolder = string.IsNullOrWhiteSpace(settings.RoutineFolder) ? DefaultRoutineFolder : settings.RoutineFolder;
        ManagedProblem = settings.SettingsProblem;
    }

    private static string OnOrOff(bool on) => on ? "On" : "Off";

    /// <summary>Uses the settings the server sent: saves them, applies what needs no reconnection at once, and sets up
    /// the connection again for the rest (after the running task, if there is one).</summary>
    private async Task ApplyServerSettingsAsync(ComputerSettings received)
    {
        if (IsSavingPairing) return; // from the server being left; the next one sends its own
        try
        {
            var next = ManagedSettings.Apply(_settings, received);
            if (!ManagedSettings.Differ(_settings, next)) return;
            var restart = ManagedSettings.NeedsRestart(_settings, next);
            _store.Save(next);
            _applyToComputer(next);
            _settings = next;
            ShowSettings(next);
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
        ConnectionText = state switch
        {
            ConnectionState.Connected => "Connected",
            ConnectionState.Connecting => "Connecting",
            ConnectionState.Reconnecting => "Reconnecting",
            _ => "Offline",
        };
        IsOnline = state == ConnectionState.Connected;
        IsOffline = state == ConnectionState.Disconnected;
        ConnectionDetail = message ?? "";
        if (state == ConnectionState.Connected)
        {
            SettingsMessage = ConnectProblem = null;
            if (!IsSavingPairing && !CanGoBack) // not when a person opened the screen to pair again
            {
                _before = null;
                IsPairing = false;
                ClearPairingInput();
                if (IsConnectScreen) SelectedTab = 0;
                IsConnectScreen = false;
            }
        }
        else if (state == ConnectionState.Disconnected && _runtime.PairingRefused && !IsSavingPairing)
        {
            // Trying again cannot help: ask for a new key.
            ConnectProblem = message;
            IsPairing = false;
            IsConnectScreen = true;
            OnPropertyChanged(nameof(CanGoBack));
        }
        else if (state == ConnectionState.Disconnected && CanCancelPairing) ConnectProblem = message;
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
        CurrentTaskDetail = IdleDetail;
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
                CurrentTaskDetail = IdleDetail;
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
