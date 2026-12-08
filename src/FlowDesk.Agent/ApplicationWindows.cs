using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowDesk.Agent;

/// <summary>A top-level window a person could see and use.</summary>
public sealed record AppWindow(long Handle, int ProcessId, string? ExecutablePath);

/// <summary>Lists the desktop's windows and brings one to the front.</summary>
public interface IApplicationWindows
{
    /// <summary>Visible top-level windows (minimised ones included, tool palettes not), front to back.</summary>
    IReadOnlyList<AppWindow> List();

    /// <summary>Restores the window if minimised, brings it to the front and gives it the keyboard focus. True when it is in front.</summary>
    bool BringToFront(AppWindow window);
}

/// <summary>
/// The applications opened for one task, and the programs and processes that belong to them. FlowDesk's window
/// limit follows it: once a task has opened an application, FlowDesk acts only inside it (and what is listed in
/// its settings). An application that starts through a launcher shows its window from another program; that
/// program joins the application when it is the launcher's child process or shows the new window.
/// </summary>
public sealed class TaskApplications
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, (HashSet<string> Programs, HashSet<int> Processes)> _apps = new(StringComparer.OrdinalIgnoreCase);

    public bool IsEmpty { get { lock (_gate) return _apps.Count == 0; } }

    public IReadOnlyList<string> Names { get { lock (_gate) return _apps.Keys.ToList(); } }

    public void Add(string application, string? executablePath, int? processId)
    {
        lock (_gate)
        {
            if (!_apps.TryGetValue(application, out var app)) _apps[application] = app = (new(StringComparer.OrdinalIgnoreCase), []);
            if (!string.IsNullOrWhiteSpace(executablePath)) app.Programs.Add(executablePath);
            if (processId is > 0) app.Processes.Add(processId.Value);
        }
    }

    public IReadOnlyCollection<string> ProgramsOf(string application)
    {
        lock (_gate) return _apps.TryGetValue(application, out var app) ? app.Programs.ToList() : [];
    }

    /// <summary>The application this program or process belongs to, if any.</summary>
    public string? Owner(string? executablePath, int processId)
    {
        lock (_gate)
        {
            foreach (var (name, app) in _apps)
            {
                if (app.Processes.Contains(processId) || (executablePath is not null && app.Programs.Any(p => SameProgram(p, executablePath))))
                    return name;
            }
            return null;
        }
    }

    /// <summary>Same program: same full path, or same file name (the path may be written differently).</summary>
    public static bool SameProgram(string a, string b) =>
        string.Equals(a, b, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(ApplicationCatalog.ProgramName(a), ApplicationCatalog.ProgramName(b), StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Opens applications so that they end up in front, where the model can see and use them, and switches
/// between the ones a task uses.
/// </summary>
/// <remarks>
/// Windows does not let a newly started program take the front from the window the person is using (here
/// usually the browser with the chat), so it opens behind it. FlowDesk brings the window forward itself. It knows
/// the window by the program the application runs, when known, or else as the window that appeared after it
/// started the application, which also covers applications that start through a launcher.
/// </remarks>
internal sealed class ApplicationSwitcher(
    ApplicationCatalog catalog,
    IApplicationLauncher launcher,
    IApplicationWindows? windows,
    ComputerUseOptions options,
    TaskApplications? opened = null,
    ILogger? logger = null)
{
    private readonly ILogger _log = logger ?? NullLogger.Instance;
    private readonly TaskApplications _opened = opened ?? new TaskApplications();
    private readonly HashSet<string> _alreadyOpen = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _startedByTask = new(StringComparer.OrdinalIgnoreCase);
    private readonly int _ownProcess = Environment.ProcessId;

    public ApplicationCatalog Catalog => catalog;

    private string SystemName => options.Platform switch { DesktopPlatform.MacOS => "macOS", DesktopPlatform.Linux => "the desktop", _ => "Windows" };

    public bool CanSwitch => windows is not null;

    public const string StatusHeading = "Applications right now:";

    /// <summary>
    /// Whether the listed applications and the ones this task opened have a window open, for the model and
    /// the completion check: once a task has closed an application, the screen alone cannot show that it is gone.
    /// </summary>
    public string? Status()
    {
        if (windows is null) return null;
        try
        {
            var names = catalog.Listed.Select(a => a.Name).Concat(_opened.Names).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (names.Count == 0) return null;
            var open = windows.List();
            var states = names.Select(n => FindWindow(open, n) is null
                ? $"{n} closed (no window)"
                : $"{n} open" + (_alreadyOpen.Contains(n) ? $" ({WasAlreadyOpen})" : ""));
            return $"{StatusHeading} {string.Join(", ", states)}.";
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "Could not list the applications' windows");
            return null;
        }
    }

    /// <summary>
    /// Brings the application to the front, starting it first when it has no window open. Returns false when
    /// no application fits the name or it could not be started.
    /// </summary>
    public async Task<(bool Ok, string Message)> OpenAsync(string name, CancellationToken cancellationToken)
    {
        var (ok, message, _) = await OpenWithStateAsync(name, cancellationToken);
        return (ok, message);
    }

    /// <summary>The applications that were already open when this task first asked for them.</summary>
    public IReadOnlyCollection<string> AlreadyOpen => _alreadyOpen;

    /// <summary>As <see cref="OpenAsync"/>, also saying whether the application was already open.</summary>
    public async Task<(bool Ok, string Message, bool WasOpen)> OpenWithStateAsync(string name, CancellationToken cancellationToken)
    {
        var lookup = catalog.Find(name);
        if (lookup.Match is not { } app)
        {
            var message = NotFound(name, lookup);
            _log.LogWarning("open_application: {Message}", message);
            return (false, message, false);
        }
        if (!string.Equals(app.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase))
            _log.LogInformation("'{Name}' is {Application} ({Source})", name, app.Name, app.Source);
        if (app.ExecutablePath is not null) _opened.Add(app.Name, app.ExecutablePath, null);

        HashSet<long>? before = null;
        if (windows is not null)
        {
            // An application that is already open is brought forward rather than started a second time.
            var all = windows.List();
            if (FindWindow(all, app.Name) is { } existing)
            {
                Remember(app, existing);
                // Open before this task touched it, so what it shows is someone's work. (Not when the task opened it itself.)
                var wasOpen = !_startedByTask.Contains(app.Name);
                if (wasOpen) _alreadyOpen.Add(app.Name);
                if (windows.BringToFront(existing))
                {
                    _log.LogInformation("{Name} was already open; brought its window to the front", app.Name);
                    return (true, $"{app.Name} was already open; its window is now in front.{(wasOpen ? " " + PlatformText.For(options.Platform, AlreadyOpenAdvice) : "")}", wasOpen);
                }
                _log.LogWarning("{Name} is already open, but {System} did not let FlowDesk bring its window to the front", app.Name, SystemName);
                return (true, NotInFront(app.Name, alreadyOpen: true) + (wasOpen ? " " + PlatformText.For(options.Platform, AlreadyOpenAdvice) : ""), wasOpen);
            }
            before = all.Select(w => w.Handle).ToHashSet();
        }

        _startedByTask.Add(app.Name);
        if (!launcher.TryLaunch(app, out var started, out var processId))
            return (false, started, false);
        if (processId is not null) _opened.Add(app.Name, null, processId);

        if (windows is null)
        {
            await Task.Delay(options.ApplicationStartWait, cancellationToken);
            return (true, started, false);
        }

        // Wait for its first window (often a splash or sign-in window) and bring it forward.
        AppWindow? seen = null;
        var deadline = DateTime.UtcNow + options.ApplicationStartTimeout;
        while (true)
        {
            await Task.Delay(options.ApplicationPollInterval, cancellationToken);
            var all = windows.List();
            var window = FindWindow(all, app.Name) ?? all.FirstOrDefault(w => !before!.Contains(w.Handle) && w.ProcessId != _ownProcess);
            if (window is not null)
            {
                Remember(app, window);
                seen = window;
                if (windows.BringToFront(window))
                {
                    _log.LogInformation("{Name}'s window appeared ({Program}) and is in front", app.Name, Program(window));
                    await Task.Delay(options.ApplicationPollInterval, cancellationToken); // let it paint
                    return (true, $"{started} Its window is in front. {ReopenedAdvice}", false);
                }
            }
            if (DateTime.UtcNow >= deadline) break;
        }

        if (seen is not null)
        {
            _log.LogWarning("{Name} started, but {System} did not let FlowDesk bring its window to the front", app.Name, SystemName);
            return (true, NotInFront(app.Name, alreadyOpen: false), false);
        }

        _log.LogWarning("{Name} started, but no new window appeared within {Seconds:0}s. Programs with windows now: {Programs}",
            app.Name, options.ApplicationStartTimeout.TotalSeconds,
            string.Join(", ", windows.List().Select(Program).Distinct(StringComparer.OrdinalIgnoreCase)));
        return (true, $"{started} No window of it has appeared yet: it may still be loading. Use wait, then " +
                      $"switch_to_application with \"{app.Name}\" to bring it to the front once it is open.", false);
    }

    /// <summary>Brings an open application's window to the front.</summary>
    public (bool Ok, string Message) SwitchTo(string name)
    {
        var lookup = catalog.Find(name);
        if (lookup.Match is not { } app) return (false, NotFound(name, lookup));
        if (app.ExecutablePath is not null) _opened.Add(app.Name, app.ExecutablePath, null);

        var window = windows is null ? null : FindWindow(windows.List(), app.Name);
        if (window is null)
        {
            _log.LogInformation("switch_to_application: no window of {Name} is known to be open", app.Name);
            return (false, $"No open window of {app.Name} was found. Open it with open_application.");
        }
        if (!windows!.BringToFront(window))
        {
            _log.LogWarning("{System} did not let FlowDesk bring {Name} to the front", SystemName, app.Name);
            return (false, NotInFront(app.Name, alreadyOpen: true));
        }
        _log.LogInformation("Switched to {Name}", app.Name);
        return (true, $"Switched to {app.Name}; its window is in front.");
    }

    /// <summary>The front-most window of the application's programs or processes.</summary>
    private AppWindow? FindWindow(IReadOnlyList<AppWindow> all, string application)
    {
        var listed = catalog.Listed.FirstOrDefault(a => string.Equals(a.Name, application, StringComparison.OrdinalIgnoreCase));
        if (listed is not null) _opened.Add(listed.Name, ApplicationEntry.FromListed(listed).ExecutablePath, null);
        return all.FirstOrDefault(w => w.ProcessId != _ownProcess &&
                                       string.Equals(_opened.Owner(w.ExecutablePath, w.ProcessId), application, StringComparison.OrdinalIgnoreCase));
    }

    private void Remember(ApplicationEntry app, AppWindow window) => _opened.Add(app.Name, window.ExecutablePath, window.ProcessId);

    private static string Program(AppWindow window) =>
        window.ExecutablePath is null ? "an unidentified program" : ApplicationCatalog.ProgramName(window.ExecutablePath);

    private string NotFound(string? name, ApplicationLookup lookup) => PlatformText.For(options.Platform, NotFoundText(name, lookup));

    private string NotFoundText(string? name, ApplicationLookup lookup)
    {
        if (lookup.Problem is { } problem) return problem + " If the task needs it, call task_failed and say why.";
        var candidates = lookup.Candidates;
        if (candidates.Count > 0)
            return $"Several applications could be '{name}': {string.Join(", ", candidates.Select(c => $"\"{c}\""))}. " +
                   "Call open_application again with the exact name of the right one.";
        return catalog.OnlyListed
            ? $"'{name}' is not one of the applications FlowDesk may open on this computer: {string.Join(", ", catalog.Listed.Select(a => a.Name))}."
            : $"No application called '{name}' is installed on this computer (or FlowDesk may not open it). " +
              "Try the name shown in its Start menu entry, or ask the user what the application is called.";
    }

    /// <summary>What an open application shows may be someone's work: the task gets a new document instead.</summary>
    internal const string WasAlreadyOpen =
        "it was already open when the task began: do the task in a new document, tab or record you start, not in one that was already there";

    /// <summary>Some applications reopen their last documents when they start.</summary>
    internal const string ReopenedAdvice =
        "If it shows a document or record the task does not mention (some applications reopen their last files), " +
        "start a new one for this task instead of typing into it.";

    internal const string AlreadyOpenAdvice =
        "What it shows is someone else's work. Next, start a new document, tab or record for this task (for example " +
        "File > New or Ctrl+N), and check on the screenshot that the new one is in front before you type. Never type " +
        "into, close or save a document that was already open, unless the task explicitly names that document.";

    private string NotInFront(string name, bool alreadyOpen) => PlatformText.For(options.Platform, NotInFrontText(name, alreadyOpen));

    private static string NotInFrontText(string name, bool alreadyOpen) =>
        $"{name} {(alreadyOpen ? "is open" : "started")}, but Windows did not let FlowDesk bring its window to the front. " +
        "Look at the screenshot: if it is still behind another window, try switch_to_application again, or ask the user to click it.";
}
