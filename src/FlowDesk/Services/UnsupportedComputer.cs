using FlowDesk.Agent;

namespace FlowDesk.Services;

/// <summary>Stand-in on macOS/Linux so the UI can be developed there; tasks fail with a clear message.</summary>
internal sealed class UnsupportedComputer : IComputer
{
    private static PlatformNotSupportedException Error() =>
        new("FlowDesk can only control Windows computers. Run it on the machine where the legacy app is installed.");

    public ScreenSize GetScreenSize() => throw Error();
    public RawScreenshot CaptureScreen() => throw Error();
    public ScreenPoint GetCursorPosition() => new(0, 0);
    public void MoveMouse(ScreenPoint point) => throw Error();
    public void Click(ScreenPoint point, MouseButton button, int clickCount) => throw Error();
    public void Drag(ScreenPoint from, ScreenPoint to) => throw Error();
    public void Scroll(ScreenPoint point, int verticalClicks, int horizontalClicks) => throw Error();
    public void PressKeys(IReadOnlyList<VirtualKey> chord) => throw Error();
    public void TypeText(string text, TimeSpan delayBetweenKeys) => throw Error();
}
