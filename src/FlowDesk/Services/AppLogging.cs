using System.Diagnostics;
using System.Runtime.InteropServices;
using FlowDesk.Agent.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowDesk.Services;

/// <summary>
/// The app's log: daily files in %LocalAppData%\FlowDesk\logs, kept for 14 days. Secrets are always
/// masked; customer data (text FlowDesk types, chat answers, task data) is written only when detailed
/// logging is switched on in Settings.
/// </summary>
public static class AppLogging
{
    private static FileLoggerProvider? _provider;
    private static ILoggerFactory _factory = NullLoggerFactory.Instance;

    public static string Directory { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FlowDesk", "logs");

    public static ILoggerFactory Factory => _factory;

    public static ILogger<T> For<T>() => _factory.CreateLogger<T>();

    public static ILogger For(string category) => _factory.CreateLogger(category);

    /// <summary>Starts logging and records crashes. Never throws: FlowDesk runs without a log rather than not at all.</summary>
    public static void Start()
    {
        try
        {
            _provider = new FileLoggerProvider(new FileLoggerOptions { Directory = Directory });
            _factory = LoggerFactory.Create(builder => builder
                .SetMinimumLevel(LogLevel.Trace) // the file provider applies the level chosen in Settings
                .AddFilter("Microsoft", LogLevel.Warning)
                .AddFilter("System", LogLevel.Warning)
                .AddProvider(_provider));
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"FlowDesk could not start its log in {Directory}: {ex.Message}");
            return;
        }

        var log = For("FlowDesk");
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            log.LogCritical(e.ExceptionObject as Exception, "FlowDesk crashed");
            _provider?.Flush(TimeSpan.FromSeconds(2));
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            log.LogError(e.Exception, "A background operation failed and nothing handled the error");
            e.SetObserved();
        };

        log.LogInformation("FlowDesk {Version} starting on {OS} ({Architecture}), .NET {Runtime}, process {ProcessId}{Elevated}",
            Agent.Hosting.AgentInfo.Version, RuntimeInformation.OSDescription, RuntimeInformation.OSArchitecture,
            Environment.Version, Environment.ProcessId, Environment.IsPrivilegedProcess ? ", running as administrator" : "");
    }

    /// <summary>Applies the logging choices from Settings.</summary>
    public static void Apply(FlowDeskSettings settings)
    {
        if (_provider is null) return;
        var changed = _provider.Detailed != settings.DetailedLogging;
        _provider.Detailed = settings.DetailedLogging;
        _provider.MinimumLevel = settings.DetailedLogging ? LogLevel.Debug : LogLevel.Information;
        if (changed)
            For("FlowDesk").LogInformation(settings.DetailedLogging
                ? "Detailed logging is on: typed text, chat answers and task data are written in full (secrets are still masked)"
                : "Detailed logging is off: customer data is redacted");
    }

    /// <summary>Writes everything still queued and closes the file.</summary>
    public static void Stop()
    {
        For("FlowDesk").LogInformation("FlowDesk stopped");
        _factory.Dispose();
        _provider = null;
        _factory = NullLoggerFactory.Instance;
    }

    /// <summary>Opens the log folder in Explorer.</summary>
    public static void OpenFolder()
    {
        System.IO.Directory.CreateDirectory(Directory);
        Process.Start(new ProcessStartInfo(Directory) { UseShellExecute = true });
    }
}
