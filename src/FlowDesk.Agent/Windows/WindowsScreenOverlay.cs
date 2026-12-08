using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;

namespace FlowDesk.Agent.Windows;

/// <summary>
/// The frame around the primary monitor while FlowDesk works, like the border a meeting app draws when
/// you share your screen. It is a layered, topmost, click-through tool window drawn with per-pixel
/// alpha, so mouse clicks (FlowDesk's and the person's) go straight to the application underneath.
/// </summary>
/// <remarks>
/// The window asks Windows to leave it out of screen captures (WDA_EXCLUDEFROMCAPTURE, Windows 10
/// 2004 and later), so FlowDesk's screenshots show the application, not the frame. The first time it is
/// shown it checks that this worked; if the frame does appear in a capture, it is hidden for the
/// moment of each screenshot instead.
/// </remarks>
[SupportedOSPlatform("windows")]
public sealed class WindowsScreenOverlay : IScreenOverlay, IDisposable
{
    private const string ClassName = "FlowDeskScreenOverlay";

    private readonly ConcurrentQueue<Action> _queue = new();
    private readonly ManualResetEventSlim _ready = new();
    private readonly Thread _thread;
    private readonly ILogger _logger;
    private readonly OverlayColor _color;
    private Native.WndProc? _wndProc; // kept alive while the window exists
    private IntPtr _hwnd;
    private OverlayState _state = OverlayState.Working();
    private volatile bool _visible;
    private volatile bool _excludedFromCapture;
    private bool _checkedCapture;
    private bool _disposed;

    public WindowsScreenOverlay(OverlayColor color = OverlayColor.Green, ILogger<WindowsScreenOverlay>? logger = null)
    {
        _color = color;
        _logger = logger ?? NullLogger<WindowsScreenOverlay>.Instance;
        _thread = new Thread(Run) { IsBackground = true, Name = "FlowDesk overlay" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(5));
    }

    /// <summary>False when Windows could not create the window; the overlay then does nothing.</summary>
    public bool IsAvailable => _hwnd != IntPtr.Zero;

    public void Show(OverlayState state) => Post(() =>
    {
        if (state.Mode != _state.Mode || !_visible) _logger.LogDebug("Screen frame: {Mode}", state.Mode);
        _state = state;
        Render();
        if (!_visible)
        {
            Native.ShowWindow(_hwnd, Native.SW_SHOWNOACTIVATE);
            _visible = true;
        }
        Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        if (!_checkedCapture)
        {
            _checkedCapture = true;
            CheckCaptureExclusion();
        }
    });

    public void Hide() => Post(() =>
    {
        if (_visible) _logger.LogDebug("Screen frame hidden");
        Native.ShowWindow(_hwnd, Native.SW_HIDE);
        _visible = false;
    });

    public IDisposable ConcealForCapture()
    {
        if (!IsAvailable || !_visible || _excludedFromCapture) return NoopDisposable.Instance;

        // Fallback for Windows versions that cannot exclude the window: hide it for the capture.
        Send(() =>
        {
            Native.ShowWindow(_hwnd, Native.SW_HIDE);
            Native.DwmFlush(); // wait until the desktop has been recomposed without the frame
        });
        return new Restore(this);
    }

    private sealed class Restore(WindowsScreenOverlay owner) : IDisposable
    {
        private int _done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0)
                owner.Post(() => { if (owner._visible) Native.ShowWindow(owner._hwnd, Native.SW_SHOWNOACTIVATE); });
        }
    }

    // ---- window thread ------------------------------------------------------------------------

    private void Run()
    {
        try
        {
            Native.SetThreadDpiAwarenessContext(Native.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
            var instance = Native.GetModuleHandle(null);
            _wndProc = WindowProc;
            var wc = new Native.WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<Native.WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                hInstance = instance,
                lpszClassName = ClassName,
            };
            if (Native.RegisterClassEx(ref wc) == 0 && Marshal.GetLastWin32Error() != Native.ERROR_CLASS_ALREADY_EXISTS)
            {
                _logger.LogWarning("Could not register the overlay window class ({Error})", Marshal.GetLastWin32Error());
                return;
            }

            _hwnd = Native.CreateWindowEx(
                Native.WS_EX_LAYERED | Native.WS_EX_TRANSPARENT | Native.WS_EX_TOPMOST | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE,
                ClassName, "FlowDesk", Native.WS_POPUP, 0, 0, 1, 1, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero)
            {
                _logger.LogWarning("Could not create the overlay window ({Error})", Marshal.GetLastWin32Error());
                return;
            }

            _excludedFromCapture = Native.SetWindowDisplayAffinity(_hwnd, Native.WDA_EXCLUDEFROMCAPTURE);
            if (_excludedFromCapture)
                _logger.LogInformation("Created the screen frame ({Color}); Windows keeps it out of screen captures", _color);
            else
                _logger.LogInformation("Created the screen frame ({Color}). This Windows version cannot keep it out of captures; it will hide during screenshots.", _color);
        }
        finally
        {
            _ready.Set();
        }

        while (Native.GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            Native.TranslateMessage(ref msg);
            Native.DispatchMessage(ref msg);
        }
    }

    private IntPtr WindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case Native.WM_APP:
                while (_queue.TryDequeue(out var action))
                {
                    try { action(); }
                    catch (Exception ex) { _logger.LogWarning(ex, "Overlay update failed"); }
                }
                return IntPtr.Zero;
            case Native.WM_NCHITTEST:
                return new IntPtr(Native.HTTRANSPARENT); // never take the mouse
            case Native.WM_DISPLAYCHANGE:
            case Native.WM_DPICHANGED:
                // Resolution or scaling changed: redraw at the new size. An error must not leave this
                // window procedure: Windows would end the whole process.
                if (_visible)
                {
                    try { Render(); }
                    catch (Exception ex) { _logger.LogWarning(ex, "Could not redraw the screen frame after a display change"); }
                }
                return IntPtr.Zero;
            case Native.WM_DESTROY:
                Native.PostQuitMessage(0);
                return IntPtr.Zero;
        }
        return Native.DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private void Post(Action action)
    {
        if (!IsAvailable || _disposed) return;
        _queue.Enqueue(action);
        Native.PostMessage(_hwnd, Native.WM_APP, IntPtr.Zero, IntPtr.Zero);
    }

    private void Send(Action action)
    {
        if (!IsAvailable || _disposed) return;
        using var done = new ManualResetEventSlim();
        Post(() => { try { action(); } finally { done.Set(); } });
        done.Wait(TimeSpan.FromSeconds(2));
    }

    /// <summary>Draws the frame into a bitmap the size of the primary monitor and hands it to Windows.</summary>
    private void Render()
    {
        var monitor = Native.MonitorFromPoint(new Native.POINT { X = 0, Y = 0 }, Native.MONITOR_DEFAULTTOPRIMARY);
        var info = new Native.MONITORINFO { cbSize = (uint)Marshal.SizeOf<Native.MONITORINFO>() };
        if (!Native.GetMonitorInfo(monitor, ref info)) return;

        var bounds = info.rcMonitor;
        int width = bounds.Right - bounds.Left, height = bounds.Bottom - bounds.Top;
        if (width <= 0 || height <= 0) return;

        var scale = Native.GetDpiForMonitor(monitor, Native.MDT_EFFECTIVE_DPI, out var dpi, out _) == 0 ? dpi / 96f : 1f;

        var screenDc = Native.GetDC(IntPtr.Zero);
        var memoryDc = Native.CreateCompatibleDC(screenDc);
        var header = new NativeMethods.BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
            biWidth = width,
            biHeight = -height, // top-down
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0, // BI_RGB
        };
        var bitmap = Native.CreateDIBSection(memoryDc, ref header, NativeMethods.DIB_RGB_COLORS, out var bits, IntPtr.Zero, 0);
        var previous = Native.SelectObject(memoryDc, bitmap);
        try
        {
            if (bitmap == IntPtr.Zero || bits == IntPtr.Zero) return;

            // Premultiplied BGRA is exactly what UpdateLayeredWindow expects.
            using (var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul), bits, width * 4))
            {
                OverlayRenderer.Render(surface.Canvas, width, height, scale, _state, _color);
                surface.Canvas.Flush();
            }

            var position = new Native.POINT { X = bounds.Left, Y = bounds.Top };
            var size = new Native.SIZE { cx = width, cy = height };
            var source = new Native.POINT();
            var blend = new Native.BLENDFUNCTION { BlendOp = 0 /* AC_SRC_OVER */, SourceConstantAlpha = 255, AlphaFormat = 1 /* AC_SRC_ALPHA */ };
            if (!Native.UpdateLayeredWindow(_hwnd, screenDc, ref position, ref size, memoryDc, ref source, 0, ref blend, Native.ULW_ALPHA))
                _logger.LogWarning("Could not draw the overlay ({Error})", Marshal.GetLastWin32Error());
        }
        finally
        {
            Native.SelectObject(memoryDc, previous);
            if (bitmap != IntPtr.Zero) Native.DeleteObject(bitmap);
            Native.DeleteDC(memoryDc);
            Native.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    /// <summary>
    /// Captures a few points on the border the same way <see cref="WindowsComputer"/> captures the
    /// screen. If they all come back in the border colour, the exclusion did not work.
    /// </summary>
    private void CheckCaptureExclusion()
    {
        if (!_excludedFromCapture) return;
        Native.DwmFlush();

        var monitor = Native.MonitorFromPoint(new Native.POINT(), Native.MONITOR_DEFAULTTOPRIMARY);
        var info = new Native.MONITORINFO { cbSize = (uint)Marshal.SizeOf<Native.MONITORINFO>() };
        if (!Native.GetMonitorInfo(monitor, ref info)) return;
        var r = info.rcMonitor;
        int w = r.Right - r.Left, h = r.Bottom - r.Top;
        (int X, int Y)[] points = [(r.Left + 1, r.Top + h / 2), (r.Right - 2, r.Top + h / 2), (r.Left + w / 4, r.Bottom - 2), (r.Left + 3 * w / 4, r.Bottom - 2)];

        var expected = OverlayRenderer.BorderColor(_state.Mode, _color);
        var screenDc = Native.GetDC(IntPtr.Zero);
        var memoryDc = Native.CreateCompatibleDC(screenDc);
        var bitmap = Native.CreateCompatibleBitmap(screenDc, 1, 1);
        var previous = Native.SelectObject(memoryDc, bitmap);
        try
        {
            var captured = points.All(p =>
            {
                Native.BitBlt(memoryDc, 0, 0, 1, 1, screenDc, p.X, p.Y, NativeMethods.SRCCOPY | NativeMethods.CAPTUREBLT);
                var c = Native.GetPixel(memoryDc, 0, 0); // 0x00BBGGRR
                int red = (int)(c & 0xFF), green = (int)((c >> 8) & 0xFF), blue = (int)((c >> 16) & 0xFF);
                return Math.Abs(red - expected.Red) < 24 && Math.Abs(green - expected.Green) < 24 && Math.Abs(blue - expected.Blue) < 24;
            });
            if (captured)
            {
                _excludedFromCapture = false;
                _logger.LogInformation("The overlay shows up in screen captures here; it will hide during screenshots.");
            }
        }
        finally
        {
            Native.SelectObject(memoryDc, previous);
            Native.DeleteObject(bitmap);
            Native.DeleteDC(memoryDc);
            Native.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    public void Dispose()
    {
        if (_disposed || !IsAvailable) return;
        Post(() => Native.DestroyWindow(_hwnd));
        _disposed = true;
        _thread.Join(TimeSpan.FromSeconds(2));
    }

    private static class Native
    {
        public const uint WS_POPUP = 0x80000000;
        public const uint WS_EX_LAYERED = 0x00080000;
        public const uint WS_EX_TRANSPARENT = 0x00000020;
        public const uint WS_EX_TOPMOST = 0x00000008;
        public const uint WS_EX_TOOLWINDOW = 0x00000080;
        public const uint WS_EX_NOACTIVATE = 0x08000000;

        public const uint WM_DESTROY = 0x0002;
        public const uint WM_NCHITTEST = 0x0084;
        public const uint WM_DISPLAYCHANGE = 0x007E;
        public const uint WM_DPICHANGED = 0x02E0;
        public const uint WM_APP = 0x8000;
        public const int HTTRANSPARENT = -1;

        public const int SW_HIDE = 0;
        public const int SW_SHOWNOACTIVATE = 4;
        public static readonly IntPtr HWND_TOPMOST = new(-1);
        public const uint SWP_NOSIZE = 0x0001;
        public const uint SWP_NOMOVE = 0x0002;
        public const uint SWP_NOACTIVATE = 0x0010;

        public const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
        public const uint ULW_ALPHA = 0x00000002;
        public const uint MONITOR_DEFAULTTOPRIMARY = 1;
        public const int MDT_EFFECTIVE_DPI = 0;
        public const int ERROR_CLASS_ALREADY_EXISTS = 1410;
        public static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new(-4);

        public delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct WNDCLASSEX
        {
            public uint cbSize;
            public uint style;
            public IntPtr lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            public string? lpszMenuName;
            public string lpszClassName;
            public IntPtr hIconSm;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public POINT pt;
            public uint lPrivate;
        }

        [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X; public int Y; }
        [StructLayout(LayoutKind.Sequential)] public struct SIZE { public int cx; public int cy; }
        [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        public struct MONITORINFO
        {
            public uint cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct BLENDFUNCTION
        {
            public byte BlendOp;
            public byte BlendFlags;
            public byte SourceConstantAlpha;
            public byte AlphaFormat;
        }

        [DllImport("user32.dll", EntryPoint = "RegisterClassExW", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern ushort RegisterClassEx(ref WNDCLASSEX wc);

        [DllImport("user32.dll", EntryPoint = "CreateWindowExW", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern IntPtr CreateWindowEx(uint exStyle, string className, string windowName, uint style,
            int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

        [DllImport("user32.dll", EntryPoint = "DefWindowProcW")]
        public static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", EntryPoint = "GetMessageW")]
        public static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);

        [DllImport("user32.dll")]
        public static extern bool TranslateMessage(ref MSG msg);

        [DllImport("user32.dll", EntryPoint = "DispatchMessageW")]
        public static extern IntPtr DispatchMessage(ref MSG msg);

        [DllImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)]
        public static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern void PostQuitMessage(int exitCode);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool DestroyWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        public static extern bool ShowWindow(IntPtr hwnd, int command);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr screenDc, ref POINT position, ref SIZE size,
            IntPtr sourceDc, ref POINT sourcePosition, uint colorKey, ref BLENDFUNCTION blend, uint flags);

        [DllImport("user32.dll")]
        public static extern IntPtr MonitorFromPoint(POINT pt, uint flags);

        [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
        public static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);

        [DllImport("user32.dll")]
        public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);

        [DllImport("user32.dll")]
        public static extern IntPtr GetDC(IntPtr hwnd);

        [DllImport("user32.dll")]
        public static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);

        [DllImport("shcore.dll")]
        public static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);

        [DllImport("dwmapi.dll")]
        public static extern int DwmFlush();

        [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)]
        public static extern IntPtr GetModuleHandle(string? moduleName);

        [DllImport("gdi32.dll")]
        public static extern IntPtr CreateCompatibleDC(IntPtr dc);

        [DllImport("gdi32.dll")]
        public static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int width, int height);

        [DllImport("gdi32.dll")]
        public static extern IntPtr CreateDIBSection(IntPtr dc, ref NativeMethods.BITMAPINFOHEADER header, uint usage,
            out IntPtr bits, IntPtr section, uint offset);

        [DllImport("gdi32.dll")]
        public static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);

        [DllImport("gdi32.dll")]
        public static extern bool DeleteObject(IntPtr obj);

        [DllImport("gdi32.dll")]
        public static extern bool DeleteDC(IntPtr dc);

        [DllImport("gdi32.dll")]
        public static extern bool BitBlt(IntPtr dest, int x, int y, int width, int height, IntPtr source, int sx, int sy, int rop);

        [DllImport("gdi32.dll")]
        public static extern uint GetPixel(IntPtr dc, int x, int y);
    }
}
