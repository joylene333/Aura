using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aura.Agent;

/// <summary>An application the agent may start, configured on the machine (never by the web app).</summary>
public sealed record AllowedApplication(string Name, string Path, string? Arguments = null);

public interface IApplicationLauncher
{
    IReadOnlyList<AllowedApplication> Applications { get; }

    /// <summary>
    /// Starts an allow-listed application by name. Returns false if the name is not allowed or it
    /// could not be started. <paramref name="processId"/> is the started process, when Windows says
    /// (it does not when an already running program takes the request over).
    /// </summary>
    bool TryLaunch(string name, out string message, out int? processId);
}

public static class ApplicationLauncherExtensions
{
    /// <summary>The allow-listed application with this name, or null.</summary>
    public static AllowedApplication? Find(this IApplicationLauncher launcher, string? name) =>
        string.IsNullOrWhiteSpace(name)
            ? null
            : launcher.Applications.FirstOrDefault(a => string.Equals(a.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));
}

/// <summary>Starts allow-listed applications with the shell, the way a double-click would.</summary>
public sealed class AllowListApplicationLauncher(IReadOnlyList<AllowedApplication> applications, ILogger<AllowListApplicationLauncher>? logger = null)
    : IApplicationLauncher
{
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    public IReadOnlyList<AllowedApplication> Applications { get; } = applications;

    public bool TryLaunch(string name, out string message, out int? processId)
    {
        processId = null;
        var app = this.Find(name);
        if (app is null)
        {
            message = Applications.Count == 0
                ? $"'{name}' is not allowed: no applications are configured on this machine."
                : $"'{name}' is not allowed. Allowed: {string.Join(", ", Applications.Select(a => a.Name))}.";
            _logger.LogWarning("Refused to start {Name}: it is not on this computer's allow-list", name);
            return false;
        }

        try
        {
            using var process = Process.Start(new ProcessStartInfo(app.Path, app.Arguments ?? "") { UseShellExecute = true });
            processId = process?.Id;
            _logger.LogInformation("Started {Name} ({Path}), process {ProcessId}", app.Name, app.Path, processId?.ToString() ?? "reused");
            message = $"Started {app.Name}.";
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not start {Name} ({Path})", app.Name, app.Path);
            message = $"Could not start {app.Name}: {ex.Message}";
            return false;
        }
    }
}
