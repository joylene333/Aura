using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using static FlowDesk.Agent.MacOS.MacNative;

namespace FlowDesk.Agent.MacOS;

/// <summary>A window as macOS's window server describes it. Bounds are in points, origin at the top left of the main display.</summary>
internal sealed record MacWindowInfo(long Id, int ProcessId, int Layer, double X, double Y, double Width, double Height,
    string? OwnerName, bool OnScreen, double Alpha)
{
    public bool Contains(double x, double y) => x >= X && x < X + Width && y >= Y && y < Y + Height;
}

/// <summary>Reads the window list from the window server (Core Graphics).</summary>
[SupportedOSPlatform("macos")]
internal static class MacWindowList
{
    /// <summary>The layer of ordinary application windows; menus, the Dock and the menu bar sit higher.</summary>
    public const int NormalLayer = 0;

    /// <summary>Windows on screen, front to back.</summary>
    public static List<MacWindowInfo> OnScreen() => Read(WindowListOnScreenOnly | WindowListExcludeDesktopElements);

    /// <summary>Every window, including minimised and hidden ones, in no useful order.</summary>
    public static List<MacWindowInfo> All() => Read(WindowListOptionAll | WindowListExcludeDesktopElements);

    private static List<MacWindowInfo> Read(uint options)
    {
        var result = new List<MacWindowInfo>();
        using var list = new CfObject(CGWindowListCopyWindowInfo(options, 0));
        if (list.IsNull) return result;
        var count = CFArrayGetCount(list.Handle);
        for (nint i = 0; i < count; i++)
        {
            var entry = CFArrayGetValueAtIndex(list.Handle, i);
            if (!IsType(entry, CFDictionaryGetTypeID())) continue;
            var bounds = Get(entry, "kCGWindowBounds");
            result.Add(new MacWindowInfo(
                Id: ReadLong(Get(entry, "kCGWindowNumber")) ?? 0,
                ProcessId: (int)(ReadLong(Get(entry, "kCGWindowOwnerPID")) ?? 0),
                Layer: (int)(ReadLong(Get(entry, "kCGWindowLayer")) ?? 0),
                X: ReadDouble(Get(bounds, "X")) ?? 0,
                Y: ReadDouble(Get(bounds, "Y")) ?? 0,
                Width: ReadDouble(Get(bounds, "Width")) ?? 0,
                Height: ReadDouble(Get(bounds, "Height")) ?? 0,
                OwnerName: ReadString(Get(entry, "kCGWindowOwnerName")),
                OnScreen: ReadBool(Get(entry, "kCGWindowIsOnscreen")) ?? false,
                Alpha: ReadDouble(Get(entry, "kCGWindowAlpha")) ?? 1));
        }
        return result;
    }

    /// <summary>The application that has the keyboard focus, from the Accessibility API; else the owner of the front window.</summary>
    public static int FrontmostProcessId()
    {
        try
        {
            using var system = new CfObject(AXUIElementCreateSystemWide());
            using var attribute = new CfString("AXFocusedApplication");
            if (!system.IsNull && AXUIElementCopyAttributeValue(system.Handle, attribute.Handle, out var app) == AXSuccess && app != IntPtr.Zero)
            {
                using var focused = new CfObject(app);
                if (AXUIElementGetPid(focused.Handle, out var pid) == AXSuccess && pid > 0) return pid;
            }
        }
        catch (Exception) { /* fall back to the window list */ }
        var own = Environment.ProcessId;
        return OnScreen().FirstOrDefault(w => w.Layer == NormalLayer && w.ProcessId != own && w.Alpha > 0)?.ProcessId ?? 0;
    }

    /// <summary>The process that started this one, or 0.</summary>
    public static int ParentProcessId(int processId)
    {
        if (processId <= 0) return 0;
        var info = new byte[ProcBsdInfoSize];
        return proc_pidinfo(processId, PROC_PIDTBSDINFO, 0, info, info.Length) == ProcBsdInfoSize
            ? BitConverter.ToInt32(info, ProcBsdInfoParentOffset)
            : 0;
    }

    // struct proc_bsdinfo: 136 bytes, pbi_ppid after pbi_flags, pbi_status, pbi_xstatus and pbi_pid.
    private const int PROC_PIDTBSDINFO = 3, ProcBsdInfoSize = 136, ProcBsdInfoParentOffset = 16;

    [DllImport("/usr/lib/libproc.dylib")]
    private static extern int proc_pidinfo(int pid, int flavor, ulong arg, byte[] buffer, int size);
}
