namespace FlowDesk.Agent.Tests;

/// <summary>
/// The model works in screenshot pixels, and FlowDesk shrinks a screen larger than its screenshot size. A desktop test
/// that finds a place in real screen pixels, and scripts the model's answer with it, converts it here first, so it
/// passes on a screen of any size.
/// </summary>
internal static class ScreenshotPixels
{
    private static double Factor(ScreenSize screen, ComputerUseOptions options)
    {
        var scaled = new ScreenScaler(screen, options.MaxScreenshotWidth, options.MaxScreenshotHeight).Scaled;
        return scaled.Width / (double)screen.Width;
    }

    /// <summary>A length in real screen pixels, in screenshot pixels.</summary>
    public static int Length(ScreenSize screen, int pixels, ComputerUseOptions? options = null) =>
        (int)Math.Round(pixels * Factor(screen, options ?? new ComputerUseOptions()));

    /// <summary>A point in real screen pixels, in screenshot pixels.</summary>
    public static (int X, int Y) Point(ScreenSize screen, int x, int y, ComputerUseOptions? options = null) =>
        (Length(screen, x, options), Length(screen, y, options));

    /// <summary>An area in real screen pixels, in screenshot pixels.</summary>
    public static ScreenRect Area(ScreenSize screen, ScreenRect area, ComputerUseOptions? options = null)
    {
        var (left, top) = Point(screen, area.Left, area.Top, options);
        var (right, bottom) = Point(screen, area.Left + area.Width, area.Top + area.Height, options);
        return new ScreenRect(left, top, right - left, bottom - top);
    }
}
