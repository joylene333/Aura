using System.Reflection;

namespace FlowDesk.Agent;

public readonly record struct ScreenPoint(int X, int Y);

public readonly record struct ScreenSize(int Width, int Height);

[Obfuscation(Exclude = true, ApplyToMembers = true)]
public enum MouseButton { Left, Right, Middle }

/// <summary>A raw screen grab: 32-bit BGRA pixels, top-down rows, no padding.</summary>
public sealed record RawScreenshot(ScreenSize Size, byte[] Bgra);

/// <summary>
/// A display (monitor) of the computer. <paramref name="Bounds"/> are in the computer's coordinates: physical pixels with
/// (0, 0) at the primary display's top-left, so a display left of or above it has negative ones.
/// </summary>
public sealed record DisplayInfo(int Number, ScreenRect Bounds, bool Primary)
{
    public bool Contains(ScreenPoint point) =>
        point.X >= Bounds.Left && point.Y >= Bounds.Top && point.X < Bounds.Left + Bounds.Width && point.Y < Bounds.Top + Bounds.Height;
}

public static class DisplayList
{
    /// <summary>Numbers displays: the primary one is 1, the others follow from left to right, then top to bottom.</summary>
    public static IReadOnlyList<DisplayInfo> Number(IEnumerable<(ScreenRect Bounds, bool Primary)> displays)
    {
        var found = displays.Where(d => !d.Bounds.IsEmpty).DistinctBy(d => d.Bounds).ToList();
        if (found.Count > 0 && !found.Any(d => d.Primary))
        {
            // The one at (0, 0) is the primary display when none is marked.
            var origin = found.FindIndex(d => d.Bounds.Left == 0 && d.Bounds.Top == 0);
            found[origin >= 0 ? origin : 0] = (found[origin >= 0 ? origin : 0].Bounds, true);
        }
        return found.OrderByDescending(d => d.Primary).ThenBy(d => d.Bounds.Left).ThenBy(d => d.Bounds.Top)
            .Select((d, i) => new DisplayInfo(i + 1, d.Bounds, i == 0)).ToList();
    }
}

/// <summary>
/// The machine FlowDesk controls. Coordinates are physical screen pixels with (0, 0) at the primary monitor's top-left;
/// other monitors are at their place around it (see <see cref="GetDisplays"/>).
/// <see cref="Windows.WindowsComputer"/> is the real implementation; tests use a fake.
/// </summary>
public interface IComputer
{
    ScreenSize GetScreenSize();
    RawScreenshot CaptureScreen();
    ScreenPoint GetCursorPosition();

    void MoveMouse(ScreenPoint point);
    void Click(ScreenPoint point, MouseButton button, int clickCount);
    void Drag(ScreenPoint from, ScreenPoint to);
    void Scroll(ScreenPoint point, int verticalClicks, int horizontalClicks);

    /// <summary>Presses a key chord such as Ctrl+S: modifiers down, key down/up, modifiers up.</summary>
    void PressKeys(IReadOnlyList<VirtualKey> chord);

    /// <summary>Types text as Unicode keystrokes. Newlines become Enter and tabs become Tab.</summary>
    void TypeText(string text, TimeSpan delayBetweenKeys);

    /// <summary>The displays, the primary one first. A computer that cannot tell has only the primary one.</summary>
    IReadOnlyList<DisplayInfo> GetDisplays()
    {
        var size = GetScreenSize();
        return [new DisplayInfo(1, new ScreenRect(0, 0, size.Width, size.Height), true)];
    }

    /// <summary>A screenshot of one display, at its size in the computer's coordinates.</summary>
    RawScreenshot CaptureDisplay(DisplayInfo display) => CaptureScreen();
}
