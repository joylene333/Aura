using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowDesk.Agent.Linux;

/// <summary>
/// Lists the application windows of an X11 desktop from the window manager's client list (EWMH), and brings a window
/// to the front the way a panel or dock does: by asking the window manager to activate it, which also restores a
/// minimised window.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class LinuxApplicationWindows(ILogger<LinuxApplicationWindows>? logger = null) : IApplicationWindows
{
    private static readonly string[] SkippedTypes =
    [
        "_NET_WM_WINDOW_TYPE_DESKTOP", "_NET_WM_WINDOW_TYPE_DOCK", "_NET_WM_WINDOW_TYPE_TOOLBAR", "_NET_WM_WINDOW_TYPE_MENU",
        "_NET_WM_WINDOW_TYPE_UTILITY", "_NET_WM_WINDOW_TYPE_SPLASH", "_NET_WM_WINDOW_TYPE_NOTIFICATION",
    ];

    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    /// <summary>Ordinary windows of other applications, front to back (minimised ones included).</summary>
    public IReadOnlyList<AppWindow> List() => X11.Shared.Run(x =>
    {
        var own = Environment.ProcessId;
        var skipped = SkippedTypes.Select(x.Atom).ToHashSet();
        var skipTaskbar = x.Atom("_NET_WM_STATE_SKIP_TASKBAR");
        var paths = new Dictionary<int, string?>();
        var windows = new List<AppWindow>();

        var stacking = x.LongProperty(x.Root, "_NET_CLIENT_LIST_STACKING");
        if (stacking.Length == 0) stacking = x.LongProperty(x.Root, "_NET_CLIENT_LIST");
        foreach (var window in stacking.Reverse())
        {
            if (x.LongProperty(window, "_NET_WM_WINDOW_TYPE", 16).Any(skipped.Contains)) continue;
            if (x.LongProperty(window, "_NET_WM_STATE", 32).Contains(skipTaskbar)) continue;
            var pid = x.ProcessOf(window);
            if (pid <= 0 || pid == own) continue;
            if (!paths.TryGetValue(pid, out var path)) paths[pid] = path = LinuxProcesses.ExecutablePath(pid);
            windows.Add(new AppWindow((long)window, pid, path));
        }
        return (IReadOnlyList<AppWindow>)windows;
    });

    public bool BringToFront(AppWindow window)
    {
        var target = (nuint)window.Handle;
        var x = X11.Shared;
        if (x.Run(d => IsActive(d, target, window.ProcessId))) return true;

        x.Run(d => d.Activate(target));
        if (WaitForActive(x, target, window.ProcessId)) return true;

        // Some window managers ignore activation requests; give the window the focus directly.
        x.Run(d =>
        {
            d.Succeeded(() =>
            {
                X11.XRaiseWindow(d.Display, target);
                X11.XSetInputFocus(d.Display, target, RevertToParent, 0);
            });
        });
        if (WaitForActive(x, target, window.ProcessId)) return true;

        _logger.LogWarning("The desktop did not let FlowDesk bring the window to the front");
        return false;
    }

    private const int RevertToParent = 2;

    /// <summary>The window, or another window of the same process (a dialog it opened), has the focus.</summary>
    private static bool IsActive(X11 x, nuint window, int processId)
    {
        var active = x.ActiveWindow();
        return active != 0 && (active == window || (processId > 0 && x.ProcessOf(active) == processId));
    }

    private static bool WaitForActive(X11 x, nuint window, int processId)
    {
        for (var i = 0; i < 10; i++)
        {
            if (x.Run(d => IsActive(d, window, processId))) return true;
            Thread.Sleep(100);
        }
        return false;
    }
}
