using Avalonia;

namespace Aura;

internal sealed class Program
{
    // Avalonia isn't ready until AppMain is called: don't use Avalonia APIs
    // or third-party code that touches SynchronizationContext before then.
    [STAThread]
    public static void Main(string[] args) => BuildAvaloniaApp()
        .StartWithClassicDesktopLifetime(args);

    // Also used by the visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
