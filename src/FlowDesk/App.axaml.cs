using FlowDesk.Services;
using FlowDesk.ViewModels;
using FlowDesk.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;

namespace FlowDesk;

public partial class App : Application
{
    private AgentRuntime? _runtime;
    private MainWindow? _window;
    private TrayIcon? _tray;
    private NativeMenuItem? _stopItem;
    private readonly ILogger _log = AppLogging.For<App>();

    /// <summary>Set by <see cref="Program"/>; disposed on exit.</summary>
    public static SingleInstance? Instance { get; set; }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    /// <summary>After the rename, replaces the old sign-in entry (it starts an exe that is gone) with FlowDesk's.</summary>
    private void MoveStartupEntry(bool startWithWindows)
    {
        try { WindowsStartup.Apply(startWithWindows); }
        catch (Exception ex) { _log.LogWarning(ex, "Could not update the start-at-sign-in entry; save the settings to try again"); }
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // FlowDesk lives in the tray: closing the window must not end the app.
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            var store = new SettingsStore(logger: AppLogging.For<SettingsStore>());
            var settings = store.Load();
            AppLogging.Apply(settings);
            if (store.Migrated) MoveStartupEntry(settings.StartWithWindows);
            _runtime = new AgentRuntime(AppLogging.Factory);

            var viewModel = new MainWindowViewModel(_runtime, store, settings);
            _window = new MainWindow { DataContext = viewModel };

            viewModel.TaskStartedRequestHide += () => _window.Hide(); // keep the window off the screen FlowDesk is driving
            viewModel.StatusChanged += status =>
            {
                if (_tray is not null) _tray.ToolTipText = status;
                if (_stopItem is not null) _stopItem.IsEnabled = _runtime.IsBusy;
            };

            CreateTrayIcon(desktop);

            var startedByWindows = desktop.Args?.Contains(WindowsStartup.BackgroundFlag) == true;
            _log.LogInformation("Started {How}; {Paired}", startedByWindows ? "by Windows at sign-in" : "by the user",
                settings.IsPaired ? "paired" : "not paired yet");
            if (!settings.IsPaired || !startedByWindows)
                ShowWindow();

            Instance?.ListenForShowRequests(() => Dispatcher.UIThread.Post(() =>
            {
                _log.LogInformation("FlowDesk was started again; showing the existing window");
                ShowWindow();
            }));
            desktop.ShutdownRequested += (_, _) =>
            {
                _log.LogInformation("Windows is shutting down or signing out; FlowDesk is closing");
                Instance?.Dispose();
            };
            // Log an error in the window and keep FlowDesk running: one failed update of the window must
            // not end the app (and with it a task the user is watching in the chat).
            Dispatcher.UIThread.UnhandledException += (_, e) =>
            {
                _log.LogCritical(e.Exception, "Unhandled error in the window; FlowDesk keeps running");
                e.Handled = true;
            };

            _ = _runtime.ApplyAsync(settings);
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void CreateTrayIcon(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var open = new NativeMenuItem("Open FlowDesk");
        open.Click += (_, _) => ShowWindow();

        _stopItem = new NativeMenuItem("Stop current task") { IsEnabled = false };
        _stopItem.Click += (_, _) =>
        {
            _log.LogInformation("Stop requested from the tray menu");
            _runtime?.CancelCurrentTask();
        };

        var quit = new NativeMenuItem("Quit FlowDesk");
        quit.Click += async (_, _) =>
        {
            _log.LogInformation("Quit requested from the tray menu");
            try { await QuitAsync(desktop); }
            catch (Exception ex)
            {
                // An async event handler has no caller to catch its error: log it and still quit.
                _log.LogError(ex, "Could not stop FlowDesk cleanly; quitting anyway");
                desktop.Shutdown();
            }
        };

        _tray = new TrayIcon
        {
            Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://FlowDesk/Assets/flowdesk.ico"))),
            ToolTipText = "FlowDesk",
            Menu = new NativeMenu { Items = { open, _stopItem, new NativeMenuItemSeparator(), quit } },
            IsVisible = true,
        };
        _tray.Clicked += (_, _) => ShowWindow();

        TrayIcon.SetIcons(this, [_tray]);
    }

    private void ShowWindow()
    {
        if (_window is null) return;
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    private async Task QuitAsync(IClassicDesktopStyleApplicationLifetime desktop)
    {
        if (_runtime is not null) await _runtime.DisposeAsync();
        if (_tray is not null) _tray.IsVisible = false;
        if (_window is not null)
        {
            _window.AllowClose = true;
            _window.Close();
        }
        desktop.Shutdown();
    }
}
