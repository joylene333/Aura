using System.Reflection;
using SkiaSharp;

namespace FlowDesk.Agent;

[Obfuscation(Exclude = true, ApplyToMembers = true)]
public enum OverlayColor { Green, Blue }

/// <summary>
/// Draws the overlay: a coloured border around the screen and a tab at the top centre saying that
/// FlowDesk is in control. Everything else stays fully transparent.
/// </summary>
public static class OverlayRenderer
{
    public static SKColor BorderColor(OverlayMode mode, OverlayColor color) => mode switch
    {
        OverlayMode.WaitingForUser => new SKColor(0xF5, 0x9E, 0x0B), // amber: paused, the PC is yours
        _ when color == OverlayColor.Blue => new SKColor(0x25, 0x63, 0xEB),
        _ => new SKColor(0x16, 0xA3, 0x4A),
    };

    private static SKColor TextColor(OverlayMode mode) =>
        mode == OverlayMode.WaitingForUser ? new SKColor(0x2A, 0x1A, 0x00) : SKColors.White;

    /// <summary>Border thickness in device-independent pixels.</summary>
    public const float BorderThickness = 5;

    /// <param name="canvas">A canvas the size of the screen, in physical pixels.</param>
    /// <param name="scale">Display scale (1.0 at 96 DPI, 1.5 at 150%).</param>
    public static void Render(SKCanvas canvas, int width, int height, float scale, OverlayState state, OverlayColor color = OverlayColor.Green)
    {
        canvas.Clear(SKColors.Transparent);
        var accent = BorderColor(state.Mode, color);
        var thickness = MathF.Max(2, BorderThickness * scale);

        using var border = new SKPaint { Color = accent, Style = SKPaintStyle.Stroke, StrokeWidth = thickness, IsAntialias = false };
        canvas.DrawRect(thickness / 2, thickness / 2, width - thickness, height - thickness, border);

        DrawTab(canvas, width, scale, state, accent);
    }

    private static void DrawTab(SKCanvas canvas, int width, float scale, OverlayState state, SKColor accent)
    {
        using var bold = new SKFont(Typeface(SKFontStyle.Bold), 14 * scale) { Subpixel = true, Edging = SKFontEdging.Antialias };
        using var regular = new SKFont(Typeface(SKFontStyle.Normal), 12.5f * scale) { Subpixel = true, Edging = SKFontEdging.Antialias };
        using var text = new SKPaint { Color = TextColor(state.Mode), IsAntialias = true };
        using var soft = new SKPaint { Color = TextColor(state.Mode).WithAlpha(215), IsAntialias = true };

        var padX = 18 * scale;
        var dot = 8 * scale;
        var gap = 9 * scale;
        var maxText = MathF.Min(width * 0.6f, 640 * scale);

        var title = Ellipsize(state.Title, bold, maxText);
        var second = string.IsNullOrWhiteSpace(state.Detail) ? state.Hint : $"{OneLine(state.Detail)}  ·  {state.Hint}";
        second = EllipsizeKeepingEnd(second, state.Hint, regular, maxText);

        var textWidth = MathF.Max(bold.MeasureText(title), regular.MeasureText(second));
        var tabWidth = padX + dot + gap + textWidth + padX;
        var line1 = 22 * scale;
        var line2 = 40 * scale;
        var tabHeight = 50 * scale;
        var left = (width - tabWidth) / 2;

        // A tab hanging from the top edge, with rounded lower corners.
        using var fill = new SKPaint { Color = accent, IsAntialias = true };
        var radius = 10 * scale;
        using var path = new SKPath();
        path.AddRoundRect(new SKRoundRect(new SKRect(left, -radius, left + tabWidth, tabHeight), radius));
        canvas.DrawPath(path, fill);

        using var shadow = new SKPaint { Color = SKColors.Black.WithAlpha(40), IsAntialias = true, MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Outer, 3 * scale) };
        canvas.DrawPath(path, shadow);

        var x = left + padX;
        canvas.DrawCircle(x + dot / 2, line1 - 5 * scale, dot / 2, text);
        x += dot + gap;
        canvas.DrawText(title, x, line1, SKTextAlign.Left, bold, text);
        canvas.DrawText(second, x, line2, SKTextAlign.Left, regular, soft);
    }

    private static SKTypeface Typeface(SKFontStyle style) =>
        SKTypeface.FromFamilyName("Segoe UI", style) ?? SKTypeface.Default;

    private static string OneLine(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    internal static string Ellipsize(string text, SKFont font, float maxWidth)
    {
        if (font.MeasureText(text) <= maxWidth) return text;
        int lo = 0, hi = text.Length;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (font.MeasureText(text[..mid] + "…") <= maxWidth) lo = mid; else hi = mid - 1;
        }
        return text[..lo].TrimEnd() + "…";
    }

    /// <summary>Shortens the start of the line so the hint at the end always stays readable.</summary>
    private static string EllipsizeKeepingEnd(string text, string end, SKFont font, float maxWidth)
    {
        if (font.MeasureText(text) <= maxWidth || !text.EndsWith(end, StringComparison.Ordinal)) return Ellipsize(text, font, maxWidth);
        var suffix = "  ·  " + end;
        var head = text[..^suffix.Length];
        return Ellipsize(head, font, maxWidth - font.MeasureText(suffix)) + suffix;
    }
}
