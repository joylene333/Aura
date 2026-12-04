using Aura.Services;
using Aura.ViewModels;
using Aura.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;

namespace Aura;

public partial class App : Application
{
    private AgentRuntime? _runtime;
    private MainWindow? _window;
    private TrayIcon? _tray;
    private NativeMenuItem? _stopItem;

    /// <summary>Set by <see cref="Program"/>; disposed on exit.</summary>
    public static SingleInstance? Instance { get; set; }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Aura lives in the tray: closing the window must not end the app.
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            var store = new SettingsStore();
            var settings = store.Load();
            _runtime = new AgentRuntime();

            var viewModel = new MainWindowViewModel(_runtime, store, settings);
            _window = new MainWindow { DataContext = viewModel };

            viewModel.TaskStartedRequestHide += () => _window.Hide(); // keep the window off the screen Aura is driving
            viewModel.StatusChanged += status =>
            {
                if (_tray is not null) _tray.ToolTipText = status;
                if (_stopItem is not null) _stopItem.IsEnabled = _runtime.IsBusy;
            };

            CreateTrayIcon(desktop);

            var startedByWindows = desktop.Args?.Contains(WindowsStartup.BackgroundFlag) == true;
            if (!settings.IsPaired || !startedByWindows)
                ShowWindow();

            Instance?.ListenForShowRequests(() => Dispatcher.UIThread.Post(ShowWindow));
            desktop.ShutdownRequested += (_, _) => Instance?.Dispose();

            _ = _runtime.ApplyAsync(settings);
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void CreateTrayIcon(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var open = new NativeMenuItem("Open Aura");
        open.Click += (_, _) => ShowWindow();

        _stopItem = new NativeMenuItem("Stop current task") { IsEnabled = false };
        _stopItem.Click += (_, _) => _runtime?.CancelCurrentTask();

        var quit = new NativeMenuItem("Quit Aura");
        quit.Click += async (_, _) => await QuitAsync(desktop);

        _tray = new TrayIcon
        {
            Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://Aura/Assets/aura.ico"))),
            ToolTipText = "Aura",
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
