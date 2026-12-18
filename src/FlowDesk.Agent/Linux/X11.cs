using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace FlowDesk.Agent.Linux;

/// <summary>A rectangle in X11 root-window pixels.</summary>
internal readonly record struct X11Rect(int X, int Y, int Width, int Height)
{
    public bool Contains(int x, int y) => x >= X && x < X + Width && y >= Y && y < Y + Height;
}

/// <summary>
/// FlowDesk's connection to the X server, shared by the Linux layer. Every call goes through <see cref="Run{T}"/>,
/// which holds the lock. Xlib's default error handler ends the process (for example when a window closes between
/// two calls), so a handler that records the error instead is installed, passing errors on other connections (such
/// as Avalonia's) to the handler that was there before.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class X11 : IDisposable
{
    private static readonly Lock CreateGate = new();
    private static X11? _shared;
    private static XErrorHandler? _handler;     // kept alive: Xlib calls it
    private static IntPtr _previousHandler;
    private static IntPtr _ownDisplay;
    [ThreadStatic] private static int _lastError;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, nuint> _atoms = new(StringComparer.Ordinal);

    public IntPtr Display { get; }
    public nuint Root { get; }
    public int Screen { get; }

    private X11(IntPtr display)
    {
        Display = display;
        Screen = XDefaultScreen(display);
        Root = XDefaultRootWindow(display);
    }

    /// <summary>The shared connection, opened on first use. Throws with a plain message when there is no X display.</summary>
    public static X11 Shared
    {
        get
        {
            lock (CreateGate)
            {
                if (_shared is not null) return _shared;
                if (LinuxSession.Problem() is { } problem) throw new InvalidOperationException(problem);
                XInitThreads();
                var display = XOpenDisplay(null);
                if (display == IntPtr.Zero)
                    throw new InvalidOperationException(
                        $"FlowDesk could not connect to the X display ({Environment.GetEnvironmentVariable("DISPLAY") ?? "DISPLAY is not set"}).");
                _ownDisplay = display;
                _handler = OnError;
                _previousHandler = XSetErrorHandler(Marshal.GetFunctionPointerForDelegate(_handler));
                return _shared = new X11(display);
            }
        }
    }

    public T Run<T>(Func<X11, T> work)
    {
        lock (_gate) return work(this);
    }

    public void Run(Action<X11> work)
    {
        lock (_gate) work(this);
    }

    private static int OnError(IntPtr display, IntPtr errorEvent)
    {
        if (display == _ownDisplay)
        {
            // XErrorEvent: int type; Display*; XID resourceid; unsigned long serial; unsigned char error_code ...
            _lastError = Marshal.ReadByte(errorEvent, 32);
            return 0;
        }
        return _previousHandler != IntPtr.Zero
            ? Marshal.GetDelegateForFunctionPointer<XErrorHandler>(_previousHandler)(display, errorEvent)
            : 0;
    }

    /// <summary>Runs <paramref name="call"/> and reports whether the X server answered it with an error.</summary>
    public bool Succeeded(Action call)
    {
        _lastError = 0;
        call();
        XSync(Display, 0);
        return _lastError == 0;
    }

    public nuint Atom(string name)
    {
        if (_atoms.TryGetValue(name, out var atom)) return atom;
        return _atoms[name] = XInternAtom(Display, name, 0);
    }

    // ---- properties -----------------------------------------------------------------------------

    /// <summary>A property of 32-bit items (windows, atoms, cardinals), which Xlib returns as longs.</summary>
    public nuint[] LongProperty(nuint window, string property, int max = 4096)
    {
        _lastError = 0;
        if (XGetWindowProperty(Display, window, Atom(property), 0, max, 0, 0, out _, out var format, out var count, out _, out var data) != 0 ||
            data == IntPtr.Zero)
            return [];
        try
        {
            if (format != 32 || count == 0) return [];
            var result = new nuint[(int)count];
            for (var i = 0; i < result.Length; i++) result[i] = (nuint)Marshal.ReadIntPtr(data, i * IntPtr.Size);
            return result;
        }
        finally { XFree(data); }
    }

    public string? StringProperty(nuint window, string property)
    {
        if (XGetWindowProperty(Display, window, Atom(property), 0, 1024, 0, 0, out _, out var format, out var count, out _, out var data) != 0 ||
            data == IntPtr.Zero)
            return null;
        try
        {
            if (format != 8 || count == 0) return null;
            var bytes = new byte[(int)count];
            Marshal.Copy(data, bytes, 0, bytes.Length);
            return Encoding.UTF8.GetString(bytes);
        }
        finally { XFree(data); }
    }

    public bool HasProperty(nuint window, string property)
    {
        if (XGetWindowProperty(Display, window, Atom(property), 0, 1, 0, 0, out var type, out _, out _, out _, out var data) != 0) return false;
        if (data != IntPtr.Zero) XFree(data);
        return type != 0;
    }

    // ---- windows --------------------------------------------------------------------------------

    /// <summary>The children of a window, bottom to top.</summary>
    public nuint[] Children(nuint window)
    {
        if (XQueryTree(Display, window, out _, out _, out var children, out var count) == 0 || children == IntPtr.Zero) return [];
        try
        {
            var result = new nuint[count];
            for (var i = 0; i < result.Length; i++) result[i] = (nuint)Marshal.ReadIntPtr(children, i * IntPtr.Size);
            return result;
        }
        finally { XFree(children); }
    }

    /// <summary>Whether the window is mapped and visible, and its bounds in root coordinates.</summary>
    public bool TryGetBounds(nuint window, out X11Rect bounds, out bool viewable, out bool inputOnly)
    {
        bounds = default;
        viewable = inputOnly = false;
        _lastError = 0;
        if (XGetWindowAttributes(Display, window, out var attributes) == 0 || _lastError != 0) return false;
        if (XTranslateCoordinates(Display, window, Root, 0, 0, out var x, out var y, out _) == 0) return false;
        bounds = new X11Rect(x, y, attributes.width, attributes.height);
        viewable = attributes.map_state == IsViewable;
        inputOnly = attributes.@class == InputOnly;
        return true;
    }

    /// <summary>The application window inside a frame the window manager made (the one with WM_STATE), or the window itself.</summary>
    public nuint ClientWindow(nuint window, int depth = 0)
    {
        if (HasProperty(window, "WM_STATE")) return window;
        if (depth > 3) return 0;
        foreach (var child in Children(window).Reverse())
        {
            var client = ClientWindow(child, depth + 1);
            if (client != 0) return client;
        }
        return 0;
    }

    /// <summary>
    /// The process that owns a window. The X server knows it from the connection (XRes), which also gives the real
    /// process of sandboxed apps; _NET_WM_PID, which the app sets itself, is the fallback.
    /// </summary>
    public int ProcessOf(nuint window)
    {
        if (window == 0) return 0;
        var pid = XResPid(window);
        if (pid > 0) return pid;
        var client = ClientWindow(window);
        var values = LongProperty(client != 0 ? client : window, "_NET_WM_PID", 1);
        return values.Length > 0 ? (int)values[0] : 0;
    }

    private static bool _noXRes;

    private int XResPid(nuint window)
    {
        if (_noXRes) return 0;
        try
        {
            var spec = new XResClientIdSpec { client = window, mask = XResClientIdPidMask };
            if (XResQueryClientIds(Display, 1, ref spec, out var count, out var ids) != 0 || ids == IntPtr.Zero) return 0;
            try
            {
                var size = Marshal.SizeOf<XResClientIdValue>();
                for (var i = 0; i < (int)count; i++)
                {
                    var pid = XResGetClientPid(ids + i * size);
                    if (pid > 0) return pid;
                }
                return 0;
            }
            finally { XResClientIdsDestroy(count, ids); }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _noXRes = true; // libXRes is not installed: use _NET_WM_PID
            return 0;
        }
    }

    /// <summary>The window that has the focus, as the window manager reports it, else Xlib's input focus.</summary>
    public nuint ActiveWindow()
    {
        var active = LongProperty(Root, "_NET_ACTIVE_WINDOW", 1);
        if (active.Length > 0 && active[0] != 0) return active[0];
        XGetInputFocus(Display, out var focus, out _);
        return focus is 0 or 1 ? 0 : focus; // None or PointerRoot
    }

    /// <summary>Asks the window manager to activate a window (restoring it if minimised), the way a taskbar does.</summary>
    public void Activate(nuint window)
    {
        var message = new XClientMessageEvent
        {
            type = ClientMessage,
            send_event = 1,
            display = Display,
            window = window,
            message_type = Atom("_NET_ACTIVE_WINDOW"),
            format = 32,
            l0 = 2, // the request comes from a pager or taskbar, which window managers honour
            l1 = 0,
            l2 = 0,
        };
        XSendEvent(Display, Root, 0, (nint)(SubstructureRedirectMask | SubstructureNotifyMask), ref message);
        XMapRaised(Display, window);
        XFlush(Display);
    }

    /// <summary>Every monitor in root coordinates (XRandR), with which is the primary one; the whole screen without XRandR.</summary>
    public IReadOnlyList<(X11Rect Rect, bool Primary)> Monitors()
    {
        var found = new List<(X11Rect, bool)>();
        try
        {
            var monitors = XRRGetMonitors(Display, Root, 1, out var count);
            if (monitors != IntPtr.Zero)
            {
                try
                {
                    var size = Marshal.SizeOf<XRRMonitorInfo>();
                    for (var i = 0; i < count; i++)
                    {
                        var m = Marshal.PtrToStructure<XRRMonitorInfo>(monitors + i * size);
                        if (m.width > 0 && m.height > 0) found.Add((new X11Rect(m.x, m.y, m.width, m.height), m.primary != 0));
                    }
                }
                finally { XRRFreeMonitors(monitors); }
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { /* no XRandR */ }
        if (found.Count == 0) found.Add((new X11Rect(0, 0, XDisplayWidth(Display, Screen), XDisplayHeight(Display, Screen)), true));
        return found;
    }

    /// <summary>The primary monitor in root coordinates (XRandR), else the whole screen.</summary>
    public X11Rect PrimaryMonitor()
    {
        try
        {
            var monitors = XRRGetMonitors(Display, Root, 1, out var count);
            if (monitors != IntPtr.Zero)
            {
                try
                {
                    var size = Marshal.SizeOf<XRRMonitorInfo>();
                    X11Rect? first = null;
                    for (var i = 0; i < count; i++)
                    {
                        var m = Marshal.PtrToStructure<XRRMonitorInfo>(monitors + i * size);
                        var rect = new X11Rect(m.x, m.y, m.width, m.height);
                        if (m.width <= 0 || m.height <= 0) continue;
                        if (m.primary != 0) return rect;
                        first ??= rect;
                    }
                    if (first is { } any) return any;
                }
                finally { XRRFreeMonitors(monitors); }
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { /* no XRandR */ }
        return new X11Rect(0, 0, XDisplayWidth(Display, Screen), XDisplayHeight(Display, Screen));
    }

    public void Dispose() { /* the shared connection lives as long as the process */ }

    // ---- native ---------------------------------------------------------------------------------

    internal const int ZPixmap = 2, IsViewable = 2, InputOnly = 2, ClientMessage = 33;
    internal const long SubstructureNotifyMask = 1L << 19, SubstructureRedirectMask = 1L << 20;
    private const uint XResClientIdPidMask = 1 << 1;
    internal static readonly nuint AllPlanes = nuint.MaxValue;

    private const string LibX11 = "libX11.so.6", LibXtst = "libXtst.so.6", LibXRes = "libXRes.so.1", LibXrandr = "libXrandr.so.2";

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int XErrorHandler(IntPtr display, IntPtr errorEvent);

    [StructLayout(LayoutKind.Sequential)]
    internal struct XWindowAttributes
    {
        public int x, y, width, height, border_width, depth;
        public IntPtr visual;
        public nuint root;
        public int @class, bit_gravity, win_gravity, backing_store;
        public nuint backing_planes, backing_pixel;
        public int save_under;
        public nuint colormap;
        public int map_installed, map_state;
        public nint all_event_masks, your_event_mask, do_not_propagate_mask;
        public int override_redirect;
        public IntPtr screen;
    }

    /// <summary>XClientMessageEvent inside the 192-byte XEvent union.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 192)]
    internal struct XClientMessageEvent
    {
        [FieldOffset(0)] public int type;
        [FieldOffset(8)] public nuint serial;
        [FieldOffset(16)] public int send_event;
        [FieldOffset(24)] public IntPtr display;
        [FieldOffset(32)] public nuint window;
        [FieldOffset(40)] public nuint message_type;
        [FieldOffset(48)] public int format;
        [FieldOffset(56)] public nint l0;
        [FieldOffset(64)] public nint l1;
        [FieldOffset(72)] public nint l2;
        [FieldOffset(80)] public nint l3;
        [FieldOffset(88)] public nint l4;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct XImage
    {
        public int width, height, xoffset, format;
        public IntPtr data;
        public int byte_order, bitmap_unit, bitmap_bit_order, bitmap_pad, depth, bytes_per_line, bits_per_pixel;
        public nuint red_mask, green_mask, blue_mask;
        public IntPtr obdata;
        public IntPtr create_image, destroy_image, get_pixel, put_pixel, sub_image, add_pixel;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XResClientIdSpec { public nuint client; public uint mask; }

    [StructLayout(LayoutKind.Sequential)]
    private struct XResClientIdValue { public XResClientIdSpec spec; public nint length; public IntPtr value; }

    [StructLayout(LayoutKind.Sequential)]
    private struct XRRMonitorInfo
    {
        public nuint name;
        public int primary, automatic, noutput, x, y, width, height, mwidth, mheight;
        public IntPtr outputs;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int XDestroyImageFunc(IntPtr image);

    [DllImport(LibX11)] internal static extern int XInitThreads();
    [DllImport(LibX11)] private static extern IntPtr XOpenDisplay(string? name);
    [DllImport(LibX11)] private static extern IntPtr XSetErrorHandler(IntPtr handler);
    [DllImport(LibX11)] private static extern int XDefaultScreen(IntPtr display);
    [DllImport(LibX11)] private static extern nuint XDefaultRootWindow(IntPtr display);
    [DllImport(LibX11)] private static extern int XDisplayWidth(IntPtr display, int screen);
    [DllImport(LibX11)] private static extern int XDisplayHeight(IntPtr display, int screen);
    [DllImport(LibX11)] internal static extern int XFlush(IntPtr display);
    [DllImport(LibX11)] internal static extern int XSync(IntPtr display, int discard);
    [DllImport(LibX11)] internal static extern int XFree(IntPtr data);
    [DllImport(LibX11)] private static extern nuint XInternAtom(IntPtr display, string name, int onlyIfExists);
    [DllImport(LibX11)]
    private static extern int XGetWindowProperty(IntPtr display, nuint window, nuint property, nint offset, nint length, int delete,
        nuint requestedType, out nuint actualType, out int actualFormat, out nuint itemCount, out nuint bytesAfter, out IntPtr data);
    [DllImport(LibX11)]
    private static extern int XQueryTree(IntPtr display, nuint window, out nuint root, out nuint parent, out IntPtr children, out uint count);
    [DllImport(LibX11)] private static extern int XGetWindowAttributes(IntPtr display, nuint window, out XWindowAttributes attributes);
    [DllImport(LibX11)]
    private static extern int XTranslateCoordinates(IntPtr display, nuint source, nuint destination, int x, int y, out int destX, out int destY, out nuint child);
    [DllImport(LibX11)] private static extern int XGetInputFocus(IntPtr display, out nuint focus, out int revertTo);
    [DllImport(LibX11)] private static extern int XSendEvent(IntPtr display, nuint window, int propagate, nint mask, ref XClientMessageEvent ev);
    [DllImport(LibX11)] private static extern int XMapRaised(IntPtr display, nuint window);
    [DllImport(LibX11)] internal static extern int XRaiseWindow(IntPtr display, nuint window);
    [DllImport(LibX11)] internal static extern int XSetInputFocus(IntPtr display, nuint window, int revertTo, nuint time);
    [DllImport(LibX11)]
    internal static extern IntPtr XGetImage(IntPtr display, nuint drawable, int x, int y, uint width, uint height, nuint planeMask, int format);
    [DllImport(LibX11)]
    internal static extern int XQueryPointer(IntPtr display, nuint window, out nuint root, out nuint child, out int rootX, out int rootY,
        out int winX, out int winY, out uint mask);
    [DllImport(LibX11)] internal static extern byte XKeysymToKeycode(IntPtr display, nuint keysym);
    [DllImport(LibX11)] internal static extern int XDisplayKeycodes(IntPtr display, out int min, out int max);
    [DllImport(LibX11)] internal static extern IntPtr XGetKeyboardMapping(IntPtr display, byte first, int count, out int keysymsPerKeycode);
    [DllImport(LibX11)]
    internal static extern int XChangeKeyboardMapping(IntPtr display, int first, int keysymsPerKeycode, nuint[] keysyms, int count);

    [DllImport(LibXtst)] internal static extern int XTestFakeMotionEvent(IntPtr display, int screen, int x, int y, nuint delay);
    [DllImport(LibXtst)] internal static extern int XTestFakeButtonEvent(IntPtr display, uint button, int isPress, nuint delay);
    [DllImport(LibXtst)] internal static extern int XTestFakeKeyEvent(IntPtr display, uint keycode, int isPress, nuint delay);

    [DllImport(LibXRes)] private static extern int XResQueryClientIds(IntPtr display, nint specCount, ref XResClientIdSpec spec, out nint count, out IntPtr ids);
    [DllImport(LibXRes)] private static extern int XResGetClientPid(IntPtr value);
    [DllImport(LibXRes)] private static extern void XResClientIdsDestroy(nint count, IntPtr ids);

    [DllImport(LibXrandr)] private static extern IntPtr XRRGetMonitors(IntPtr display, nuint window, int getActive, out int count);
    [DllImport(LibXrandr)] private static extern void XRRFreeMonitors(IntPtr monitors);
}
