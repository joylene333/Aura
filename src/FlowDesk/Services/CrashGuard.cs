using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;

namespace FlowDesk.Services;

/// <summary>
/// FlowDesk's last line of defence against errors nothing else handled. All of it is set up here, in one place:
/// <list type="bullet">
/// <item>An error in the window or the tray menu (the UI thread) is logged and FlowDesk keeps running.</item>
/// <item>A background operation whose error nobody looked at is logged and ignored.</item>
/// <item>Code that must not end the process (threads, event handlers, window procedures) runs through
/// <see cref="Agent.Guard"/>, which logs the error and goes on.</item>
/// <item>What .NET does not let any code survive (an error that leaves a thread, a native crash such as an access
/// violation or ExecutionEngineException, a stack overflow) ends the process, so FlowDesk starts again by itself:
/// it starts a new copy when it sees the error, and Windows restarts it after a native crash. It gives up after
/// <see cref="MaxRestarts"/> restarts in <see cref="RestartWindow"/>, so a fault at start-up cannot loop.</item>
/// </list>
/// While a debugger is attached nothing restarts, so the error stays in front of the developer.
/// </summary>
public static class CrashGuard
{
    /// <summary>Added to the command line of a FlowDesk started again after a crash.</summary>
    public const string RestartFlag = "--restarted-after-crash";

    public const int MaxRestarts = 3;
    public static readonly TimeSpan RestartWindow = TimeSpan.FromMinutes(10);

    private static readonly string RestartHistory =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "FlowDesk", "restarts.txt");

    private static ILogger _log = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
    private static int _restarting;

    /// <summary>Call first thing in Main, after the log has started.</summary>
    public static void Install(string[] args)
    {
        _log = AppLogging.For(nameof(CrashGuard));

        AppDomain.CurrentDomain.UnhandledException += (_, e) => OnFatalError(e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            _log.LogError(e.Exception, "A background operation failed and nothing handled the error; FlowDesk keeps running");
            e.SetObserved();
        };

        if (args.Contains(RestartFlag))
            _log.LogWarning("FlowDesk started again after a crash. A task that was running then has stopped; the log above has the error");

        // A native crash cannot be caught at all: ask Windows to start FlowDesk again after one (Windows does so
        // once FlowDesk has run for a minute, so a crash at start-up does not loop). Not after updates or reboots.
        if (OperatingSystem.IsWindows() && !Debugger.IsAttached)
        {
            try
            {
                var result = RegisterApplicationRestart($"{WindowsStartup.BackgroundFlag} {RestartFlag}", RestartNoPatch | RestartNoReboot);
                if (result != 0) _log.LogDebug("Windows did not register FlowDesk for restart after a crash (0x{Result:X8})", result);
            }
            catch (Exception ex) { _log.LogDebug(ex, "Could not register FlowDesk for restart after a crash"); }
        }
    }

    /// <summary>Call once Avalonia is running: errors on the UI thread are logged and do not end FlowDesk.</summary>
    public static void AttachToWindow()
    {
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            _log.LogCritical(e.Exception, "Unhandled error in the window; FlowDesk keeps running");
            e.Handled = true;
        };
    }

    /// <summary>The process is ending because of an error: log it and start FlowDesk again.</summary>
    private static void OnFatalError(Exception? error)
    {
        try
        {
            _log.LogCritical(error, "FlowDesk crashed");
            AppLogging.Flush(TimeSpan.FromSeconds(2));
        }
        catch { /* keep going: restarting matters more */ }

        if (Interlocked.Exchange(ref _restarting, 1) == 1 || Debugger.IsAttached) return;
        try
        {
            if (!MayRestart(DateTimeOffset.UtcNow))
            {
                _log.LogCritical("FlowDesk crashed {Max} times in {Minutes} minutes, so it does not start again by itself. Start it from the Start menu",
                    MaxRestarts, RestartWindow.TotalMinutes);
                AppLogging.Flush(TimeSpan.FromSeconds(1));
                if (OperatingSystem.IsWindows()) UnregisterApplicationRestart();
                return;
            }
            if (Environment.ProcessPath is not { } program) return;

            // This process starts the new copy itself, so Windows must not start another one.
            if (OperatingSystem.IsWindows()) UnregisterApplicationRestart();
            var start = new ProcessStartInfo(program) { UseShellExecute = false };
            start.ArgumentList.Add(WindowsStartup.BackgroundFlag);
            start.ArgumentList.Add(RestartFlag);
            using (Process.Start(start)) { }
            _log.LogWarning("Starting FlowDesk again");
            AppLogging.Flush(TimeSpan.FromSeconds(1));
        }
        catch (Exception ex)
        {
            try { _log.LogError(ex, "Could not start FlowDesk again"); } catch { }
        }
    }

    private static bool MayRestart(DateTimeOffset now) => Agent.Hosting.RestartLimit.TryRecord(RestartHistory, now, MaxRestarts, RestartWindow);

    private const int RestartNoPatch = 4, RestartNoReboot = 8;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterApplicationRestart(string commandLineArgs, int flags);

    [DllImport("kernel32.dll")]
    private static extern int UnregisterApplicationRestart();
}
