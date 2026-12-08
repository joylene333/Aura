namespace FlowDesk.Agent;

public readonly record struct ScreenPoint(int X, int Y);

public readonly record struct ScreenSize(int Width, int Height);

public enum MouseButton { Left, Right, Middle }

/// <summary>A raw screen grab: 32-bit BGRA pixels, top-down rows, no padding.</summary>
public sealed record RawScreenshot(ScreenSize Size, byte[] Bgra);

/// <summary>
/// The machine FlowDesk controls. Coordinates are physical screen pixels of the primary monitor.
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
}
