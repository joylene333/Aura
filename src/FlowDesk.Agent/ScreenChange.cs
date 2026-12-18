namespace FlowDesk.Agent;

/// <summary>
/// Where a screenshot differs from an earlier one, so that only those parts have their text read again. Typing a word
/// or ticking a box changes a few spots; reading the whole screen again for that takes about a second a step.
/// </summary>
internal static class ScreenChange
{
    /// <summary>The side of the squares compared, in pixels.</summary>
    public const int Tile = 16;

    /// <summary>Space kept around a changed part, so that a word at its edge is read whole.</summary>
    public const int Margin = 6;

    /// <summary>More changed than this share of the screen, or in more parts than <see cref="MostParts"/>: read it all.</summary>
    public const double MostShare = 0.4;

    public const int MostParts = 6;

    /// <summary>
    /// The parts of <paramref name="now"/> that differ from <paramref name="before"/>, each widened to take in every line
    /// of <paramref name="lines"/> (the text read before) it touches; empty when nothing changed; null when so much
    /// changed that reading the whole screen is as quick.
    /// </summary>
    public static IReadOnlyList<ScreenRect>? Parts(RawScreenshot before, RawScreenshot now, IReadOnlyList<TextLine> lines)
    {
        if (before.Size != now.Size || before.Bgra.Length != now.Bgra.Length) return null;
        var (width, height) = (now.Size.Width, now.Size.Height);
        int columns = (width + Tile - 1) / Tile, rows = (height + Tile - 1) / Tile;
        var changed = new bool[columns * rows];
        var any = false;
        for (var y = 0; y < height; y++)
        {
            var row = y / Tile;
            for (var column = 0; column < columns; column++)
            {
                if (changed[row * columns + column]) continue;
                var left = column * Tile;
                var count = Math.Min(Tile, width - left) * 4;
                var at = (y * width + left) * 4;
                if (!before.Bgra.AsSpan(at, count).SequenceEqual(now.Bgra.AsSpan(at, count)))
                    changed[row * columns + column] = any = true;
            }
        }
        if (!any) return [];

        // Neighbouring changed squares make one part.
        var parts = new List<ScreenRect>();
        var seen = new bool[changed.Length];
        var stack = new Stack<int>();
        for (var start = 0; start < changed.Length; start++)
        {
            if (!changed[start] || seen[start]) continue;
            int minC = int.MaxValue, minR = int.MaxValue, maxC = -1, maxR = -1;
            stack.Push(start);
            seen[start] = true;
            while (stack.Count > 0)
            {
                var cell = stack.Pop();
                int c = cell % columns, r = cell / columns;
                (minC, minR, maxC, maxR) = (Math.Min(minC, c), Math.Min(minR, r), Math.Max(maxC, c), Math.Max(maxR, r));
                for (var dr = -1; dr <= 1; dr++)
                for (var dc = -1; dc <= 1; dc++)
                {
                    int nc = c + dc, nr = r + dr;
                    if (nc < 0 || nr < 0 || nc >= columns || nr >= rows) continue;
                    var next = nr * columns + nc;
                    if (changed[next] && !seen[next]) { seen[next] = true; stack.Push(next); }
                }
            }
            parts.Add(Clip(new ScreenRect(minC * Tile - Margin, minR * Tile - Margin,
                (maxC - minC + 1) * Tile + 2 * Margin, (maxR - minR + 1) * Tile + 2 * Margin), width, height));
        }

        // A line read before that a part touches is read again whole; parts that then meet become one.
        for (var grown = true; grown;)
        {
            grown = false;
            for (var i = 0; i < parts.Count; i++)
            {
                var part = parts[i];
                foreach (var line in lines)
                    if (Overlaps(part, line.Bounds)) part = Union(part, Pad(line.Bounds));
                for (var j = parts.Count - 1; j > i; j--)
                    if (Overlaps(part, parts[j])) { part = Union(part, parts[j]); parts.RemoveAt(j); }
                part = Clip(part, width, height);
                if (part != parts[i]) { parts[i] = part; grown = true; }
            }
        }

        var area = parts.Sum(p => (long)p.Width * p.Height);
        return parts.Count > MostParts || area > MostShare * width * height ? null : parts;
    }

    /// <summary>The text of the screen now: what was read before outside the changed parts, and what was read in them.</summary>
    public static IReadOnlyList<TextLine> Merge(IReadOnlyList<TextLine> before, IReadOnlyList<ScreenRect> parts, IEnumerable<TextLine> read) =>
        before.Where(l => !parts.Any(p => Overlaps(p, l.Bounds)))
            .Concat(read)
            .OrderBy(l => l.Bounds.Top / 8).ThenBy(l => l.Bounds.Left)
            .ToList();

    internal static bool Overlaps(ScreenRect a, ScreenRect b) =>
        a.Left < b.Left + b.Width && b.Left < a.Left + a.Width && a.Top < b.Top + b.Height && b.Top < a.Top + a.Height;

    private static ScreenRect Union(ScreenRect a, ScreenRect b)
    {
        int left = Math.Min(a.Left, b.Left), top = Math.Min(a.Top, b.Top);
        return new ScreenRect(left, top, Math.Max(a.Left + a.Width, b.Left + b.Width) - left, Math.Max(a.Top + a.Height, b.Top + b.Height) - top);
    }

    private static ScreenRect Pad(ScreenRect r) => new(r.Left - Margin, r.Top - Margin, r.Width + 2 * Margin, r.Height + 2 * Margin);

    private static ScreenRect Clip(ScreenRect r, int width, int height)
    {
        int left = Math.Max(0, r.Left), top = Math.Max(0, r.Top);
        return new ScreenRect(left, top, Math.Min(width, r.Left + r.Width) - left, Math.Min(height, r.Top + r.Height) - top);
    }
}
