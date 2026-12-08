namespace FlowDesk.Agent;

/// <summary>
/// Screenshots are shrunk before they go to the model (smaller images are cheaper, and models
/// locate UI elements more accurately at around 1280x800). The model answers in screenshot
/// coordinates; this maps them back to physical pixels.
/// </summary>
public sealed class ScreenScaler
{
    public ScreenScaler(ScreenSize physical, int maxWidth, int maxHeight)
    {
        if (physical.Width <= 0 || physical.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(physical), "Screen size must be positive.");

        Physical = physical;
        var factor = Math.Min(1.0, Math.Min(maxWidth / (double)physical.Width, maxHeight / (double)physical.Height));
        Scaled = new ScreenSize(
            Math.Max(1, (int)Math.Round(physical.Width * factor)),
            Math.Max(1, (int)Math.Round(physical.Height * factor)));
    }

    public ScreenSize Physical { get; }

    /// <summary>The size of the image the model sees.</summary>
    public ScreenSize Scaled { get; }

    public bool IsInScaledBounds(int x, int y) => x >= 0 && y >= 0 && x < Scaled.Width && y < Scaled.Height;

    public ScreenPoint ToPhysical(int x, int y)
    {
        var px = (int)Math.Round(x * (Physical.Width / (double)Scaled.Width));
        var py = (int)Math.Round(y * (Physical.Height / (double)Scaled.Height));
        return new ScreenPoint(Math.Clamp(px, 0, Physical.Width - 1), Math.Clamp(py, 0, Physical.Height - 1));
    }

    public ScreenPoint ToScaled(ScreenPoint physical) => new(
        (int)Math.Round(physical.X * (Scaled.Width / (double)Physical.Width)),
        (int)Math.Round(physical.Y * (Scaled.Height / (double)Physical.Height)));
}
