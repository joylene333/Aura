using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowDesk.Agent.Windows;

/// <summary>
/// Finds the process behind a window (the one under a point, or the one with the focus) and checks it against
/// the applications FlowDesk may use: those listed in its settings and those the current task opened. Dialogs an
/// application opens belong to its process, so they are allowed with it; so is a program the application
/// started itself (a launcher's real program). Windows prompts, the taskbar and other programs are not.
/// With nothing listed and nothing opened yet, nothing is limited.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsWindowGuard(IReadOnlyList<AllowedApplication> applications, ILogger<WindowsWindowGuard>? logger = null) : IWindowGuard
{
    private readonly AllowedExecutables _listed = new(applications);
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;
    private TaskApplications _task = new();

    public IReadOnlyList<string> AllowedNames => _listed.Names;

    public bool Active => !_listed.IsEmpty || !_task.IsEmpty;

    public void BeginTask(TaskApplications applications) => _task = applications;

    public string? CheckPoint(ScreenPoint point)
    {
        if (!Active) return null;
        var window = TopLevelWindowAt(point);
        return window == IntPtr.Zero
            ? $"There is no window at that point. FlowDesk may only use {AllowedList()}."
            : Check(window, "The window at that point");
    }

    public string? CheckForeground()
    {
        if (!Active) return null;
        var window = GetForegroundWindow();
        return window == IntPtr.Zero
            ? $"No window has the focus. Click into {AllowedList()} first."
            : Check(window, "The window that has the focus");
    }

    public string? CheckProcess(int processId)
    {
        if (!Active) return null;
        var path = ExecutablePath(processId);
        return IsAllowed(processId, path) ? null : Refusal("That control", path);
    }

    private string? Check(IntPtr window, string what)
    {
        GetWindowThreadProcessId(window, out var processId);
        var path = ExecutablePath((int)processId);
        return IsAllowed((int)processId, path) ? null : Refusal(what, path);
    }

    private bool IsAllowed(int processId, string? path)
    {
        if (_listed.IsAllowed(path) || _task.Owner(path, processId) is not null) return true;

        // A program started by an allowed one (a launcher's real program, a helper) belongs to the same application.
        var parent = ParentProcessId(processId);
        for (var depth = 0; parent > 0 && depth < 3; depth++)
        {
            var parentPath = ExecutablePath(parent);
            var owner = _task.Owner(parentPath, parent) ?? (_listed.IsAllowed(parentPath) ? "listed" : null);
            if (owner is not null)
            {
                if (owner != "listed") _task.Add(owner, path, processId);
                _logger.LogInformation("{Program} was started by {Parent}, so it is allowed with it",
                    path is null ? "a program" : Path.GetFileName(path), parentPath is null ? "an allowed program" : Path.GetFileName(parentPath));
                return true;
            }
            parent = ParentProcessId(parent);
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

    /// <summary>
    /// The top-level window under a point, skipping FlowDesk's own click-through screen frame (and any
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

    internal static string? ExecutablePath(int processId)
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

    /// <summary>The process that started this one (it may have exited since), or 0.</summary>
    private static int ParentProcessId(int processId)
    {
        var snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snapshot == INVALID_HANDLE_VALUE) return 0;
        try
        {
            var entry = new PROCESSENTRY32 { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32>() };
            if (!Process32First(snapshot, ref entry)) return 0;
            do
            {
                if (entry.th32ProcessID == (uint)processId) return (int)entry.th32ParentProcessID;
            } while (Process32Next(snapshot, ref entry));
            return 0;
        }
        finally
        {
            CloseHandle(snapshot);
        }
    }

    private const uint GA_ROOT = 2, GW_HWNDNEXT = 2, PROCESS_QUERY_LIMITED_INFORMATION = 0x1000, TH32CS_SNAPPROCESS = 0x2;
    private static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X; public int Y; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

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
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32FirstW")] private static extern bool Process32First(IntPtr snapshot, ref PROCESSENTRY32 entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32NextW")] private static extern bool Process32Next(IntPtr snapshot, ref PROCESSENTRY32 entry);
}
