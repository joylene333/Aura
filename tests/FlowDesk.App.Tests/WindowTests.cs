using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FlowDesk.Agent;
using FlowDesk.Agent.Hosting;
using FlowDesk.Contracts;
using FlowDesk.Services;
using FlowDesk.ViewModels;
using FlowDesk.Views;

namespace FlowDesk.WindowTesting;

/// <summary>FlowDesk's window, without a screen: the connect screen comes first and stays until the server accepts this
/// computer, and the work comes after it. FLOWDESK_WINDOW_PICTURES names a folder to save a picture of each state in.</summary>
public sealed class WindowTests : IDisposable
{
    private const string Server = "wss://flowdesk.example.org";
    private static readonly HeadlessUnitTestSession Session = HeadlessUnitTestSession.StartNew(typeof(TestApp));

    private readonly string _folder = Directory.CreateTempSubdirectory("flowdesk-window-").FullName;
    private readonly FakeRuntime _runtime = new();
    private readonly List<FlowDeskSettings> _applied = [];
    private readonly ManualResetEventSlim _maySave = new(true);
    private MainWindowViewModel _model = null!;
    private MainWindow _window = null!;

    public void Dispose()
    {
        _maySave.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    private static string Key(string server = Server, string token = "test-token") => PairingKey.Create(server, token);

    private static FlowDeskSettings Paired() => new() { ServerUrl = Server, DeviceToken = "old-token", RoutineFolder = "/home/robin/Reports" };

    private Task InWindow(FlowDeskSettings settings, Action test) => InWindow(settings, () => { test(); return Task.CompletedTask; });

    private Task InWindow(FlowDeskSettings settings, Func<Task> test) => Session.Dispatch(async () =>
    {
        _model = new MainWindowViewModel(_runtime, new SlowStore(_folder, _maySave), settings, _applied.Add);
        _window = new MainWindow { DataContext = _model, AllowClose = true };
        _window.Show();
        try { await test(); }
        finally { _window.Close(); }
        return true;
    }, CancellationToken.None);

    private void Report(ConnectionState state, string message)
    {
        _runtime.Report(state, message);
        Dispatcher.UIThread.RunJobs();
    }

    private bool Shows<T>() where T : Control => _window.GetVisualDescendants().OfType<T>().Single().IsEffectivelyVisible;

    private bool Says(string text) =>
        _window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text?.Contains(text) == true);

    private void Picture(string name)
    {
        if (Environment.GetEnvironmentVariable("FLOWDESK_WINDOW_PICTURES") is not { Length: > 0 } folder) return;
        foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
        {
            _window.SetCurrentValue(ThemeVariantScope.RequestedThemeVariantProperty, theme);
            Dispatcher.UIThread.RunJobs();
            _window.CaptureRenderedFrame()?.Save(Path.Combine(folder, $"{name}-{theme}.png"), new PngBitmapEncoderOptions());
        }
        _window.SetCurrentValue(ThemeVariantScope.RequestedThemeVariantProperty, _model.ThemeVariant);
    }

    [Fact]
    public Task A_new_computer_is_asked_for_its_key_and_shows_the_work_once_connected() => InWindow(new FlowDeskSettings(), async () =>
    {
        Assert.True(Shows<ConnectView>());
        Assert.False(Shows<WorkView>());
        Assert.False(_model.CanGoBack);
        Picture("connect");

        _model.PairingKeyInput = $"  {Key()}  ";
        Dispatcher.UIThread.RunJobs();
        Assert.True(Says($"This key connects to {Server}"));
        await _model.ConnectCommand.ExecuteAsync(null);
        Report(ConnectionState.Connecting, "Connecting…");
        Assert.True(Shows<ConnectView>() && _model.IsPairing); // saved, but not connected yet
        Assert.Equal((Server, "test-token"), (_runtime.Used[^1].ServerUrl, _runtime.Used[^1].DeviceToken));
        Assert.True(new SettingsStore(_folder).Load().ServerUrl == Server && _applied.Count == 1);

        Report(ConnectionState.Disconnected, "Unable to connect to the remote server. Retrying in 2s.");
        Assert.True(Shows<ConnectView>() && Says("Retrying in 2s."));
        Picture("connecting");

        Report(ConnectionState.Connected, $"Connected to {Server}.");
        Assert.True(Shows<WorkView>());
        Assert.False(Shows<ConnectView>());
        Assert.Equal((0, "", null), (_model.SelectedTab, _model.PairingKeyInput, _model.ConnectProblem));
        Picture("idle");
    });

    [Theory]
    [InlineData("", "Paste the pairing key first.")]
    [InlineData("hello", "That is not a FlowDesk pairing key.")]
    public Task A_wrong_key_is_said_and_nothing_is_saved(string key, string problem) => InWindow(new FlowDeskSettings(), async () =>
    {
        _model.PairingKeyInput = key;
        await _model.ConnectCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        Assert.True(Says(problem));
        Assert.Empty(_runtime.Used);
        Assert.Empty(Directory.GetFiles(_folder));
        if (key.Length > 0) Picture("wrong-key");
    });

    [Fact]
    public Task The_address_and_token_can_be_typed_in() => InWindow(new FlowDeskSettings(), async () =>
    {
        _model.SwitchEntryCommand.Execute(null);
        Picture("manual");
        _model.ServerUrl = "flowdesk.example.org";
        await _model.ConnectCommand.ExecuteAsync(null);
        Assert.StartsWith("The server address must look like", _model.ConnectProblem);
        _model.ServerUrl = " https://flowdesk.example.org ";
        await _model.ConnectCommand.ExecuteAsync(null);
        Assert.Equal("Enter the device token too.", _model.ConnectProblem);
        _model.DeviceToken = "typed-token";
        await _model.ConnectCommand.ExecuteAsync(null);
        Assert.Equal(("https://flowdesk.example.org", "typed-token"), (_runtime.Used[^1].ServerUrl, _runtime.Used[^1].DeviceToken));
    });

    [Fact]
    public Task A_paired_computer_opens_on_its_work_even_when_the_server_is_away() => InWindow(Paired(), () =>
    {
        Assert.True(Shows<WorkView>());
        Report(ConnectionState.Disconnected, "Unable to connect to the remote server. Retrying in 2s.");
        Assert.True(Shows<WorkView>() && Says("Offline"));
    });

    [Fact]
    public Task A_start_that_fails_is_shown() => InWindow(Paired(), async () =>
    {
        _runtime.StartFailure = new TypeLoadException("Could not load a type.");
        await _model.StartAsync();
        Assert.True(Says("Offline"));
        Assert.Contains("could not start", _model.ConnectionDetail);
    });

    [Fact]
    public Task A_refused_computer_is_asked_for_a_new_key() => InWindow(Paired(), () =>
    {
        _runtime.PairingRefused = true;
        Report(ConnectionState.Disconnected, "The server no longer accepts this computer's pairing.");
        Assert.True(Shows<ConnectView>() && Says("no longer accepts"));
        Picture("refused");
    });

    [Fact]
    public Task Another_key_replaces_the_pairing_only_once_it_works() => InWindow(Paired(), async () =>
    {
        Report(ConnectionState.Connected, "Connected.");
        _model.ChangePairingCommand.Execute(null);
        Assert.True(_model.CanGoBack);
        Report(ConnectionState.Reconnecting, "Lost.");
        Report(ConnectionState.Connected, "Connected."); // the pairing there is, while a person looks for the new key
        Assert.True(Shows<ConnectView>());
        Picture("change");

        _model.PairingKeyInput = Key(token: "refused-token");
        await _model.ConnectCommand.ExecuteAsync(null);
        _runtime.PairingRefused = true;
        Report(ConnectionState.Disconnected, "Refused.");
        Assert.True(Shows<ConnectView>() && _model.CanGoBack);
        _runtime.PairingRefused = false;
        await _model.GoBackCommand.ExecuteAsync(null);
        Assert.True(Shows<WorkView>());
        Assert.Equal("old-token", _runtime.Used[^1].DeviceToken);

        _model.ChangePairingCommand.Execute(null);
        _model.PairingKeyInput = Key(token: "slow-token");
        await _model.ConnectCommand.ExecuteAsync(null);
        await _model.CancelPairingCommand.ExecuteAsync(null);
        Assert.Equal("old-token", _runtime.Used[^1].DeviceToken);
        Assert.Equal("old-token", new SettingsStore(_folder).Load().DeviceToken);
        Assert.Equal("/home/robin/Reports", _runtime.Used[^1].RoutineFolder); // only the pairing changes
    });

    [Fact]
    public Task News_of_the_old_connection_does_not_end_a_pairing_still_being_saved() => InWindow(Paired(), async () =>
    {
        _model.ChangePairingCommand.Execute(null);
        _model.PairingKeyInput = Key(token: "new-token");
        _maySave.Reset(); // the system's keyring asks the person for its password
        var connecting = _model.ConnectCommand.ExecuteAsync(null);
        Report(ConnectionState.Connected, "Connected."); // with the old key
        Assert.True(Shows<ConnectView>() && _model.IsPairing && !_model.CanCancelPairing);
        Assert.Empty(_runtime.Used);
        _maySave.Set();
        await connecting;
        Assert.True(Shows<ConnectView>() && _model.CanCancelPairing);
        Report(ConnectionState.Connected, "Connected.");
        Assert.True(Shows<WorkView>());
        Assert.Equal("new-token", _runtime.Used[^1].DeviceToken);
    });

    [Fact]
    public Task No_new_pairing_while_flowdesk_works() => InWindow(Paired(), async () =>
    {
        _runtime.IsBusy = true;
        _model.ChangePairingCommand.Execute(null);
        _model.PairingKeyInput = Key();
        await _model.ConnectCommand.ExecuteAsync(null);
        Assert.StartsWith("FlowDesk is still working.", _model.ConnectProblem);
        Assert.Empty(_runtime.Used);
    });

    [Fact]
    public Task The_work_and_the_settings_are_shown() => InWindow(Paired(), () =>
    {
        Report(ConnectionState.Connected, $"Connected to {Server}.");
        _runtime.Start(new RunningTask("task-0001", "Open Excel, enter the three orders of Lakeside Supplies in a new workbook, and tell me the total.", "Excel", "test-model", DateTimeOffset.Now));
        foreach (var line in new[] { "Opened Excel", "Typed 4 rows", "Pressed ctrl+Home" }) _runtime.Progress(ProgressKind.Action, line);
        Dispatcher.UIThread.RunJobs();
        Assert.True(Says("Working in Excel") && _model.StopCommand.CanExecute(null));
        Picture("working");
        _runtime.Finish(new TaskResult { TaskId = "task-0001", Outcome = TaskOutcome.Succeeded, Summary = "Entered the three orders. The total in D5 is 1,850.", StepsTaken = 9, Duration = TimeSpan.FromSeconds(74) });
        Dispatcher.UIThread.RunJobs();
        Assert.True(Says("Waiting for work") && Says("Done: Entered the three orders."));
        Assert.False(_model.StopCommand.CanExecute(null));
        Picture("done");
        _model.SelectedTab = 1;
        Dispatcher.UIThread.RunJobs();
        Assert.True(Says("/home/robin/Reports") && Says(Server));
        Picture("settings");
        (_window.Width, _window.Height) = (_window.MinWidth, _window.MinHeight);
        Dispatcher.UIThread.RunJobs();
        Picture("settings-small");
        _model.SelectedTab = 0;
        Dispatcher.UIThread.RunJobs();
        Picture("done-small");
        _model.IsConnectScreen = true;
        Dispatcher.UIThread.RunJobs();
        Picture("change-small");
    });

    [Fact]
    public Task The_window_is_light_until_another_theme_is_chosen_and_the_choice_is_kept() => InWindow(Paired(), async () =>
    {
        Application.Current!.RequestedThemeVariant = ThemeVariant.Dark; // the computer is set to dark
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(ThemeVariant.Light, _window.ActualThemeVariant);
            Report(ConnectionState.Connected, "Connected.");
            _model.SelectedTab = 1;
            Dispatcher.UIThread.RunJobs();
            var buttons = _window.GetVisualDescendants().OfType<RadioButton>().ToDictionary(b => (string)b.Content!);
            Assert.True(buttons["Light"].IsChecked == true && buttons["Dark"].IsChecked == false && buttons["System"].IsChecked == false);

            Press(buttons["Dark"]);
            Assert.Equal((ThemeVariant.Dark, WindowTheme.Dark), (_window.ActualThemeVariant, Saved()));
            Assert.False(buttons["Light"].IsChecked);
            if (Environment.GetEnvironmentVariable("FLOWDESK_WINDOW_PICTURES") is { Length: > 0 } folder)
                _window.CaptureRenderedFrame()?.Save(Path.Combine(folder, "theme-dark-chosen.png"), new PngBitmapEncoderOptions());
            Press(buttons["Light"]);
            Assert.Equal((ThemeVariant.Light, WindowTheme.Light), (_window.ActualThemeVariant, Saved()));
            Press(buttons["System"]);
            Assert.Equal((ThemeVariant.Dark, WindowTheme.System), (_window.ActualThemeVariant, Saved()));
            Assert.Empty(_runtime.Used); // the connection is left alone

            // The server's settings and another pairing do not change it.
            _runtime.Send(new ComputerSettings { RecordSessions = true });
            Dispatcher.UIThread.RunJobs();
            Assert.True(new SettingsStore(_folder).Load() is { RecordSessions: true, Theme: WindowTheme.System });
            Press(buttons["Dark"]);
            _model.ChangePairingCommand.Execute(null);
            _model.PairingKeyInput = Key(token: "slow-token");
            await _model.ConnectCommand.ExecuteAsync(null);
            Assert.Equal(WindowTheme.Dark, Saved());
            await _model.CancelPairingCommand.ExecuteAsync(null);
            Assert.True(new SettingsStore(_folder).Load() is { DeviceToken: "old-token", Theme: WindowTheme.Dark });
        }
        finally { Application.Current!.RequestedThemeVariant = ThemeVariant.Default; }
    });

    [Theory]
    [InlineData("{}", WindowTheme.Light)] // saved before there was a theme
    [InlineData("""{"Theme":"sepia"}""", WindowTheme.Light)]
    [InlineData("""{"Theme":"dark"}""", WindowTheme.Dark)]
    [InlineData("""{"Theme":"system"}""", WindowTheme.System)]
    public void The_theme_is_read_from_the_settings_file(string file, WindowTheme theme)
    {
        File.WriteAllText(Path.Combine(_folder, "settings.json"), file);
        Assert.Equal(theme, Saved());
    }

    private WindowTheme Saved() => new SettingsStore(_folder).Load().Theme;

    /// <summary>Presses it with the mouse, where it is drawn.</summary>
    private void Press(Control button)
    {
        button.BringIntoView();
        Dispatcher.UIThread.RunJobs();
        var at = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), _window)!.Value;
        _window.MouseDown(at, Avalonia.Input.MouseButton.Left);
        _window.MouseUp(at, Avalonia.Input.MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    private sealed class SlowStore(string folder, ManualResetEventSlim maySave) : SettingsStore(folder)
    {
        public override void Save(FlowDeskSettings settings)
        {
            maySave.Wait(TimeSpan.FromSeconds(10));
            base.Save(settings);
        }
    }

    private sealed class FakeRuntime : IAgentRuntime
    {
        public event Action<ConnectionState, string?>? ConnectionStateChanged;
        public event Action<RunningTask>? TaskStarted;
        public event Action<TaskProgress>? ProgressReported;
        public event Action<TaskResult>? TaskFinished;
        public event Action<WebRunStarted>? WebRunStarted { add { } remove { } }
        public event Action<WebRunProgress>? WebRunProgressed { add { } remove { } }
        public event Action<WebRunFinished>? WebRunFinished { add { } remove { } }
        public event Action<ComputerSettings>? SettingsReceived;
        public void Send(ComputerSettings settings) => SettingsReceived?.Invoke(settings);

        public List<FlowDeskSettings> Used { get; } = [];
        public bool IsBusy { get; set; }
        public int ActiveWebRuns => 0;
        public bool PairingRefused { get; set; }
        public Exception? StartFailure { get; set; }
        public Task ApplyAsync(FlowDeskSettings settings)
        {
            Used.Add(settings);
            return StartFailure is { } failure ? Task.FromException(failure) : Task.CompletedTask;
        }
        public void CancelCurrentTask() { }
        public int StopWebRuns() => 0;

        private int _step;
        public void Report(ConnectionState state, string message) => ConnectionStateChanged?.Invoke(state, message);
        public void Start(RunningTask task) => TaskStarted?.Invoke(task);
        public void Progress(ProgressKind kind, string text) => ProgressReported?.Invoke(new TaskProgress { TaskId = "task-0001", Step = ++_step, Kind = kind, Message = text });
        public void Finish(TaskResult result) => TaskFinished?.Invoke(result);
    }
}

/// <summary>The app with its real styles, drawn in memory.</summary>
public static class TestApp
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<FlowDesk.App>().UseSkia().WithInterFont()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}
