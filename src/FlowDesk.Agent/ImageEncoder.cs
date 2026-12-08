using SkiaSharp;

namespace FlowDesk.Agent;

public static class ImageEncoder
{
    /// <summary>Resizes a BGRA screenshot to <paramref name="target"/> and encodes it as PNG.</summary>
    public static byte[] ToPng(RawScreenshot shot, ScreenSize target) => Encode(shot, target, SKEncodedImageFormat.Png, 100);

    /// <summary>Resizes and encodes as JPEG: much smaller, for showing people rather than the model.</summary>
    public static byte[] ToJpeg(RawScreenshot shot, ScreenSize target, int quality = 70) =>
        Encode(shot, target, SKEncodedImageFormat.Jpeg, Math.Clamp(quality, 1, 100));

    private static byte[] Encode(RawScreenshot shot, ScreenSize target, SKEncodedImageFormat format, int quality)
    {
        var info = new SKImageInfo(shot.Size.Width, shot.Size.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var source = new SKBitmap(info);
        System.Runtime.InteropServices.Marshal.Copy(shot.Bgra, 0, source.GetPixels(), Math.Min(shot.Bgra.Length, info.BytesSize));

        using var resized = target == shot.Size
            ? source.Copy()
            : source.Resize(new SKImageInfo(target.Width, target.Height, SKColorType.Bgra8888, SKAlphaType.Opaque),
                            new SKSamplingOptions(SKCubicResampler.Mitchell));

        using var image = SKImage.FromBitmap(resized);
        using var data = image.Encode(format, quality);
        return data.ToArray();
    }
}
