using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowDesk.Agent;

/// <summary>An application listed in FlowDesk's settings on this computer (never set by the server).</summary>
public sealed record AllowedApplication(string Name, string Path, string? Arguments = null);

public enum ApplicationSource
{
    /// <summary>Listed in FlowDesk's settings on this computer.</summary>
    Listed,

    /// <summary>Found installed, in the Start menu.</summary>
    Installed,

    /// <summary>A program path given for a name on the server's admin page.</summary>
    AdminPage,
}

/// <summary>An application FlowDesk can open.</summary>
/// <param name="Name">Its name, as listed or as the Start menu shows it.</param>
/// <param name="Target">What to start: a program path, a shortcut, or a shell:AppsFolder entry.</param>
/// <param name="Arguments">Command-line arguments, for listed applications only.</param>
/// <param name="ExecutablePath">The program that shows its windows, when known.</param>
public sealed record ApplicationEntry(string Name, string Target, string? Arguments, string? ExecutablePath, ApplicationSource Source)
{
    public static ApplicationEntry FromListed(AllowedApplication app)
    {
        var path = Environment.ExpandEnvironmentVariables(app.Path.Trim().Trim('"'));
        return new ApplicationEntry(app.Name, path, app.Arguments, path, ApplicationSource.Listed);
    }
}

/// <summary>Finds the applications installed on this computer.</summary>
public interface IInstalledApplications
{
    /// <summary>The installed applications, without command shells and system tools. May be cached.</summary>
    IReadOnlyList<ApplicationEntry> List(bool refresh = false);
}

public interface IApplicationLauncher
{
    /// <summary>Applications listed in FlowDesk's settings.</summary>
    IReadOnlyList<AllowedApplication> Applications { get; }

    /// <summary>FlowDesk may open only the listed applications, not everything installed.</summary>
    bool OnlyListed => false;

    /// <summary>Applications found installed; empty when <see cref="OnlyListed"/> is set.</summary>
    IReadOnlyList<ApplicationEntry> Installed(bool refresh = false) => [];

    /// <summary>
    /// Starts an application. <paramref name="processId"/> is the started process when Windows says
    /// (it does not for Store apps, or when an already running program takes the request over).
    /// </summary>
    bool TryLaunch(ApplicationEntry application, out string message, out int? processId);
}

/// <summary>Starts applications with the shell, the way a double-click would.</summary>
public sealed class ApplicationLauncher(
    IReadOnlyList<AllowedApplication> applications,
    IInstalledApplications? installed = null,
    bool onlyListed = false,
    ILogger<ApplicationLauncher>? logger = null) : IApplicationLauncher
{
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    public IReadOnlyList<AllowedApplication> Applications { get; } = applications;

    public bool OnlyListed { get; } = onlyListed;

    public IReadOnlyList<ApplicationEntry> Installed(bool refresh = false)
    {
        if (OnlyListed || installed is null) return [];
        try
        {
            return installed.List(refresh);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not list the installed applications");
            return [];
        }
    }

    public bool TryLaunch(ApplicationEntry application, out string message, out int? processId)
    {
        processId = null;
        try
        {
            var start = application.Target.StartsWith("shell:", StringComparison.OrdinalIgnoreCase)
                ? new ProcessStartInfo("explorer.exe", application.Target) { UseShellExecute = true }
                : new ProcessStartInfo(application.Target, application.Arguments ?? "") { UseShellExecute = true };
            using var process = Process.Start(start);
            // explorer.exe only hands the request over, so its process says nothing about the application.
            if (!application.Target.StartsWith("shell:", StringComparison.OrdinalIgnoreCase)) processId = process?.Id;
            _logger.LogInformation("Started {Name} ({Source}: {Target}), process {ProcessId}", application.Name, application.Source,
                application.Target, processId?.ToString() ?? "not reported");
            message = $"Started {application.Name}.";
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not start {Name} ({Target})", application.Name, application.Target);
            message = $"Could not start {application.Name}: {ex.Message}";
            return false;
        }
    }
}
