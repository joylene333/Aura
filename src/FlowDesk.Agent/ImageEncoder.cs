using SkiaSharp;

namespace FlowDesk.Agent;

public static class ImageEncoder
{
    /// <summary>Resizes a BGRA screenshot to <paramref name="target"/> and encodes it as PNG.</summary>
    public static byte[] ToPng(RawScreenshot shot, ScreenSize target) => Encode(shot, target, SKEncodedImageFormat.Png, 100);

    /// <summary>Resizes, then lets <paramref name="draw"/> draw on the resized picture (in its pixels), and encodes it as PNG.</summary>
    public static byte[] ToPng(RawScreenshot shot, ScreenSize target, Action<SKCanvas>? draw) =>
        Encode(shot, target, SKEncodedImageFormat.Png, 100, draw);

    /// <summary>Resizes and encodes as JPEG: much smaller, for showing people rather than the model.</summary>
    public static byte[] ToJpeg(RawScreenshot shot, ScreenSize target, int quality = 70) =>
        Encode(shot, target, SKEncodedImageFormat.Jpeg, Math.Clamp(quality, 1, 100));

    /// <summary>
    /// A part of a screenshot, at full resolution. The area is clipped to the screenshot; an area outside it gives
    /// a 1x1 image.
    /// </summary>
    public static RawScreenshot Crop(RawScreenshot shot, ScreenRect area)
    {
        var left = Math.Clamp(area.Left, 0, shot.Size.Width);
        var top = Math.Clamp(area.Top, 0, shot.Size.Height);
        var right = Math.Clamp(area.Left + area.Width, left, shot.Size.Width);
        var bottom = Math.Clamp(area.Top + area.Height, top, shot.Size.Height);
        var (width, height) = (right - left, bottom - top);
        if (width <= 0 || height <= 0) return new RawScreenshot(new ScreenSize(1, 1), new byte[4]);

        var pixels = new byte[width * height * 4];
        var sourceStride = shot.Size.Width * 4;
        for (var row = 0; row < height; row++)
        {
            var from = (top + row) * sourceStride + left * 4;
            var count = Math.Min(width * 4, Math.Max(0, shot.Bgra.Length - from));
            if (count > 0) Buffer.BlockCopy(shot.Bgra, from, pixels, row * width * 4, count);
        }
        return new RawScreenshot(new ScreenSize(width, height), pixels);
    }

    /// <summary>The picture with its colours turned around (light for dark), for reading light text on a dark background.</summary>
    public static RawScreenshot Invert(RawScreenshot shot)
    {
        var pixels = new byte[shot.Bgra.Length];
        for (var i = 0; i + 3 < pixels.Length; i += 4)
        {
            pixels[i] = (byte)(255 - shot.Bgra[i]);
            pixels[i + 1] = (byte)(255 - shot.Bgra[i + 1]);
            pixels[i + 2] = (byte)(255 - shot.Bgra[i + 2]);
            pixels[i + 3] = shot.Bgra[i + 3];
        }
        return new RawScreenshot(shot.Size, pixels);
    }

    private static byte[] Encode(RawScreenshot shot, ScreenSize target, SKEncodedImageFormat format, int quality, Action<SKCanvas>? draw = null)
    {
        var info = new SKImageInfo(shot.Size.Width, shot.Size.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var source = new SKBitmap(info);
        System.Runtime.InteropServices.Marshal.Copy(shot.Bgra, 0, source.GetPixels(), Math.Min(shot.Bgra.Length, info.BytesSize));

        using var resized = target == shot.Size
            ? source.Copy()
            : source.Resize(new SKImageInfo(target.Width, target.Height, SKColorType.Bgra8888, SKAlphaType.Opaque),
                            new SKSamplingOptions(SKCubicResampler.Mitchell));

        if (draw is not null)
        {
            using var canvas = new SKCanvas(resized);
            draw(canvas);
            canvas.Flush();
        }

        using var image = SKImage.FromBitmap(resized);
        using var data = image.Encode(format, quality);
        return data.ToArray();
    }
}
