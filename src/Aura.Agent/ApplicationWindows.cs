using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aura.Agent;

public enum WindowActivation
{
    /// <summary>The application has no visible window.</summary>
    NotFound,

    /// <summary>Its window is now the one in front, with the keyboard focus.</summary>
    Activated,

    /// <summary>It has a window, but Windows did not let Aura bring it to the front.</summary>
    NotInFront,
}

/// <summary>Finds an allowed application's windows and brings one to the front.</summary>
public interface IApplicationWindows
{
    /// <summary>
    /// Brings the front-most window of <paramref name="application"/> (its executable, or the process
    /// <paramref name="processId"/> started for it) to the front and gives it the keyboard focus.
    /// </summary>
    WindowActivation Activate(AllowedApplication application, int? processId = null);

    /// <summary>Does the application have a visible window (minimised counts) right now?</summary>
    bool HasWindow(AllowedApplication application);
}

/// <summary>
/// Opens allowed applications so that they end up in front, where the model can see and use them.
/// </summary>
/// <remarks>
/// Windows does not let a newly started program take the front from the window the person is using
/// (here usually the browser with the chat), so the program opens behind it or only flashes on the
/// taskbar. Aura brings the window forward itself once it appears.
/// </remarks>
internal sealed class ApplicationSwitcher(IApplicationLauncher launcher, IApplicationWindows? windows, ComputerUseOptions options, ILogger? logger = null)
{
    private readonly ILogger _log = logger ?? NullLogger.Instance;

    public bool CanSwitch => windows is not null;

    public const string StatusHeading = "Allowed applications right now:";

    /// <summary>
    /// Which allowed applications have a window open, for the model and the completion check: once
    /// the task has closed the application, the screen alone cannot show that it is gone.
    /// </summary>
    public string? Status()
    {
        if (windows is null || launcher.Applications.Count == 0) return null;
        try
        {
            var states = launcher.Applications.Select(a => $"{a.Name} {(windows.HasWindow(a) ? "open" : "closed (no window)")}");
            return $"{StatusHeading} {string.Join(", ", states)}.";
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "Could not list the allowed applications' windows");
            return null;
        }
    }

    /// <summary>
    /// Brings the application to the front, starting it first when it has no window open. Returns
    /// false when the name is not allowed or it could not be started.
    /// </summary>
    public async Task<(bool Ok, string Message)> OpenAsync(string name, CancellationToken cancellationToken)
    {
        var app = launcher.Find(name);
        if (app is not null && windows is not null)
        {
            // An application that is already open is brought forward rather than started a second time.
            switch (windows.Activate(app))
            {
                case WindowActivation.Activated:
                    _log.LogInformation("{Name} was already open; brought its window to the front", app.Name);
                    return (true, $"{app.Name} was already open; its window is now in front.");
                case WindowActivation.NotInFront:
                    _log.LogWarning("{Name} is already open, but Windows did not let Aura bring its window to the front", app.Name);
                    return (true, NotInFrontMessage(app.Name, alreadyOpen: true));
            }
        }

        if (!launcher.TryLaunch(name, out var message, out var processId))
            return (false, message);
        _log.LogInformation("{Message}", message);

        if (windows is null)
        {
            await Task.Delay(options.ApplicationStartWait, cancellationToken);
            return (true, message);
        }

        // Wait for its first window (often a splash or sign-in window) and bring it forward.
        var seen = false;
        var deadline = DateTime.UtcNow + options.ApplicationStartTimeout;
        while (true)
        {
            await Task.Delay(options.ApplicationPollInterval, cancellationToken);
            var result = windows.Activate(app!, processId);
            if (result == WindowActivation.Activated)
            {
                _log.LogInformation("{Name}'s window appeared and is in front", app!.Name);
                await Task.Delay(options.ApplicationPollInterval, cancellationToken); // let it paint
                return (true, $"{message} Its window is in front.");
            }
            seen |= result == WindowActivation.NotInFront;
            if (DateTime.UtcNow >= deadline) break;
        }

        if (seen)
        {
            _log.LogWarning("{Name} started, but Windows did not let Aura bring its window to the front", app!.Name);
            return (true, NotInFrontMessage(app!.Name, alreadyOpen: false));
        }

        _log.LogWarning("{Name} started, but no window of it appeared within {Seconds:0}s. If it starts through a launcher, " +
                        "list the program that shows the window (see Task Manager) on Aura's allow-list", app!.Name,
            options.ApplicationStartTimeout.TotalSeconds);
        return (true, $"{message} No window of it has appeared yet: it may still be loading. Use wait, then " +
                      $"switch_to_application with \"{app!.Name}\" to bring it to the front once it is open.");
    }

    /// <summary>Brings an open application's window to the front.</summary>
    public (bool Ok, string Message) SwitchTo(string name)
    {
        var app = launcher.Find(name);
        if (app is null)
            return (false, $"'{name}' is not one of the allowed applications ({string.Join(", ", launcher.Applications.Select(a => a.Name))}).");

        switch (windows?.Activate(app) ?? WindowActivation.NotFound)
        {
            case WindowActivation.Activated:
                _log.LogInformation("Switched to {Name}", app.Name);
                return (true, $"Switched to {app.Name}; its window is in front.");
            case WindowActivation.NotInFront:
                _log.LogWarning("Windows did not let Aura bring {Name} to the front", app.Name);
                return (false, NotInFrontMessage(app.Name, alreadyOpen: true));
            default:
                _log.LogInformation("switch_to_application: {Name} has no open window", app.Name);
                return (false, $"{app.Name} has no open window. Start it with open_application.");
        }
    }

    private static string NotInFrontMessage(string name, bool alreadyOpen) =>
        $"{name} {(alreadyOpen ? "is open" : "started")}, but Windows did not let Aura bring its window to the front. " +
        "Look at the screenshot: if it is still behind another window, try switch_to_application again, or ask the user to click it.";
}
