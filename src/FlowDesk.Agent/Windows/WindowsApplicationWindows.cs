using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowDesk.Agent.Windows;

/// <summary>
/// Lists the desktop's top-level windows and brings one to the front.
/// </summary>
/// <remarks>
/// Windows only lets a program move a window in front of the one the person is using when that
/// program received the last input. FlowDesk therefore attaches to the input of the window in front,
/// sends an empty mouse input of its own (the pointer does not move) and, as a last resort,
/// minimises and restores the window, which Windows always lets come forward.
/// </remarks>
[SupportedOSPlatform("windows")]
public sealed class WindowsApplicationWindows(ILogger<WindowsApplicationWindows>? logger = null) : IApplicationWindows
{
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    public IReadOnlyList<AppWindow> List()
    {
        var windows = new List<AppWindow>();
        var paths = new Dictionary<uint, string?>();
        EnumWindows((window, _) =>
        {
            if (!IsCandidate(window)) return true;
            GetWindowThreadProcessId(window, out var pid);
            if (!paths.TryGetValue(pid, out var path)) paths[pid] = path = WindowsWindowGuard.ExecutablePath((int)pid);
            windows.Add(new AppWindow(window.ToInt64(), (int)pid, path));
            return true; // listed front to back
        }, IntPtr.Zero);
        return windows;
    }

    public bool BringToFront(AppWindow window) => BringToFront(new IntPtr(window.Handle));

    /// <summary>A window a person could see and use: visible, not hidden by Windows, not a tool palette, with a size.</summary>
    private static bool IsCandidate(IntPtr window)
    {
        if (!IsWindowVisible(window)) return false;
        if ((GetWindowLong(window, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0) return false;
        if (DwmGetWindowAttribute(window, DWMWA_CLOAKED, out var cloaked, sizeof(int)) == 0 && cloaked != 0) return false;
        if (IsIconic(window)) return true; // minimised windows have no useful size but can be restored
        return GetWindowRect(window, out var r) && r.Right - r.Left > 1 && r.Bottom - r.Top > 1;
    }

    private bool BringToFront(IntPtr window)
    {
        if (IsIconic(window)) ShowWindow(window, SW_RESTORE);
        if (GetForegroundWindow() == window) return true;

        TrySetForeground(window, sendInput: false);
        if (IsInFront(window)) return true;

        // Windows gives the front to the program with the last input: make that FlowDesk, without moving the pointer.
        TrySetForeground(window, sendInput: true);
        if (IsInFront(window)) return true;

        // A window that is restored from the taskbar always comes forward. Not for owned dialogs,
        // which minimise with their owner.
        if (GetWindow(window, GW_OWNER) == IntPtr.Zero)
        {
            _logger.LogDebug("Bringing the window forward by minimising and restoring it");
            ShowWindow(window, SW_MINIMIZE);
            ShowWindow(window, SW_RESTORE);
            SetForegroundWindow(window);
            if (IsInFront(window)) return true;
        }

        _logger.LogWarning("Windows did not let FlowDesk bring the window to the front");
        return false;
    }

    private static void TrySetForeground(IntPtr window, bool sendInput)
    {
        var foreground = GetForegroundWindow();
        var own = GetCurrentThreadId();
        var other = foreground == IntPtr.Zero ? 0 : GetWindowThreadProcessId(foreground, out _);
        var attached = other != 0 && other != own && AttachThreadInput(own, other, true);
        try
        {
            if (sendInput)
            {
                var input = new INPUT { type = INPUT_MOUSE }; // dx = dy = 0, no buttons
                SendInput(1, [input], Marshal.SizeOf<INPUT>());
            }
            BringWindowToTop(window);
            SetForegroundWindow(window);
        }
        finally
        {
            if (attached) AttachThreadInput(own, other, false);
        }
    }

    private static bool IsInFront(IntPtr window)
    {
        // The switch can take a moment to show.
        for (var i = 0; i < 5; i++)
        {
            var foreground = GetForegroundWindow();
            if (foreground == window || (foreground != IntPtr.Zero && GetAncestor(foreground, GA_ROOTOWNER) == GetAncestor(window, GA_ROOTOWNER)))
                return true;
            Thread.Sleep(40);
        }
        return false;
    }

    private const int GWL_EXSTYLE = -20, SW_MINIMIZE = 6, SW_RESTORE = 9, DWMWA_CLOAKED = 14;
    private const int WS_EX_TOOLWINDOW = 0x80;
    private const uint GW_OWNER = 4, GA_ROOTOWNER = 3, INPUT_MOUSE = 0;

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT { public int dx; public int dy; public uint mouseData; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT { public ushort wVk; public ushort wScan; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }

    [StructLayout(LayoutKind.Sequential)] private struct INPUT { public uint type; public InputUnion u; }

    private delegate bool EnumWindowsProc(IntPtr window, IntPtr parameter);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out RECT rect);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(IntPtr window, int index);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr window);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint attach, uint attachTo, bool doAttach);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, INPUT[] inputs, int size);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);
}
