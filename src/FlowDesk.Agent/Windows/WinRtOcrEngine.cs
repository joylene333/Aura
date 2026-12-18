#if WINDOWS
using System.Runtime.InteropServices.WindowsRuntime;
using System.Runtime.Versioning;
using FlowDesk.Agent.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace FlowDesk.Agent.Windows;

/// <summary>
/// Windows' own OCR (Windows.Media.Ocr, Windows 10 and 11), called from inside FlowDesk: nothing to install, and no
/// PowerShell, which company policy often blocks. It reads in the languages of the user's Windows profile.
/// </summary>
[SupportedOSPlatform("windows10.0.19041.0")]
public sealed class WinRtOcrEngine(ILogger? logger = null) : ITextEngine
{
    private readonly ILogger _log = logger ?? NullLogger.Instance;
    private readonly Lazy<OcrEngine?> _engine = new(() => OcrEngine.TryCreateFromUserProfileLanguages());

    public string? Problem => null;

    public int MaxSide => (int)Math.Min(OcrEngine.MaxImageDimension, 4000);

    public async Task<IReadOnlyList<TextLine>> RecognizeAsync(string pngPath, CancellationToken cancellationToken)
    {
        var engine = _engine.Value ?? throw new InvalidOperationException(
            "No OCR language is installed in Windows for this user: add one in Settings, Time & language, Language & region.");

        using var decoded = SKBitmap.Decode(pngPath) ?? throw new InvalidOperationException("The screenshot could not be read for OCR.");
        using var bgra = decoded.ColorType == SKColorType.Bgra8888 ? null : decoded.Copy(SKColorType.Bgra8888);
        var pixels = (bgra ?? decoded).Bytes;
        using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(pixels.AsBuffer(), BitmapPixelFormat.Bgra8, decoded.Width, decoded.Height,
            BitmapAlphaMode.Premultiplied);
        var result = await engine.RecognizeAsync(bitmap).AsTask(cancellationToken);

        var lines = new List<TextLine>();
        foreach (var line in result.Lines)
        {
            var words = line.Words.Select(w => new TextWord(w.Text,
                new ScreenRect((int)Math.Round(w.BoundingRect.X), (int)Math.Round(w.BoundingRect.Y),
                    Math.Max(1, (int)Math.Round(w.BoundingRect.Width)), Math.Max(1, (int)Math.Round(w.BoundingRect.Height))))).ToList();
            if (words.Count == 0) continue;
            lines.Add(new TextLine(line.Text, ScreenTextReader.Union(words.Select(w => w.Bounds)), words));
        }
        _log.LogDebug("Windows OCR read {Lines} lines", lines.Count);
        return lines;
    }
}
#endif
