using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowDesk.Agent.MacOS;

/// <summary>
/// The window limit on a Mac: finds the application behind a window (the one under a point, or the one with the
/// keyboard focus) and checks it against the applications FlowDesk may use, as <c>WindowsWindowGuard</c> does on
/// Windows. On a Mac an application is its bundle, so its helper programs and dialogs are allowed with it. The
/// menu bar belongs to the frontmost application, so a click there is judged by that application; the Dock,
/// Spotlight and other applications are refused.
/// </summary>
[SupportedOSPlatform("macos")]
public sealed class MacWindowGuard(IReadOnlyList<AllowedApplication> applications, ILogger<MacWindowGuard>? logger = null) : IWindowGuard
{
    private readonly AllowedExecutables _listed = new(applications);
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;
    private readonly IReadOnlyList<string> _listedBundles = applications
        .Select(a => MacPaths.BundleOf(a.Path.Trim().Trim('"')))
        .OfType<string>()
        .ToList();
    private TaskApplications _task = new();

    public IReadOnlyList<string> AllowedNames => _listed.Names;

    public bool Active => !_listed.IsEmpty || !_task.IsEmpty;

    public void BeginTask(TaskApplications applications) => _task = applications;

    public string? CheckPoint(ScreenPoint point)
    {
        if (!Active) return null;
        var scale = MacComputer.DisplayScale();
        var (x, y) = (point.X / scale, point.Y / scale);
        var own = Environment.ProcessId;
        var window = MacWindowList.OnScreen().FirstOrDefault(w => w.ProcessId != own && w.Alpha > 0 && w.Contains(x, y));
        if (window is null) return $"There is no window at that point. FlowDesk may only use {AllowedList()}.";
        // The menu bar is drawn by the window server but shows the frontmost application's menus.
        if (IsMenuBar(window)) return CheckForeground();
        return Check(window.ProcessId, "The window at that point");
    }

    public string? CheckForeground()
    {
        if (!Active) return null;
        var pid = MacWindowList.FrontmostProcessId();
        return pid <= 0
            ? $"No application has the focus. Click into {AllowedList()} first."
            : Check(pid, "The application that has the focus");
    }

    public string? CheckProcess(int processId) => !Active ? null : Check(processId, "That control");

    private static bool IsMenuBar(MacWindowInfo window) =>
        window.Layer > MacWindowList.NormalLayer && string.Equals(window.OwnerName, "Window Server", StringComparison.Ordinal);

    private string? Check(int processId, string what)
    {
        var path = MacNative.ProcessPath(processId);
        return IsAllowed(processId, path) ? null : Refusal(what, path);
    }

    private bool IsAllowed(int processId, string? path)
    {
        if (Allowed(processId, path)) return true;
        // A program started by an allowed one (a helper outside the bundle) belongs to the same application.
        var parent = MacWindowList.ParentProcessId(processId);
        for (var depth = 0; parent > 1 && depth < 3; depth++)
        {
            var parentPath = MacNative.ProcessPath(parent);
            if (Allowed(parent, parentPath))
            {
                if (OwnerOf(parent, parentPath) is { } owner) _task.Add(owner, path, processId);
                _logger.LogInformation("{Program} was started by {Parent}, so it is allowed with it",
                    Name(path) ?? "a program", Name(parentPath) ?? "an allowed program");
                return true;
            }
            parent = MacWindowList.ParentProcessId(parent);
        }
        return false;
    }

    private bool Allowed(int processId, string? path) =>
        _listed.IsAllowed(path) || _listedBundles.Any(b => MacPaths.SameApplication(b, path)) || OwnerOf(processId, path) is not null;

    /// <summary>The task's application this process belongs to: by process, by program, or by bundle.</summary>
    private string? OwnerOf(int processId, string? path) =>
        _task.Owner(path, processId) ??
        _task.Names.FirstOrDefault(name => _task.ProgramsOf(name).Any(p => MacPaths.SameApplication(p, path)));

    private string Refusal(string what, string? path)
    {
        var program = Name(path) ?? "a program FlowDesk cannot identify";
        _logger.LogWarning("Refused an action on {Program}: it is not an application FlowDesk may use in this task", program);
        return $"{what} belongs to {program}, which is not one of the applications FlowDesk may use ({AllowedList()}). No action was taken.";
    }

    /// <summary>The application's name: its bundle's name, else the program's file name.</summary>
    private static string? Name(string? path) =>
        path is null ? null : Path.GetFileNameWithoutExtension(MacPaths.BundleOf(path) ?? path);

    private string AllowedList()
    {
        var names = _listed.Names.Concat(_task.Names).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return names.Count == 0 ? "the applications opened for this task" : string.Join(", ", names);
    }
}
