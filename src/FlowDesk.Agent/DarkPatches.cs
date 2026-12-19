namespace FlowDesk.Agent;

/// <summary>
/// Finds small solid dark shapes on a picture (buttons, pills, notice bars) and lays them out, light for dark, on one
/// light picture, so a text engine reads their light labels as ordinary dark text. Engines often take a small dark
/// shape inside a light page for a picture and skip its text, even when the whole picture is turned around; on its
/// own, as dark marks on white with a margin, the same label reads well. Plain pixel work, the same on every platform.
/// </summary>
internal static class DarkPatches
{
    /// <summary>The side of the square blocks the picture is looked at in.</summary>
    private const int Block = 4;
    /// <summary>A block this dark (mean brightness, 0 to 255) is part of a dark shape.</summary>
    private const double DarkBlock = 110;
    /// <summary>A pixel this bright is text (or a light page around the shape).</summary>
    private const int Light = 150;
    private const int MinHeight = 12, MaxHeight = 200, MinWidth = 20;
    /// <summary>The most shapes read in one go.</summary>
    internal const int MaxPatches = 16;
    /// <summary>The light margin around each shape on the combined picture.</summary>
    private const int Margin = 10;

    /// <summary>Where each shape came from on the picture, and where it is on the combined one.</summary>
    internal sealed record Slot(ScreenRect From, ScreenRect To);

    /// <summary>
    /// The combined picture, or null when the picture has no small dark shape with light marks in it. A dark area
    /// that covers much of the picture (a window in a dark colour scheme) is not a shape: reading the whole picture
    /// turned around covers that.
    /// </summary>
    internal static (RawScreenshot Picture, IReadOnlyList<Slot> Slots)? Combine(RawScreenshot shot)
    {
        var patches = Find(shot);
        if (patches.Count == 0) return null;
        var width = patches.Max(p => p.Width) + 2 * Margin;
        var height = patches.Sum(p => p.Height + 2 * Margin);
        var pixels = new byte[width * height * 4];
        Array.Fill(pixels, (byte)255);
        var slots = new List<Slot>(patches.Count);
        var top = 0;
        foreach (var patch in patches)
        {
            var to = new ScreenRect(Margin, top + Margin, patch.Width, patch.Height);
            Paste(shot, patch, pixels, width, to);
            slots.Add(new Slot(patch, to));
            top += patch.Height + 2 * Margin;
        }
        return (new RawScreenshot(new ScreenSize(width, height), pixels), slots);
    }

    /// <summary>The lines read on the combined picture, moved back to where their shape is on the picture.</summary>
    internal static IReadOnlyList<TextLine> Place(IReadOnlyList<TextLine> lines, IReadOnlyList<Slot> slots)
    {
        var placed = new List<TextLine>();
        foreach (var line in lines)
        {
            var centre = line.Bounds.Center;
            var slot = slots.FirstOrDefault(s => centre.Y >= s.To.Top - Margin && centre.Y < s.To.Top + s.To.Height + Margin);
            if (slot is null || !line.Text.Any(char.IsLetterOrDigit)) continue;
            ScreenRect Back(ScreenRect r)
            {
                var left = Math.Clamp(r.Left - slot.To.Left, 0, slot.From.Width - 1);
                var top = Math.Clamp(r.Top - slot.To.Top, 0, slot.From.Height - 1);
                var right = Math.Clamp(r.Left + r.Width - slot.To.Left, left + 1, slot.From.Width);
                var bottom = Math.Clamp(r.Top + r.Height - slot.To.Top, top + 1, slot.From.Height);
                return new ScreenRect(slot.From.Left + left, slot.From.Top + top, right - left, bottom - top);
            }
            // Bits of the shape's own outline can be read as stray marks: keep the words with letters or digits.
            var words = line.Words.Where(w => w.Text.Any(char.IsLetterOrDigit)).Select(w => w with { Bounds = Back(w.Bounds) }).ToList();
            var text = words.Count > 0 ? string.Join(" ", words.Select(w => w.Text)) : line.Text;
            var bounds = words.Count > 0 ? ScreenTextReader.Union(words.Select(w => w.Bounds)) : Back(line.Bounds);
            placed.Add(new TextLine(text, bounds, words));
        }
        return placed;
    }

    /// <summary>The small solid dark shapes with light marks in them, top to bottom, at most <see cref="MaxPatches"/>.</summary>
    internal static IReadOnlyList<ScreenRect> Find(RawScreenshot shot)
    {
        var (w, h) = (shot.Size.Width, shot.Size.Height);
        var (cols, rows) = (w / Block, h / Block);
        if (cols == 0 || rows == 0) return [];
        var dark = new bool[cols * rows];
        for (var r = 0; r < rows; r++)
        for (var c = 0; c < cols; c++)
        {
            double sum = 0;
            for (var y = r * Block; y < (r + 1) * Block; y++)
            for (var x = c * Block; x < (c + 1) * Block; x++)
                sum += Brightness(shot, x, y);
            dark[r * cols + c] = sum / (Block * Block) < DarkBlock;
        }

        var seen = new bool[dark.Length];
        var found = new List<ScreenRect>();
        var queue = new Queue<int>();
        var pictureArea = (long)w * h;
        for (var start = 0; start < dark.Length; start++)
        {
            if (!dark[start] || seen[start]) continue;
            int left = int.MaxValue, top = int.MaxValue, right = -1, bottom = -1, count = 0;
            seen[start] = true;
            queue.Enqueue(start);
            while (queue.Count > 0)
            {
                var at = queue.Dequeue();
                var (r, c) = (at / cols, at % cols);
                count++;
                (left, right, top, bottom) = (Math.Min(left, c), Math.Max(right, c), Math.Min(top, r), Math.Max(bottom, r));
                foreach (var next in Neighbours(r, c, rows, cols))
                {
                    if (!dark[next] || seen[next]) continue;
                    seen[next] = true;
                    queue.Enqueue(next);
                }
            }
            var box = new ScreenRect(left * Block, top * Block, (right - left + 1) * Block, (bottom - top + 1) * Block);
            var blocks = (right - left + 1) * (bottom - top + 1);
            if (box.Height < MinHeight || box.Height > MaxHeight || box.Width < MinWidth) continue;
            if ((long)box.Width * box.Height * 4 > pictureArea) continue;  // a dark part of the window, not a shape
            if (count * 2 < blocks) continue;                                 // not solid: lines, text, a picture
            if (!HasLightMarks(shot, box)) continue;
            found.Add(box);
        }
        return found.OrderBy(b => b.Top).ThenBy(b => b.Left).Take(MaxPatches).ToList();
    }

    private static IEnumerable<int> Neighbours(int r, int c, int rows, int cols)
    {
        if (r > 0) yield return (r - 1) * cols + c;
        if (r < rows - 1) yield return (r + 1) * cols + c;
        if (c > 0) yield return r * cols + c - 1;
        if (c < cols - 1) yield return r * cols + c + 1;
    }

    /// <summary>Whether some light pixels, not too many, are well inside the shape: a label.</summary>
    private static bool HasLightMarks(RawScreenshot shot, ScreenRect box)
    {
        int light = 0, all = 0;
        for (var y = box.Top + box.Height / 4; y < box.Top + box.Height * 3 / 4; y++)
        for (var x = box.Left + Math.Min(box.Height / 2, box.Width / 4); x < box.Left + box.Width - Math.Min(box.Height / 2, box.Width / 4); x++)
        {
            all++;
            if (Brightness(shot, x, y) >= Light) light++;
        }
        return all > 0 && light * 200 >= all && light * 2 <= all;
    }

    /// <summary>
    /// Copies the shape onto the combined picture as dark marks on white. The light page around a rounded shape, which
    /// reaches the box's edge, is left white, so the shape's outline does not show.
    /// </summary>
    private static void Paste(RawScreenshot shot, ScreenRect from, byte[] pixels, int width, ScreenRect to)
    {
        var outside = new bool[from.Width * from.Height];
        var queue = new Queue<(int X, int Y)>();
        void Seed(int x, int y)
        {
            if (outside[y * from.Width + x] || Brightness(shot, from.Left + x, from.Top + y) < Light) return;
            outside[y * from.Width + x] = true;
            queue.Enqueue((x, y));
        }
        for (var x = 0; x < from.Width; x++) { Seed(x, 0); Seed(x, from.Height - 1); }
        for (var y = 0; y < from.Height; y++) { Seed(0, y); Seed(from.Width - 1, y); }
        while (queue.Count > 0)
        {
            var (x, y) = queue.Dequeue();
            if (x > 0) Seed(x - 1, y);
            if (x < from.Width - 1) Seed(x + 1, y);
            if (y > 0) Seed(x, y - 1);
            if (y < from.Height - 1) Seed(x, y + 1);
        }

        // The shape's own colour (most of its pixels) becomes white and its brightest marks black, whatever the colours:
        // a plain colour inversion of a blue button gives a yellow one, which engines read no better.
        var inside = new List<double>(from.Width * from.Height);
        for (var y = 0; y < from.Height; y++)
        for (var x = 0; x < from.Width; x++)
            if (!outside[y * from.Width + x]) inside.Add(Brightness(shot, from.Left + x, from.Top + y));
        if (inside.Count == 0) return;
        inside.Sort();
        var background = inside[inside.Count / 2];
        var brightest = inside[Math.Min(inside.Count - 1, inside.Count * 99 / 100)];
        var span = Math.Max(1.0, brightest - background);

        for (var y = 0; y < from.Height; y++)
        for (var x = 0; x < from.Width; x++)
        {
            if (outside[y * from.Width + x]) continue;  // stays white, like the margin
            var mark = Math.Clamp((Brightness(shot, from.Left + x, from.Top + y) - background) / span, 0, 1);
            var grey = (byte)Math.Round(255 * (1 - mark));
            var target = ((to.Top + y) * width + to.Left + x) * 4;
            pixels[target] = pixels[target + 1] = pixels[target + 2] = grey;
            pixels[target + 3] = 255;
        }
    }

    private static double Brightness(RawScreenshot shot, int x, int y)
    {
        var i = (y * shot.Size.Width + x) * 4;
        if (i + 2 >= shot.Bgra.Length) return 255;
        return 0.114 * shot.Bgra[i] + 0.587 * shot.Bgra[i + 1] + 0.299 * shot.Bgra[i + 2];
    }
}
