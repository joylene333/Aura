using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using SkiaSharp;
using static FlowDesk.Agent.MacOS.MacNative;

namespace FlowDesk.Agent.MacOS;

/// <summary>
/// Controls the main display of a Mac. Screenshots come from the system's <c>screencapture</c> tool, at the
/// display's full (Retina) resolution; mouse and keyboard input is posted as Core Graphics events.
/// </summary>
/// <remarks>
/// Like <see cref="IComputer"/> asks, coordinates are physical pixels of the main display. macOS places
/// input in points (on a Retina display one point is two pixels), so input is divided by the display's
/// scale before it is posted. Needs the Screen Recording and Accessibility permissions
/// (<see cref="MacPermissions"/>).
/// </remarks>
[SupportedOSPlatform("macos")]
public sealed class MacComputer : IComputer
{
    private const string ScreenCaptureTool = "/usr/sbin/screencapture";
    private static readonly TimeSpan CaptureTimeout = TimeSpan.FromSeconds(10);

    public ScreenSize GetScreenSize() => DisplayPixels();

    /// <summary>The main display's size in pixels.</summary>
    internal static ScreenSize DisplayPixels()
    {
        var display = CGMainDisplayID();
        var mode = CGDisplayCopyDisplayMode(display);
        if (mode == IntPtr.Zero)
        {
            var bounds = CGDisplayBounds(display);
            return new ScreenSize((int)bounds.Size.Width, (int)bounds.Size.Height);
        }
        try { return new ScreenSize((int)CGDisplayModeGetPixelWidth(mode), (int)CGDisplayModeGetPixelHeight(mode)); }
        finally { CGDisplayModeRelease(mode); }
    }

    /// <summary>Pixels per point of the main display: 2 on most Retina displays, 1 otherwise.</summary>
    internal static double DisplayScale()
    {
        var points = CGDisplayBounds(CGMainDisplayID()).Size.Width;
        return points > 0 ? DisplayPixels().Width / points : 1;
    }

    // -x: no shutter sound, -m: the main display only, -t png: lossless. The cursor is left out, as on Windows.
    public RawScreenshot CaptureScreen() => Shoot(["-x", "-m"], GetScreenSize());

    /// <summary>
    /// Another display: its part of the desktop (-R, in points), made the size it has in FlowDesk's coordinates (points times
    /// the main display's scale), so every display is measured alike.
    /// </summary>
    public RawScreenshot CaptureDisplay(DisplayInfo display)
    {
        if (display.Primary) return CaptureScreen();
        var scale = DisplayScale();
        var region = string.Join(",", new[] { display.Bounds.Left, display.Bounds.Top, display.Bounds.Width, display.Bounds.Height }
            .Select(v => Math.Round(v / scale).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        return Shoot(["-x", "-R", region], new ScreenSize(display.Bounds.Width, display.Bounds.Height));
    }

    /// <summary>Every active display, in global points times the main display's scale, as every other coordinate.</summary>
    public IReadOnlyList<DisplayInfo> GetDisplays()
    {
        var ids = new uint[16];
        if (CGGetActiveDisplayList((uint)ids.Length, ids, out var count) != 0 || count == 0)
        {
            var size = GetScreenSize();
            return [new DisplayInfo(1, new ScreenRect(0, 0, size.Width, size.Height), true)];
        }
        var scale = DisplayScale();
        var main = CGMainDisplayID();
        int Px(double points) => (int)Math.Round(points * scale);
        return DisplayList.Number(ids.Take((int)count).Select(id =>
        {
            var b = CGDisplayBounds(id);
            return (new ScreenRect(Px(b.Origin.X), Px(b.Origin.Y), Px(b.Size.Width), Px(b.Size.Height)), id == main);
        }));
    }

    private static RawScreenshot Shoot(string[] options, ScreenSize size)
    {
        MacPermissions.EnsureScreenRecording();
        var file = Path.Combine(Path.GetTempPath(), $"flowdesk-screen-{Guid.NewGuid():N}.png");
        try
        {
            var start = new ProcessStartInfo(ScreenCaptureTool) { UseShellExecute = false, RedirectStandardError = true };
            foreach (var arg in options.Concat(["-t", "png", file])) start.ArgumentList.Add(arg);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the screen capture.");
            if (!process.WaitForExit(CaptureTimeout))
            {
                try { process.Kill(); } catch (InvalidOperationException) { }
                throw new TimeoutException("The screen capture took too long.");
            }
            if (process.ExitCode != 0 || !File.Exists(file))
                throw new InvalidOperationException($"The screen capture failed: {process.StandardError.ReadToEnd().Trim()}");

            using var decoded = SKBitmap.Decode(file) ?? throw new InvalidOperationException("Could not read the screen capture.");
            return ToBgra(decoded, size);
        }
        finally
        {
            try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>The capture as BGRA pixels at the display's pixel size (the size every coordinate uses).</summary>
    private static RawScreenshot ToBgra(SKBitmap image, ScreenSize size)
    {
        if (size.Width <= 0 || size.Height <= 0) size = new ScreenSize(image.Width, image.Height);
        var info = new SKImageInfo(size.Width, size.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var target = new SKBitmap(info);
        using (var canvas = new SKCanvas(target))
        using (var source = SKImage.FromBitmap(image))
        {
            canvas.DrawImage(source, new SKRect(0, 0, size.Width, size.Height), new SKSamplingOptions(SKCubicResampler.Mitchell));
        }
        var pixels = new byte[size.Width * size.Height * 4];
        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            using var pixmap = target.PeekPixels();
            pixmap.ReadPixels(info, handle.AddrOfPinnedObject(), size.Width * 4, 0, 0);
        }
        finally { handle.Free(); }
        return new RawScreenshot(size, pixels);
    }

    public ScreenPoint GetCursorPosition()
    {
        var evt = CGEventCreate(IntPtr.Zero);
        if (evt == IntPtr.Zero) return new ScreenPoint(0, 0);
        try
        {
            var p = CGEventGetLocation(evt);
            var scale = DisplayScale();
            return new ScreenPoint((int)Math.Round(p.X * scale), (int)Math.Round(p.Y * scale));
        }
        finally { CFRelease(evt); }
    }

    private CGPoint ToPoints(ScreenPoint point)
    {
        var scale = DisplayScale();
        return new CGPoint(point.X / scale, point.Y / scale);
    }

    public void MoveMouse(ScreenPoint point)
    {
        MacPermissions.EnsureAccessibility();
        PostMouse(MouseMoved, ToPoints(point), ButtonLeft);
    }

    public void Click(ScreenPoint point, MouseButton button, int clickCount)
    {
        MacPermissions.EnsureAccessibility();
        var at = ToPoints(point);
        var (down, up, code) = button switch
        {
            MouseButton.Right => (RightMouseDown, RightMouseUp, ButtonRight),
            MouseButton.Middle => (OtherMouseDown, OtherMouseUp, ButtonCenter),
            _ => (LeftMouseDown, LeftMouseUp, ButtonLeft),
        };
        PostMouse(MouseMoved, at, ButtonLeft);
        Thread.Sleep(40);
        for (var i = 1; i <= clickCount; i++)
        {
            // macOS counts a double-click from the click state on the events, not from their timing.
            PostMouse(down, at, code, clickState: i);
            PostMouse(up, at, code, clickState: i);
            if (i < clickCount) Thread.Sleep(60);
        }
    }

    public void Drag(ScreenPoint from, ScreenPoint to)
    {
        MacPermissions.EnsureAccessibility();
        PostMouse(MouseMoved, ToPoints(from), ButtonLeft);
        Thread.Sleep(60);
        PostMouse(LeftMouseDown, ToPoints(from), ButtonLeft, clickState: 1);
        const int steps = 15;
        for (var i = 1; i <= steps; i++)
        {
            var p = new ScreenPoint(from.X + (to.X - from.X) * i / steps, from.Y + (to.Y - from.Y) * i / steps);
            PostMouse(LeftMouseDragged, ToPoints(p), ButtonLeft);
            Thread.Sleep(15);
        }
        PostMouse(LeftMouseUp, ToPoints(to), ButtonLeft, clickState: 1);
    }

    public void Scroll(ScreenPoint point, int verticalClicks, int horizontalClicks)
    {
        MacPermissions.EnsureAccessibility();
        PostMouse(MouseMoved, ToPoints(point), ButtonLeft);
        Thread.Sleep(40);
        // As on Windows, a positive count scrolls up (or left for horizontal: positive wheel 2 is left on macOS,
        // right on Windows, so it is negated). One click = three lines, about one Windows wheel notch.
        var evt = CGEventCreateScrollWheelEvent2(IntPtr.Zero, ScrollUnitLine, 2, verticalClicks * 3, -horizontalClicks * 3, 0);
        Post(evt);
    }

    public void PressKeys(IReadOnlyList<VirtualKey> chord)
    {
        MacPermissions.EnsureAccessibility();
        if (!MacKeyCodes.TryMap(chord, out var codes, out var error)) throw new InvalidOperationException(error);

        // Modifiers go down first and their flags ride on every later event, as a person holding them would.
        ulong flags = 0;
        for (var i = 0; i < chord.Count; i++)
        {
            flags |= MacKeyCodes.FlagOf(chord[i]);
            PostKey(codes[i], keyDown: true, flags);
        }
        for (var i = chord.Count - 1; i >= 0; i--)
        {
            PostKey(codes[i], keyDown: false, flags);
            flags &= ~MacKeyCodes.FlagOf(chord[i]);
        }
    }

    public void TypeText(string text, TimeSpan delayBetweenKeys)
    {
        MacPermissions.EnsureAccessibility();
        var normalized = text.ReplaceLineEndings("\n");
        for (var i = 0; i < normalized.Length; i++)
        {
            var ch = normalized[i];
            switch (ch)
            {
                case '\n': PressKeys([VirtualKey.Enter]); break;
                case '\t': PressKeys([VirtualKey.Tab]); break;
                default:
                    // A character outside the basic plane (an emoji) is two UTF-16 units, sent together.
                    var units = char.IsHighSurrogate(ch) && i + 1 < normalized.Length ? new[] { ch, normalized[++i] } : new[] { ch };
                    PostUnicode(units);
                    break;
            }
            if (delayBetweenKeys > TimeSpan.Zero) Thread.Sleep(delayBetweenKeys);
        }
    }

    private static void PostMouse(int type, CGPoint at, int button, int clickState = 0)
    {
        var evt = CGEventCreateMouseEvent(IntPtr.Zero, type, at, button);
        if (evt != IntPtr.Zero && clickState > 0) CGEventSetIntegerValueField(evt, MouseEventClickState, clickState);
        Post(evt);
    }

    private static void PostKey(ushort code, bool keyDown, ulong flags)
    {
        var evt = CGEventCreateKeyboardEvent(IntPtr.Zero, code, keyDown);
        if (evt != IntPtr.Zero) CGEventSetFlags(evt, flags);
        Post(evt);
    }

    /// <summary>Types characters whatever the keyboard layout: the event carries the text, not a key position.</summary>
    private static void PostUnicode(char[] units)
    {
        foreach (var down in new[] { true, false })
        {
            var evt = CGEventCreateKeyboardEvent(IntPtr.Zero, 0, down);
            if (evt != IntPtr.Zero)
            {
                CGEventSetFlags(evt, 0); // a held Shift or Command must not change or swallow the text
                CGEventKeyboardSetUnicodeString(evt, (nuint)units.Length, units);
            }
            Post(evt);
        }
    }

    private static void Post(IntPtr evt)
    {
        if (evt == IntPtr.Zero) throw new InvalidOperationException("macOS could not create the input event.");
        try { CGEventPost(HidEventTap, evt); }
        finally { CFRelease(evt); }
    }
}
