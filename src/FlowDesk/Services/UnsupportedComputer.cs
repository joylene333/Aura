using FlowDesk.Agent;

namespace FlowDesk.Services;

/// <summary>Stand-in on macOS/Linux so the UI can be developed there; tasks fail with a clear message.</summary>
/// <param name="reason">Why this computer cannot be controlled, when known (for example a Linux Wayland session).</param>
internal sealed class UnsupportedComputer(string? reason = null) : IComputer
{
    private PlatformNotSupportedException Error() =>
        new(reason ?? "FlowDesk can control Windows, Mac and Linux (X11) computers only. Run it on the machine where the application is installed.");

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
