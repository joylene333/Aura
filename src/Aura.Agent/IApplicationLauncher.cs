using System.Diagnostics;

namespace Aura.Agent;

/// <summary>An application the agent may start, configured on the machine (never by the web app).</summary>
public sealed record AllowedApplication(string Name, string Path, string? Arguments = null);

public interface IApplicationLauncher
{
    IReadOnlyList<AllowedApplication> Applications { get; }

    /// <summary>Starts an allow-listed application by name. Returns false if the name is not allowed.</summary>
    bool TryLaunch(string name, out string message);
}

/// <summary>Starts allow-listed applications with the shell, the way a double-click would.</summary>
public sealed class AllowListApplicationLauncher(IReadOnlyList<AllowedApplication> applications) : IApplicationLauncher
{
    public IReadOnlyList<AllowedApplication> Applications { get; } = applications;

    public bool TryLaunch(string name, out string message)
    {
        var app = Applications.FirstOrDefault(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase));
        if (app is null)
        {
            message = Applications.Count == 0
                ? $"'{name}' is not allowed: no applications are configured on this machine."
                : $"'{name}' is not allowed. Allowed: {string.Join(", ", Applications.Select(a => a.Name))}.";
            return false;
        }

        try
        {
            Process.Start(new ProcessStartInfo(app.Path, app.Arguments ?? "") { UseShellExecute = true });
            message = $"Started {app.Name}.";
            return true;
        }
        catch (Exception ex)
        {
            message = $"Could not start {app.Name}: {ex.Message}";
            return false;
        }
    }
}
