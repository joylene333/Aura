using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using static FlowDesk.Agent.Linux.X11;

namespace FlowDesk.Agent.Linux;

/// <summary>
/// Controls the primary monitor of an X11 desktop: screenshots with XGetImage, mouse and keyboard with the XTest
/// extension, which every X server has. Coordinates are pixels of the primary monitor, (0, 0) at its top left.
/// Characters the keyboard layout lacks are typed by briefly giving a spare key that character, as xdotool does.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class LinuxComputer : IComputer
{
    private readonly X11 _x = X11.Shared;

    public ScreenSize GetScreenSize()
    {
        var monitor = _x.Run(x => x.PrimaryMonitor());
        return new ScreenSize(monitor.Width, monitor.Height);
    }

    public RawScreenshot CaptureScreen() => _x.Run(x =>
    {
        var monitor = x.PrimaryMonitor();
        return Capture(x, monitor.X, monitor.Y, monitor.Width, monitor.Height);
    });

    /// <summary>Every monitor, relative to the primary one's top-left like every other coordinate.</summary>
    public IReadOnlyList<DisplayInfo> GetDisplays() => _x.Run(x =>
    {
        var primary = x.PrimaryMonitor();
        return DisplayList.Number(x.Monitors().Select(m =>
            (new ScreenRect(m.Rect.X - primary.X, m.Rect.Y - primary.Y, m.Rect.Width, m.Rect.Height), m.Rect == primary)));
    });

    public RawScreenshot CaptureDisplay(DisplayInfo display) => _x.Run(x =>
    {
        var primary = x.PrimaryMonitor();
        return Capture(x, primary.X + display.Bounds.Left, primary.Y + display.Bounds.Top, display.Bounds.Width, display.Bounds.Height);
    });

    private static RawScreenshot Capture(X11 x, int left, int top, int width, int height)
    {
        var image = XGetImage(x.Display, x.Root, left, top, (uint)width, (uint)height, AllPlanes, ZPixmap);
        if (image == IntPtr.Zero) throw new InvalidOperationException("The X server did not return a screenshot.");
        try { return ToBgra(Marshal.PtrToStructure<XImage>(image)); }
        finally
        {
            var destroy = Marshal.PtrToStructure<XImage>(image).destroy_image;
            if (destroy != IntPtr.Zero) Marshal.GetDelegateForFunctionPointer<XDestroyImageFunc>(destroy)(image);
        }
    }

    /// <summary>Converts the server's pixel layout (usually BGRX, 32 bits) to BGRA.</summary>
    internal static RawScreenshot ToBgra(XImage image)
    {
        int width = image.width, height = image.height;
        var pixels = new byte[width * height * 4];
        var row = new byte[image.bytes_per_line];
        var fast = image.bits_per_pixel == 32 && image.red_mask == 0xff0000 && image.green_mask == 0xff00 && image.blue_mask == 0xff &&
                   image.byte_order == 0; // LSBFirst: bytes are B, G, R, X
        int bytesPerPixel = image.bits_per_pixel / 8;
        int rs = Shift(image.red_mask), gs = Shift(image.green_mask), bs = Shift(image.blue_mask);
        int rb = Bits(image.red_mask), gb = Bits(image.green_mask), bb = Bits(image.blue_mask);
        for (var y = 0; y < height; y++)
        {
            Marshal.Copy(image.data + y * image.bytes_per_line, row, 0, row.Length);
            var o = y * width * 4;
            if (fast)
            {
                for (var x = 0; x < width; x++)
                {
                    var i = x * 4;
                    pixels[o++] = row[i];
                    pixels[o++] = row[i + 1];
                    pixels[o++] = row[i + 2];
                    pixels[o++] = 255;
                }
                continue;
            }
            for (var x = 0; x < width; x++)
            {
                ulong value = 0;
                var i = x * bytesPerPixel;
                for (var b = 0; b < bytesPerPixel; b++)
                    value |= image.byte_order == 0 ? (ulong)row[i + b] << (8 * b) : (ulong)row[i + b] << (8 * (bytesPerPixel - 1 - b));
                pixels[o++] = Scale(value, image.blue_mask, bs, bb);
                pixels[o++] = Scale(value, image.green_mask, gs, gb);
                pixels[o++] = Scale(value, image.red_mask, rs, rb);
                pixels[o++] = 255;
            }
        }
        return new RawScreenshot(new ScreenSize(width, height), pixels);
    }

    private static int Shift(nuint mask) => mask == 0 ? 0 : System.Numerics.BitOperations.TrailingZeroCount((ulong)mask);
    private static int Bits(nuint mask) => System.Numerics.BitOperations.PopCount((ulong)mask);

    private static byte Scale(ulong value, nuint mask, int shift, int bits)
    {
        if (bits == 0) return 0;
        var v = (value & (ulong)mask) >> shift;
        return (byte)(bits >= 8 ? v >> (bits - 8) : v * 255 / ((1UL << bits) - 1));
    }

    public ScreenPoint GetCursorPosition() => _x.Run(x =>
    {
        var monitor = x.PrimaryMonitor();
        XQueryPointer(x.Display, x.Root, out _, out _, out var rx, out var ry, out _, out _, out _);
        return new ScreenPoint(rx - monitor.X, ry - monitor.Y);
    });

    public void MoveMouse(ScreenPoint point) => _x.Run(x => Move(x, point));

    private static void Move(X11 x, ScreenPoint point)
    {
        var monitor = x.PrimaryMonitor();
        XTestFakeMotionEvent(x.Display, -1, monitor.X + point.X, monitor.Y + point.Y, 0);
        XSync(x.Display, 0);
    }

    public void Click(ScreenPoint point, MouseButton button, int clickCount)
    {
        var number = Button(button);
        _x.Run(x => Move(x, point));
        Thread.Sleep(40);
        for (var i = 0; i < clickCount; i++)
        {
            _x.Run(x =>
            {
                XTestFakeButtonEvent(x.Display, number, 1, 0);
                XTestFakeButtonEvent(x.Display, number, 0, 0);
                XSync(x.Display, 0);
            });
            if (i + 1 < clickCount) Thread.Sleep(60);
        }
    }

    public void Drag(ScreenPoint from, ScreenPoint to)
    {
        _x.Run(x => Move(x, from));
        Thread.Sleep(60);
        _x.Run(x => { XTestFakeButtonEvent(x.Display, 1, 1, 0); XSync(x.Display, 0); });
        const int steps = 12;
        for (var i = 1; i <= steps; i++)
        {
            var p = new ScreenPoint(from.X + (to.X - from.X) * i / steps, from.Y + (to.Y - from.Y) * i / steps);
            _x.Run(x => Move(x, p));
            Thread.Sleep(15);
        }
        _x.Run(x => { XTestFakeButtonEvent(x.Display, 1, 0, 0); XSync(x.Display, 0); });
    }

    public void Scroll(ScreenPoint point, int verticalClicks, int horizontalClicks)
    {
        _x.Run(x => Move(x, point));
        Thread.Sleep(40);
        // Wheel "buttons": 4 up, 5 down, 6 left, 7 right. Positive means up and right, as on Windows.
        Wheel(verticalClicks > 0 ? 4u : 5u, Math.Abs(verticalClicks));
        Wheel(horizontalClicks > 0 ? 7u : 6u, Math.Abs(horizontalClicks));
    }

    private void Wheel(uint button, int clicks)
    {
        for (var i = 0; i < clicks; i++)
            _x.Run(x =>
            {
                XTestFakeButtonEvent(x.Display, button, 1, 0);
                XTestFakeButtonEvent(x.Display, button, 0, 0);
                XSync(x.Display, 0);
            });
    }

    public void PressKeys(IReadOnlyList<VirtualKey> chord) => _x.Run(x =>
    {
        using var keyboard = new Keyboard(x);
        var codes = new List<uint>(chord.Count);
        foreach (var key in chord)
        {
            if (!LinuxKeys.TryGet(key, out var keysym)) throw new ArgumentException($"FlowDesk cannot press {key} on Linux.");
            var (code, _) = keyboard.KeyFor(keysym);
            if (code == 0) throw new ArgumentException($"This keyboard has no {key} key.");
            codes.Add(code);
        }
        foreach (var code in codes) XTestFakeKeyEvent(x.Display, code, 1, 0);
        for (var i = codes.Count - 1; i >= 0; i--) XTestFakeKeyEvent(x.Display, codes[i], 0, 0);
        XSync(x.Display, 0);
    });

    public void TypeText(string text, TimeSpan delayBetweenKeys)
    {
        _x.Run(x =>
        {
            using var keyboard = new Keyboard(x);
            for (var i = 0; i < text.Length; i++)
            {
                int codePoint = text[i];
                if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                    codePoint = char.ConvertToUtf32(text[i], text[++i]);
                if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n') continue; // CRLF types one Enter

                var (code, shift) = keyboard.KeyFor(LinuxKeys.ForCharacter(codePoint));
                if (code == 0) continue;
                var shiftCode = shift ? keyboard.KeyFor(0xffe1).Code : 0u;
                if (shiftCode != 0) XTestFakeKeyEvent(x.Display, shiftCode, 1, 0);
                XTestFakeKeyEvent(x.Display, code, 1, 0);
                XTestFakeKeyEvent(x.Display, code, 0, 0);
                if (shiftCode != 0) XTestFakeKeyEvent(x.Display, shiftCode, 0, 0);
                XSync(x.Display, 0);
                if (delayBetweenKeys > TimeSpan.Zero) Thread.Sleep(delayBetweenKeys);
            }
        });
    }

    private static uint Button(MouseButton button) => button switch
    {
        MouseButton.Right => 3,
        MouseButton.Middle => 2,
        _ => 1,
    };

    /// <summary>
    /// Finds the key that produces a symbol and whether Shift is needed. A symbol the layout lacks (most non-Latin
    /// characters, or one on an AltGr level) is put on a spare key for the moment; disposing restores the spare keys.
    /// </summary>
    private sealed class Keyboard : IDisposable
    {
        private readonly X11 _x;
        private readonly int _min, _max, _perCode;
        private readonly nuint[] _map;
        private readonly Queue<int> _spare = new();
        private readonly Dictionary<uint, int> _borrowed = [];

        public Keyboard(X11 x)
        {
            _x = x;
            XDisplayKeycodes(x.Display, out _min, out _max);
            var data = XGetKeyboardMapping(x.Display, (byte)_min, _max - _min + 1, out _perCode);
            _map = new nuint[(_max - _min + 1) * _perCode];
            if (data != IntPtr.Zero)
            {
                for (var i = 0; i < _map.Length; i++) _map[i] = (nuint)Marshal.ReadIntPtr(data, i * IntPtr.Size);
                XFree(data);
            }
            // Spare keys: key codes with no symbol at all. Use the highest first, away from real keys.
            for (var code = _max; code >= _min; code--)
                if (Enumerable.Range(0, _perCode).All(level => _map[(code - _min) * _perCode + level] == 0)) _spare.Enqueue(code);
        }

        public (uint Code, bool Shift) KeyFor(uint keysym)
        {
            if (_borrowed.TryGetValue(keysym, out var borrowed)) return ((uint)borrowed, false);
            for (var level = 0; level < Math.Min(2, _perCode); level++)
                for (var code = _min; code <= _max; code++)
                    if (_map[(code - _min) * _perCode + level] == keysym) return ((uint)code, level == 1);

            if (_spare.Count == 0) return (0, false);
            var spare = _spare.Dequeue();
            var symbols = new nuint[_perCode];
            symbols[0] = keysym;
            if (_perCode > 1) symbols[1] = keysym;
            XChangeKeyboardMapping(_x.Display, spare, _perCode, symbols, 1);
            XSync(_x.Display, 0);
            Thread.Sleep(25); // applications reload the keyboard map when the server tells them it changed
            _borrowed[keysym] = spare;
            return ((uint)spare, false);
        }

        public void Dispose()
        {
            if (_borrowed.Count == 0) return;
            Thread.Sleep(25); // let the last key arrive before its symbol goes away
            foreach (var code in _borrowed.Values)
                XChangeKeyboardMapping(_x.Display, code, _perCode, new nuint[_perCode], 1);
            XSync(_x.Display, 0);
        }
    }
}
