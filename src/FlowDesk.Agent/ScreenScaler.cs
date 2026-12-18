namespace FlowDesk.Agent;

/// <summary>
/// Screenshots are shrunk before they go to the model (smaller images are cheaper, and models
/// locate UI elements more accurately at around 1280x800). The model answers in screenshot
/// coordinates; this maps them back to physical pixels.
/// </summary>
/// <remarks>
/// On a computer with several displays the screenshot shows one of them: <see cref="Origin"/> is its top-left in the
/// computer's coordinates, and <see cref="Show"/> moves to another.
/// </remarks>
public sealed class ScreenScaler
{
    private readonly int _maxWidth, _maxHeight;

    public ScreenScaler(ScreenSize physical, int maxWidth, int maxHeight, ScreenPoint origin = default)
    {
        _maxWidth = maxWidth;
        _maxHeight = maxHeight;
        Show(physical, origin);
    }

    /// <summary>Shows another display (or the same one at another size): its size in physical pixels, and its top-left.</summary>
    public void Show(ScreenSize physical, ScreenPoint origin = default)
    {
        if (physical.Width <= 0 || physical.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(physical), "Screen size must be positive.");

        Physical = physical;
        Origin = origin;
        var factor = Math.Min(1.0, Math.Min(_maxWidth / (double)physical.Width, _maxHeight / (double)physical.Height));
        Scaled = new ScreenSize(
            Math.Max(1, (int)Math.Round(physical.Width * factor)),
            Math.Max(1, (int)Math.Round(physical.Height * factor)));
    }

    /// <summary>The size of the display the screenshot shows, in physical pixels.</summary>
    public ScreenSize Physical { get; private set; }

    /// <summary>Where that display's top-left is in the computer's coordinates; (0, 0) for the primary display.</summary>
    public ScreenPoint Origin { get; private set; }

    /// <summary>The size of the image the model sees.</summary>
    public ScreenSize Scaled { get; private set; }

    public bool IsInScaledBounds(int x, int y) => x >= 0 && y >= 0 && x < Scaled.Width && y < Scaled.Height;

    /// <summary>A point of the screenshot in the computer's coordinates, where the mouse goes.</summary>
    public ScreenPoint ToPhysical(int x, int y)
    {
        var px = (int)Math.Round(x * (Physical.Width / (double)Scaled.Width));
        var py = (int)Math.Round(y * (Physical.Height / (double)Scaled.Height));
        return new ScreenPoint(Origin.X + Math.Clamp(px, 0, Physical.Width - 1), Origin.Y + Math.Clamp(py, 0, Physical.Height - 1));
    }

    /// <summary>
    /// An area given in screenshot coordinates, in the pixels of the full-size screenshot (to cut it out), clipped to
    /// the screen. Null when nothing of it is on the screen.
    /// </summary>
    public ScreenRect? ToPhysical(int x, int y, int width, int height)
    {
        var fx = Physical.Width / (double)Scaled.Width;
        var fy = Physical.Height / (double)Scaled.Height;
        var left = Math.Clamp((int)Math.Floor(x * fx), 0, Physical.Width);
        var top = Math.Clamp((int)Math.Floor(y * fy), 0, Physical.Height);
        var right = Math.Clamp((int)Math.Ceiling((x + (double)width) * fx), 0, Physical.Width);
        var bottom = Math.Clamp((int)Math.Ceiling((y + (double)height) * fy), 0, Physical.Height);
        return right > left && bottom > top ? new ScreenRect(left, top, right - left, bottom - top) : null;
    }

    /// <summary>A point in the computer's coordinates (a control's place, the mouse), in screenshot coordinates.</summary>
    public ScreenPoint ToScaled(ScreenPoint physical) => ImageToScaled(new ScreenPoint(physical.X - Origin.X, physical.Y - Origin.Y));

    /// <summary>A pixel of the screenshot (an image FlowDesk took), in the model's screenshot coordinates.</summary>
    public ScreenPoint ImageToScaled(ScreenPoint image) => new(
        (int)Math.Round(image.X * (Scaled.Width / (double)Physical.Width)),
        (int)Math.Round(image.Y * (Scaled.Height / (double)Physical.Height)));
}
