using FlowDesk.Services;
using Avalonia;
using Microsoft.Extensions.Logging;

namespace FlowDesk;

internal sealed class Program
{
    // Avalonia isn't ready until AppMain is called: don't use Avalonia APIs
    // or third-party code that touches SynchronizationContext before then.
    [STAThread]
    public static int Main(string[] args)
    {
        AppLogging.Start();
        CrashGuard.Install(args);
        var log = AppLogging.For<Program>();
        try
        {
            if (args.Contains(CheckBuildFlag)) return CheckBuild(log);

            // Started again after a crash: the crashed copy may still be closing, so wait for it.
            var instance = SingleInstance.TryAcquire(
                args.Contains(CrashGuard.RestartFlag) ? TimeSpan.FromSeconds(20) : TimeSpan.Zero);
            if (instance is null)
            {
                log.LogInformation("FlowDesk is already running for this user; asked it to show its window");
                return 0; // already running: the existing instance shows its window
            }

            App.Instance = instance;
            Avalonia.Logging.Logger.Sink = new AvaloniaLogSink(AppLogging.For("Avalonia"));
            var exitCode = BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
            log.LogInformation("FlowDesk is exiting with code {ExitCode}", exitCode);
            return exitCode;
        }
        catch (Exception ex)
        {
            log.LogCritical(ex, "FlowDesk stopped because of an error");
            throw;
        }
        finally
        {
            AppLogging.Stop();
        }
    }

    /// <summary>
    /// Checks this build and ends, for whoever makes the installer: exit code 0 when FlowDesk's names are all there, 1 when
    /// an obfuscator renamed something FlowDesk needs. The names are written to the output and to FlowDesk's log.
    /// </summary>
    private const string CheckBuildFlag = "--check-build";

    private static int CheckBuild(ILogger log)
    {
        var lost = SettingsStore.LostNames();
        if (lost.Count == 0)
        {
            Console.WriteLine("FlowDesk's build is fine: every name it needs is there.");
            log.LogInformation("Build check passed");
            return 0;
        }
        Console.WriteLine($"{Agent.KeptNames.Problem}\n{string.Join("\n", lost)}");
        log.LogCritical("{Problem} Lost: {Names}", Agent.KeptNames.Problem, string.Join(", ", lost));
        return 1;
    }

    // Also used by the visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont();
}
