using SkiaSharp;

namespace FlowDesk.Agent;

/// <summary>A numbered box drawn on the model's screenshot, around control <see cref="Id"/> of the control list.</summary>
public readonly record struct MarkedControl(int Id, ScreenRect Box);

/// <summary>
/// Helpers drawn on the copy of a screenshot that goes to the model, so it aims better: a numbered box on each control
/// of the control list, and where there is no control list a faint grid labelled with screenshot coordinates. The
/// screenshots people see (progress, recordings, the server's pages) are never marked.
/// </summary>
public static class ScreenMarks
{
    /// <summary>Grid lines on a screenshot are this many screenshot pixels apart.</summary>
    public const int GridSpacing = 100;

    /// <summary>At most this many controls get a box: more would hide the screen.</summary>
    public const int MaxBoxes = 60;

    /// <summary>Controls smaller than this (screenshot pixels) get no box; larger than this share of the screen neither (panes, the document).</summary>
    public const int MinBoxSide = 4;
    public const double MaxBoxShare = 0.4;

    // Strong colours that stand out on light and dark screens; neighbouring numbers differ.
    private static readonly SKColor[] Colours =
    [
        new(0xC0, 0x16, 0x7F), new(0x1A, 0x56, 0xD6), new(0xB4, 0x4A, 0x00), new(0x0A, 0x74, 0x3A),
    ];

    public const string BoxesNote =
        "The numbered boxes on this screenshot are drawn by FlowDesk, not part of the screen: each marks the control with " +
        "that number in the control list, and its number is just above it.";

    public static readonly string GridNote =
        $"The faint lines on this screenshot are drawn by FlowDesk, not part of the screen: they are {GridSpacing} screenshot " +
        "pixels apart, labelled with their coordinates along the top and left edges. Use them to work out where to click.";

    /// <summary>The controls that get a box, in screenshot pixels: on the screen, not tiny, not most of it.</summary>
    public static IReadOnlyList<MarkedControl> Boxes(UiSnapshot? snapshot, ScreenScaler scaler)
    {
        if (snapshot is null) return [];
        var screen = scaler.Image;
        var boxes = new List<MarkedControl>();
        foreach (var control in snapshot.Controls)
        {
            if (control.Bounds.IsEmpty) continue;
            var topLeft = scaler.ToImage(new ScreenPoint(control.Bounds.Left, control.Bounds.Top));
            var bottomRight = scaler.ToImage(new ScreenPoint(control.Bounds.Left + control.Bounds.Width, control.Bounds.Top + control.Bounds.Height));
            int left = Math.Clamp(topLeft.X, 0, screen.Width), top = Math.Clamp(topLeft.Y, 0, screen.Height);
            int right = Math.Clamp(bottomRight.X, 0, screen.Width), bottom = Math.Clamp(bottomRight.Y, 0, screen.Height);
            int width = right - left, height = bottom - top;
            if (width < MinBoxSide || height < MinBoxSide) continue;
            if (width * (double)height > MaxBoxShare * screen.Width * screen.Height) continue;
            boxes.Add(new MarkedControl(control.Id, new ScreenRect(left, top, width, height)));
            if (boxes.Count == MaxBoxes) break;
        }
        return boxes;
    }

    public static void DrawBoxes(SKCanvas canvas, IReadOnlyList<MarkedControl> boxes)
    {
        using var font = Font(11);
        using var stroke = new SKPaint { Style = SKPaintStyle.Stroke, StrokeWidth = 1.5f, IsAntialias = true };
        foreach (var (id, box) in boxes)
        {
            var colour = Colours[id % Colours.Length];
            stroke.Color = colour.WithAlpha(220);
            canvas.DrawRect(box.Left + 0.5f, box.Top + 0.5f, box.Width - 1, box.Height - 1, stroke);
            // The number sits just above the box, so it hides nothing of the control (a check box's state, a field's
            // first letters); at the top of the screen, just below it.
            var tag = TagHeight(font);
            Label(canvas, font, id.ToString(System.Globalization.CultureInfo.InvariantCulture), box.Left,
                box.Top >= tag ? box.Top - tag : box.Top + box.Height, colour);
        }
    }

    /// <summary>
    /// Grid lines at every <paramref name="step"/> units of a coordinate system that maps to the image as
    /// image = (value - origin) * scale (its own across and down), labelled with their values along the top and left edges.
    /// </summary>
    public static void DrawGrid(SKCanvas canvas, ScreenSize image, double originX, double originY, double scale, int step, double? scaleDown = null)
    {
        var down = scaleDown ?? scale;
        using var line = new SKPaint { Style = SKPaintStyle.Stroke, StrokeWidth = 1, Color = new SKColor(0x40, 0x40, 0x40, 70) };
        using var lightLine = new SKPaint { Style = SKPaintStyle.Stroke, StrokeWidth = 1, Color = new SKColor(0xFF, 0xFF, 0xFF, 60) };
        using var font = Font(10);
        var labelColour = new SKColor(0x30, 0x30, 0x30);
        var lastX = originX + image.Width / scale;
        for (var value = Math.Ceiling(originX / step) * step; value <= lastX; value += step)
        {
            var x = (float)Math.Round((value - originX) * scale) + 0.5f;
            if (x < 1 || x > image.Width - 1) continue;
            canvas.DrawLine(x, 0, x, image.Height, line);
            canvas.DrawLine(x + 1, 0, x + 1, image.Height, lightLine);
            Label(canvas, font, ((int)value).ToString(System.Globalization.CultureInfo.InvariantCulture), (int)x + 2, 0, labelColour);
        }
        var lastY = originY + image.Height / down;
        for (var value = Math.Ceiling(originY / step) * step; value <= lastY; value += step)
        {
            var y = (float)Math.Round((value - originY) * down) + 0.5f;
            if (y < 1 || y > image.Height - 1) continue;
            canvas.DrawLine(0, y, image.Width, y, line);
            canvas.DrawLine(0, y + 1, image.Width, y + 1, lightLine);
            Label(canvas, font, ((int)value).ToString(System.Globalization.CultureInfo.InvariantCulture), 0, (int)y + 2, labelColour);
        }
    }

    /// <summary>A grid step, in screenshot pixels, that puts the lines of a close-up enlarged <paramref name="scale"/> times about 100 image pixels apart.</summary>
    public static int CloseUpStep(double scale)
    {
        foreach (var step in new[] { 5, 10, 20, 25, 50, 100 })
            if (step * scale >= 80) return step;
        return 100;
    }

    private static SKFont Font(float size) => new(SKTypeface.Default, size) { Edging = SKFontEdging.Antialias };

    private static int TagHeight(SKFont font) => (int)Math.Ceiling(font.Size + 3);

    /// <summary>White text on a filled tag whose top-left corner is at (x, y).</summary>
    private static void Label(SKCanvas canvas, SKFont font, string text, int x, int y, SKColor colour)
    {
        var width = font.MeasureText(text) + 4;
        var height = TagHeight(font);
        using var fill = new SKPaint { Style = SKPaintStyle.Fill, Color = colour.WithAlpha(230) };
        using var ink = new SKPaint { Color = SKColors.White, IsAntialias = true };
        canvas.DrawRect(x, y, width, height, fill);
        canvas.DrawText(text, x + 2, y + font.Size, SKTextAlign.Left, font, ink);
    }
}
