using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aura.Agent.Windows;

/// <summary>
/// Finds the process behind a window (the one under a point, or the one with the focus) and checks
/// its executable against the PC's application allow-list. Dialogs an application opens belong to
/// its process, so they are allowed with it; Windows prompts, the taskbar and other programs are not.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsWindowGuard(IReadOnlyList<AllowedApplication> applications, ILogger<WindowsWindowGuard>? logger = null) : IWindowGuard
{
    private readonly AllowedExecutables _allowed = new(applications);
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    public IReadOnlyList<string> AllowedNames => _allowed.Names;

    public string? CheckPoint(ScreenPoint point)
    {
        var window = TopLevelWindowAt(point);
        return window == IntPtr.Zero
            ? $"There is no window at that point. Aura may only use {AllowedList()}."
            : Check(window, $"The window at that point");
    }

    public string? CheckForeground()
    {
        var window = GetForegroundWindow();
        return window == IntPtr.Zero
            ? $"No window has the focus. Click into {AllowedList()} first."
            : Check(window, "The window that has the focus");
    }

    public string? CheckProcess(int processId)
    {
        var path = ExecutablePath(processId);
        return _allowed.IsAllowed(path) ? null : Refusal("That control", path);
    }

    private string? Check(IntPtr window, string what)
    {
        GetWindowThreadProcessId(window, out var processId);
        var path = ExecutablePath((int)processId);
        return _allowed.IsAllowed(path) ? null : Refusal(what, path);
    }

    private string Refusal(string what, string? path)
    {
        var program = path is null ? "a program Aura cannot identify" : Path.GetFileName(path);
        _logger.LogWarning("Refused an action on {Program}: it is not on this PC's application allow-list", program);
        return $"{what} belongs to {program}, which is not one of the applications Aura may use ({AllowedList()}). No action was taken.";
    }

    private string AllowedList() => string.Join(", ", _allowed.Names);

    /// <summary>
    /// The top-level window under a point, skipping Aura's own click-through screen frame (and any
    /// other window of this process), the way a real click would pass through it.
    /// </summary>
    private static IntPtr TopLevelWindowAt(ScreenPoint point)
    {
        var native = new POINT { X = point.X, Y = point.Y };
        var window = WindowFromPoint(native);
        if (window == IntPtr.Zero) return IntPtr.Zero;
        window = GetAncestor(window, GA_ROOT);
        var own = (uint)Environment.ProcessId;

        while (window != IntPtr.Zero)
        {
            GetWindowThreadProcessId(window, out var processId);
            if (processId != own && IsWindowVisible(window) && GetWindowRect(window, out var r) &&
                point.X >= r.Left && point.X < r.Right && point.Y >= r.Top && point.Y < r.Bottom)
                return window;
            window = GetWindow(window, GW_HWNDNEXT);
        }
        return IntPtr.Zero;
    }

    private static string? ExecutablePath(int processId)
    {
        if (processId <= 0) return null;
        var process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)processId);
        if (process == IntPtr.Zero) return null; // e.g. a higher-integrity process: not ours to drive
        try
        {
            var buffer = new StringBuilder(1024);
            var size = (uint)buffer.Capacity;
            return QueryFullProcessImageName(process, 0, buffer, ref size) ? buffer.ToString(0, (int)size) : null;
        }
        finally
        {
            CloseHandle(process);
        }
    }

    private const uint GA_ROOT = 2, GW_HWNDNEXT = 2, PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X; public int Y; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out RECT rect);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW", SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder name, ref uint size);
}
