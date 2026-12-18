namespace FlowDesk.Agent;

/// <summary>
/// The computer as one task sees it: the screen is one display at a time (the primary one to begin with), while the mouse
/// and keyboard work in the computer's coordinates across all of them. <see cref="Show"/> moves to another display.
/// </summary>
internal sealed class DisplayView(IComputer inner) : IComputer
{
    private DisplayInfo? _current;

    /// <summary>The display the screen shows.</summary>
    public DisplayInfo Current => _current ??= Primary(GetDisplays());

    /// <summary>The computer's displays, as read when the task started (or the last time they were read).</summary>
    public IReadOnlyList<DisplayInfo> Displays { get; private set; } = [];

    /// <summary>Reads the displays again and shows the primary one, for a new task.</summary>
    public IReadOnlyList<DisplayInfo> Reset()
    {
        Displays = inner.GetDisplays();
        _current = Primary(Displays);
        return Displays;
    }

    public void Show(DisplayInfo display) => _current = display;

    /// <summary>The display a point is on, or null when it is on none of them.</summary>
    public DisplayInfo? At(ScreenPoint point) => Displays.FirstOrDefault(d => d.Contains(point));

    private static DisplayInfo Primary(IReadOnlyList<DisplayInfo> displays) =>
        displays.FirstOrDefault(d => d.Primary) ?? displays.FirstOrDefault() ?? throw new InvalidOperationException("The computer reports no display.");

    public ScreenSize GetScreenSize() => _current is { Primary: false } other ? new ScreenSize(other.Bounds.Width, other.Bounds.Height) : inner.GetScreenSize();
    public RawScreenshot CaptureScreen() => _current is { Primary: false } other ? inner.CaptureDisplay(other) : inner.CaptureScreen();
    public ScreenPoint GetCursorPosition() => inner.GetCursorPosition();
    public void MoveMouse(ScreenPoint point) => inner.MoveMouse(point);
    public void Click(ScreenPoint point, MouseButton button, int clickCount) => inner.Click(point, button, clickCount);
    public void Drag(ScreenPoint from, ScreenPoint to) => inner.Drag(from, to);
    public void Scroll(ScreenPoint point, int verticalClicks, int horizontalClicks) => inner.Scroll(point, verticalClicks, horizontalClicks);
    public void PressKeys(IReadOnlyList<VirtualKey> chord) => inner.PressKeys(chord);
    public void TypeText(string text, TimeSpan delayBetweenKeys) => inner.TypeText(text, delayBetweenKeys);
    public IReadOnlyList<DisplayInfo> GetDisplays() => inner.GetDisplays();
    public RawScreenshot CaptureDisplay(DisplayInfo display) => inner.CaptureDisplay(display);
}
