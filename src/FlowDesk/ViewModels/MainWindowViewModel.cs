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

    public MainWindowViewModel(AgentRuntime runtime, SettingsStore store, FlowDeskSettings settings)
    {
        _runtime = runtime;
        _store = store;
        LoadSettingsIntoForm(settings);
        SelectedTab = settings.IsPaired ? 0 : 1;

        _runtime.ConnectionStateChanged += (state, message) => Dispatcher.UIThread.Post(() => OnConnectionChanged(state, message));
        _runtime.TaskStarted += task => Dispatcher.UIThread.Post(() => OnTaskStarted(task));
        _runtime.ProgressReported += p =>
        {
            // Screenshots go to the server for the chat; the activity log stays text only.
            if (p.Kind == ProgressKind.Screenshot) return;
            Dispatcher.UIThread.Post(() => AddActivity(p.Kind.ToString(), $"#{p.Step} {p.Message}"));
        };
        _runtime.TaskFinished += r => Dispatcher.UIThread.Post(() => OnTaskFinished(r));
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
    private bool _isBusy;
    [ObservableProperty] private string _currentTaskTitle = "Waiting for work";
    [ObservableProperty] private string _currentTaskDetail = "Tasks from the chat will appear here.";
    [ObservableProperty] private string? _lastResult;

    // Settings form
    [ObservableProperty] private string _pairingKeyInput = "";
    [ObservableProperty] private string _pairedWith = "Not paired yet.";
    [ObservableProperty] private string _serverUrl = "";
    [ObservableProperty] private string _deviceToken = "";
    [ObservableProperty] private string _applicationsText = "";
    [ObservableProperty] private bool _startWithWindows = true;
    [ObservableProperty] private bool _showOverlay = true;
    [ObservableProperty] private bool _overlayBlue;
    [ObservableProperty] private bool _detailedLogging;
    [ObservableProperty] private bool _recordSessions;
    [ObservableProperty] private string _routineFolder = "";

    /// <summary>Shown when no folder is set: where routines save files by default.</summary>
    public string RoutineFolderPlaceholder { get; } = FlowDesk.Agent.Routines.WebRoutineOptions.DefaultDownloadFolder();
    [ObservableProperty] private bool _onlyListedApplications;
    [ObservableProperty] private string? _settingsMessage;

    public string LogFolder => AppLogging.Directory;

    // Wording that differs on a Mac or Linux. On Windows each is the original text.
    private static bool IsMac => OperatingSystem.IsMacOS();
    private static bool IsLinux => OperatingSystem.IsLinux();
    public bool CanShowOverlay => !IsMac && !IsLinux;
    public string StartAtLoginText => IsMac ? "Start FlowDesk when I log in to this Mac"
        : IsLinux ? "Start FlowDesk when I log in to this desktop"
        : "Start FlowDesk when I sign in to Windows";
    public string ApplicationsHelpText => IsMac
        ? "FlowDesk opens the applications in the Applications folder by name (Terminal and system tools excepted). Add others here, one per line:  Name = /Applications/App.app | optional arguments"
        : IsLinux
        ? "FlowDesk opens the applications in the applications menu by name (terminals and system tools excepted). Add others here, one per line:  Name = /usr/bin/app or /path/app.desktop | optional arguments"
        : "FlowDesk opens the applications in the Start menu by name (command shells and system tools excepted). Add others here, one per line:  Name = C:\\path\\app.exe | optional arguments";
    public string ApplicationsPlaceholder => IsMac ? "Billing = /Applications/Billing.app"
        : IsLinux ? "Billing = /opt/billing/billing"
        : "Billing = C:\\Tools\\billing.exe";

    public string Version => $"v{AgentInfo.Version.Split('+')[0]}";

    public string StatusLine => IsBusy ? $"FlowDesk: working on a task ({ConnectionText})" : $"FlowDesk: {ConnectionText}";

    [RelayCommand(CanExecute = nameof(IsBusy))]
    private void Stop()
    {
        _log.LogInformation("Stop requested from the window");
        _runtime.CancelCurrentTask();
        AddActivity("Info", "Stop requested.");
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

        if (!TryParseApplications(ApplicationsText, out var apps, out var error))
        {
            SettingsMessage = error;
            return;
        }

        if (!string.IsNullOrWhiteSpace(ServerUrl) &&
            (!Uri.TryCreate(ServerUrl.Trim(), UriKind.Absolute, out var uri) || !PairingKey.IsSupportedScheme(uri.Scheme)))
        {
            SettingsMessage = "The server address must look like https://flowdesk.example.com (or wss://flowdesk.example.com).";
            return;
        }

        if (_runtime.IsBusy)
        {
            SettingsMessage = "Wait for the current task to finish, or stop it, before changing settings.";
            return;
        }

        var settings = new FlowDeskSettings
        {
            ServerUrl = ServerUrl.Trim(),
            DeviceToken = DeviceToken.Trim(),
            Applications = apps,
            StartWithWindows = StartWithWindows,
            ShowOverlay = ShowOverlay,
            OverlayColor = OverlayBlue ? OverlayColor.Blue : OverlayColor.Green,
            DetailedLogging = DetailedLogging,
            RecordSessions = RecordSessions,
            RoutineFolder = RoutineFolder.Trim(),
            OnlyListedApplications = OnlyListedApplications,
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
    private void OpenRoutineFolder()
    {
        var folder = string.IsNullOrWhiteSpace(RoutineFolder) ? RoutineFolderPlaceholder : RoutineFolder.Trim();
        try
        {
            Directory.CreateDirectory(folder);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(folder) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not open the folder for web routine downloads");
            SettingsMessage = $"Could not open {folder}: {ex.Message}";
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
        StartWithWindows = settings.StartWithWindows;
        ShowOverlay = settings.ShowOverlay;
        OverlayBlue = settings.OverlayColor == OverlayColor.Blue;
        DetailedLogging = settings.DetailedLogging;
        RecordSessions = settings.RecordSessions;
        RoutineFolder = settings.RoutineFolder;
        OnlyListedApplications = settings.OnlyListedApplications;
        ApplicationsText = string.Join(Environment.NewLine, settings.Applications.Select(a =>
            string.IsNullOrWhiteSpace(a.Arguments) ? $"{a.Name} = {a.Path}" : $"{a.Name} = {a.Path} | {a.Arguments}"));
    }

    /// <summary>Parses lines of "Name = C:\path\app.exe | optional arguments".</summary>
    internal static bool TryParseApplications(string text, out List<AllowedApplication> apps, out string? error)
    {
        apps = [];
        error = null;
        var lineNumber = 0;
        foreach (var raw in (text ?? "").Split('\n'))
        {
            lineNumber++;
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;

            var eq = line.IndexOf('=');
            if (eq <= 0)
            {
                error = $"Line {lineNumber}: use the form  Name = C:\\path\\to\\app.exe";
                return false;
            }

            var name = line[..eq].Trim();
            var rest = line[(eq + 1)..].Trim();
            var bar = rest.IndexOf('|');
            var path = (bar >= 0 ? rest[..bar] : rest).Trim().Trim('"');
            var args = bar >= 0 ? rest[(bar + 1)..].Trim() : null;

            if (path.Length == 0)
            {
                error = $"Line {lineNumber}: the path for '{name}' is empty.";
                return false;
            }

            apps.Add(new AllowedApplication(name, path, string.IsNullOrEmpty(args) ? null : args));
        }
        return true;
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
        RaiseStatus();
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
