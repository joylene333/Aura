using SkiaSharp;

namespace Aura.Agent;

public static class ImageEncoder
{
    /// <summary>Resizes a BGRA screenshot to <paramref name="target"/> and encodes it as PNG.</summary>
    public static byte[] ToPng(RawScreenshot shot, ScreenSize target)
    {
        var info = new SKImageInfo(shot.Size.Width, shot.Size.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var source = new SKBitmap(info);
        System.Runtime.InteropServices.Marshal.Copy(shot.Bgra, 0, source.GetPixels(), Math.Min(shot.Bgra.Length, info.BytesSize));

        using var resized = target == shot.Size
            ? source.Copy()
            : source.Resize(new SKImageInfo(target.Width, target.Height, SKColorType.Bgra8888, SKAlphaType.Opaque),
                            new SKSamplingOptions(SKCubicResampler.Mitchell));

        using var image = SKImage.FromBitmap(resized);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }
}
