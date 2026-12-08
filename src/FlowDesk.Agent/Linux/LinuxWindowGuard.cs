using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowDesk.Agent.Linux;

/// <summary>
/// The window limit on an X11 desktop, as <c>WindowsWindowGuard</c> does it on Windows: finds the process behind a
/// window (the one under a point, or the one with the focus) and checks it against the applications FlowDesk may
/// use. Dialogs and menus an application opens belong to its process, so they are allowed with it; so is a program
/// it started itself (a launcher script's real program, or the app inside a Flatpak sandbox). Panels, docks, the
/// desktop and other programs are refused. With nothing listed and nothing opened yet, nothing is limited.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class LinuxWindowGuard(IReadOnlyList<AllowedApplication> applications, ILogger<LinuxWindowGuard>? logger = null) : IWindowGuard
{
    /// <summary>A Flatpak app runs under flatpak, then bwrap twice; a launcher script adds one or two more.</summary>
    private const int ParentDepth = 5;

    private readonly AllowedExecutables _listed = new(applications);
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;
    private TaskApplications _task = new();

    public IReadOnlyList<string> AllowedNames => _listed.Names;

    public bool Active => !_listed.IsEmpty || !_task.IsEmpty;

    public void BeginTask(TaskApplications applications) => _task = applications;

    public string? CheckPoint(ScreenPoint point)
    {
        if (!Active) return null;
        var pid = X11.Shared.Run(x => ProcessAt(x, point));
        return pid <= 0
            ? $"There is no window at that point. FlowDesk may only use {AllowedList()}."
            : Check(pid, "The window at that point");
    }

    public string? CheckForeground()
    {
        if (!Active) return null;
        var pid = X11.Shared.Run(x =>
        {
            var active = x.ActiveWindow();
            return active == 0 ? 0 : x.ProcessOf(active);
        });
        return pid <= 0
            ? $"No window has the focus. Click into {AllowedList()} first."
            : Check(pid, "The window that has the focus");
    }

    public string? CheckProcess(int processId) => !Active ? null : Check(processId, "That control");

    /// <summary>
    /// The process of the topmost window under a point (relative to the primary monitor, like screenshots), skipping
    /// FlowDesk's own windows the way a click passes through them. The window manager wraps each application window
    /// in a frame of its own, so the frame's application window decides; a menu or popup is its own window.
    /// </summary>
    private static int ProcessAt(X11 x, ScreenPoint point)
    {
        var monitor = x.PrimaryMonitor();
        var (px, py) = (point.X + monitor.X, point.Y + monitor.Y);
        var own = Environment.ProcessId;
        foreach (var top in x.Children(x.Root).Reverse())
        {
            if (!x.TryGetBounds(top, out var bounds, out var viewable, out var inputOnly)) continue;
            if (!viewable || inputOnly || !bounds.Contains(px, py)) continue;
            var client = x.ClientWindow(top);
            var pid = x.ProcessOf(client != 0 ? client : top);
            if (pid == own) continue;
            return pid > 0 ? pid : -1; // a window nobody can be identified behind is refused, not skipped
        }
        return 0;
    }

    private string? Check(int processId, string what)
    {
        var path = LinuxProcesses.ExecutablePath(processId);
        return IsAllowed(processId, path) ? null : Refusal(what, path);
    }

    private bool IsAllowed(int processId, string? path)
    {
        if (_listed.IsAllowed(path) || _task.Owner(path, processId) is not null) return true;

        var parent = LinuxProcesses.ParentProcessId(processId);
        for (var depth = 0; parent > 1 && depth < ParentDepth; depth++)
        {
            var parentPath = LinuxProcesses.ExecutablePath(parent);
            var owner = _task.Owner(parentPath, parent) ?? (_listed.IsAllowed(parentPath) ? "listed" : null);
            if (owner is not null)
            {
                if (owner != "listed") _task.Add(owner, path, processId);
                _logger.LogInformation("{Program} was started by {Parent}, so it is allowed with it",
                    path is null ? "a program" : Path.GetFileName(path), parentPath is null ? "an allowed program" : Path.GetFileName(parentPath));
                return true;
            }
            parent = LinuxProcesses.ParentProcessId(parent);
        }
        return false;
    }

    private string Refusal(string what, string? path)
    {
        var program = path is null ? "a program FlowDesk cannot identify" : Path.GetFileName(path);
        _logger.LogWarning("Refused an action on {Program}: it is not an application FlowDesk may use in this task", program);
        return $"{what} belongs to {program}, which is not one of the applications FlowDesk may use ({AllowedList()}). No action was taken.";
    }

    private string AllowedList()
    {
        var names = _listed.Names.Concat(_task.Names).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return names.Count == 0 ? "the applications opened for this task" : string.Join(", ", names);
    }
}
