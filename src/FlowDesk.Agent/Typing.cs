namespace FlowDesk.Agent;

/// <summary>
/// Typing that a stop interrupts. A computer types a text in one go; a long text at a few milliseconds a key takes
/// seconds, and a stop asked for meanwhile would wait until the last key. The text is typed in short pieces instead,
/// with a check for a stop between them.
/// </summary>
public static class Typing
{
    /// <summary>About how long one piece takes to type.</summary>
    internal static readonly TimeSpan Piece = TimeSpan.FromMilliseconds(200);

    /// <summary>Types <paramref name="text"/>, stopping between two pieces when <paramref name="cancellationToken"/> is cancelled.</summary>
    public static void TypeText(this IComputer computer, string text, TimeSpan delayBetweenKeys, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var piece in Pieces(text, delayBetweenKeys))
        {
            cancellationToken.ThrowIfCancellationRequested();
            computer.TypeText(piece, delayBetweenKeys);
        }
    }

    /// <summary>
    /// The text cut into pieces of about <see cref="Piece"/> each. A cut never falls inside a character made of two
    /// UTF-16 units (an emoji) or between the two halves of a Windows line break, which would type two Enters.
    /// </summary>
    internal static IEnumerable<string> Pieces(string text, TimeSpan delayBetweenKeys)
    {
        var size = delayBetweenKeys > TimeSpan.Zero ? Math.Max(1, (int)Math.Round(Piece / delayBetweenKeys)) : 200;
        var start = 0;
        while (start < text.Length)
        {
            var end = Math.Min(text.Length, start + size);
            if (end < text.Length && (char.IsHighSurrogate(text[end - 1]) || text[end - 1] == '\r' && text[end] == '\n')) end++;
            yield return text[start..end];
            start = end;
        }
    }
}
