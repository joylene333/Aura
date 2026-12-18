using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using static FlowDesk.Agent.Windows.NativeMethods;

namespace FlowDesk.Agent.Windows;

/// <summary>
/// Controls the primary monitor of the local Windows session with GDI screen capture and
/// SendInput. Needs the process to be per-monitor DPI aware so that every coordinate is a
/// physical pixel; call <see cref="EnsureDpiAwareness"/> once at startup.
/// </summary>
/// <remarks>
/// Windows blocks input into windows of elevated (administrator) programs from a normal process.
/// If the legacy app runs elevated, FlowDesk must run elevated too.
/// </remarks>
[SupportedOSPlatform("windows")]
public sealed class WindowsComputer : IComputer
{
    private static readonly int InputSize = Marshal.SizeOf<INPUT>();

    /// <summary>Makes coordinates physical pixels. Harmless if the app manifest already did it.</summary>
    public static void EnsureDpiAwareness() => SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);

    public ScreenSize GetScreenSize() => new(GetSystemMetrics(SM_CXSCREEN), GetSystemMetrics(SM_CYSCREEN));

    public RawScreenshot CaptureScreen() => Capture(0, 0, GetScreenSize());

    public RawScreenshot CaptureDisplay(DisplayInfo display) =>
        Capture(display.Bounds.Left, display.Bounds.Top, new ScreenSize(display.Bounds.Width, display.Bounds.Height));

    /// <summary>Every monitor, from EnumDisplayMonitors: in the virtual screen's coordinates, where the primary one is at (0, 0).</summary>
    public IReadOnlyList<DisplayInfo> GetDisplays()
    {
        var found = new List<(ScreenRect Bounds, bool Primary)>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, _, _, _) =>
        {
            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(monitor, ref info))
            {
                var r = info.rcMonitor;
                found.Add((new ScreenRect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top), (info.dwFlags & MONITORINFOF_PRIMARY) != 0));
            }
            return true;
        }, IntPtr.Zero);
        if (found.Count == 0)
        {
            var size = GetScreenSize();
            return [new DisplayInfo(1, new ScreenRect(0, 0, size.Width, size.Height), true)];
        }
        return DisplayList.Number(found);
    }

    /// <summary>A part of the virtual screen (all monitors), from its top-left in the primary monitor's coordinates.</summary>
    private static RawScreenshot Capture(int left, int top, ScreenSize size)
    {
        var screenDc = GetDC(IntPtr.Zero);
        var memoryDc = CreateCompatibleDC(screenDc);
        var bitmap = CreateCompatibleBitmap(screenDc, size.Width, size.Height);
        var previous = SelectObject(memoryDc, bitmap);
        try
        {
            if (!BitBlt(memoryDc, 0, 0, size.Width, size.Height, screenDc, left, top, SRCCOPY | CAPTUREBLT))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Screen capture failed.");

            var header = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = size.Width,
                biHeight = -size.Height, // negative = top-down rows
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0, // BI_RGB
            };

            var pixels = new byte[size.Width * size.Height * 4];
            SelectObject(memoryDc, previous);
            if (GetDIBits(memoryDc, bitmap, 0, (uint)size.Height, pixels, ref header, DIB_RGB_COLORS) == 0)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Reading the screen capture failed.");

            return new RawScreenshot(size, pixels);
        }
        finally
        {
            SelectObject(memoryDc, previous);
            DeleteObject(bitmap);
            DeleteDC(memoryDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    public ScreenPoint GetCursorPosition() =>
        GetCursorPos(out var p) ? new ScreenPoint(p.X, p.Y) : new ScreenPoint(0, 0);

    public void MoveMouse(ScreenPoint point)
    {
        if (!SetCursorPos(point.X, point.Y))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not move the mouse.");
    }

    public void Click(ScreenPoint point, MouseButton button, int clickCount)
    {
        MoveMouse(point);
        Thread.Sleep(40);
        var (down, up) = button switch
        {
            MouseButton.Right => (MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP),
            MouseButton.Middle => (MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_MIDDLEUP),
            _ => (MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP),
        };

        for (var i = 0; i < clickCount; i++)
        {
            Send(Mouse(down), Mouse(up));
            if (i < clickCount - 1) Thread.Sleep(60); // well inside the double-click time
        }
    }

    public void Drag(ScreenPoint from, ScreenPoint to)
    {
        MoveMouse(from);
        Thread.Sleep(60);
        Send(Mouse(MOUSEEVENTF_LEFTDOWN));
        const int steps = 15;
        for (var i = 1; i <= steps; i++)
        {
            MoveMouse(new ScreenPoint(from.X + (to.X - from.X) * i / steps, from.Y + (to.Y - from.Y) * i / steps));
            Thread.Sleep(15);
        }
        Send(Mouse(MOUSEEVENTF_LEFTUP));
    }

    public void Scroll(ScreenPoint point, int verticalClicks, int horizontalClicks)
    {
        MoveMouse(point);
        Thread.Sleep(40);
        if (verticalClicks != 0) Send(Mouse(MOUSEEVENTF_WHEEL, verticalClicks * WHEEL_DELTA));
        if (horizontalClicks != 0) Send(Mouse(MOUSEEVENTF_HWHEEL, horizontalClicks * WHEEL_DELTA));
    }

    public void PressKeys(IReadOnlyList<VirtualKey> chord)
    {
        var inputs = new List<INPUT>(chord.Count * 2);
        inputs.AddRange(chord.Select(k => Key(k, keyUp: false)));
        inputs.AddRange(chord.Reverse().Select(k => Key(k, keyUp: true)));
        Send([.. inputs]);
    }

    public void TypeText(string text, TimeSpan delayBetweenKeys)
    {
        foreach (var ch in text.ReplaceLineEndings("\n"))
        {
            switch (ch)
            {
                case '\n': PressKeys([VirtualKey.Enter]); break;
                case '\t': PressKeys([VirtualKey.Tab]); break;
                default: Send(Unicode(ch, keyUp: false), Unicode(ch, keyUp: true)); break;
            }

            if (delayBetweenKeys > TimeSpan.Zero) Thread.Sleep(delayBetweenKeys);
        }
    }

    private static void Send(params INPUT[] inputs)
    {
        if (inputs.Length == 0) return;
        var sent = SendInput((uint)inputs.Length, inputs, InputSize);
        if (sent != inputs.Length)
            throw new Win32Exception(Marshal.GetLastWin32Error(),
                "Windows blocked the simulated input. If the target app runs as administrator, run FlowDesk as administrator too.");
    }

    private static INPUT Mouse(uint flags, int data = 0) => new()
    {
        type = INPUT_MOUSE,
        U = new InputUnion { mi = new MOUSEINPUT { dwFlags = flags, mouseData = data } },
    };

    private static INPUT Key(VirtualKey key, bool keyUp) => new()
    {
        type = INPUT_KEYBOARD,
        U = new InputUnion
        {
            ki = new KEYBDINPUT
            {
                wVk = (ushort)key,
                dwFlags = (keyUp ? KEYEVENTF_KEYUP : 0) | (key.IsExtended() ? KEYEVENTF_EXTENDEDKEY : 0),
            },
        },
    };

    private static INPUT Unicode(char ch, bool keyUp) => new()
    {
        type = INPUT_KEYBOARD,
        U = new InputUnion
        {
            ki = new KEYBDINPUT { wScan = ch, dwFlags = KEYEVENTF_UNICODE | (keyUp ? KEYEVENTF_KEYUP : 0) },
        },
    };
}
