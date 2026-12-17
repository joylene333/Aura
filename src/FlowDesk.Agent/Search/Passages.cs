using System.Text.RegularExpressions;

namespace FlowDesk.Agent.Search;

/// <summary>A piece of a page's text, with the number of the source it came from.</summary>
public sealed record Passage(int Source, string Text, double Score);

/// <summary>
/// Picks the parts of the pages that are about the question, so the model reads a few short passages instead of whole
/// pages: quicker, cheaper, and less to get lost in. Plain word matching, which needs no model.
/// </summary>
public static partial class Passages
{
    public const int TargetLength = 700;

    private static readonly HashSet<string> Common = new(StringComparer.Ordinal)
    {
        "a", "an", "and", "are", "as", "at", "be", "by", "can", "do", "does", "for", "from", "how", "i", "in", "is", "it",
        "its", "me", "of", "on", "or", "the", "this", "that", "to", "was", "what", "when", "where", "which", "who", "why",
        "will", "with", "you", "your", "tell", "about", "find", "search", "please", "show", "give", "latest",
    };

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex WordPattern();

    public static IReadOnlyList<string> Words(string text) =>
        WordPattern().Matches(text.ToLowerInvariant()).Select(m => m.Value).Where(w => w.Length > 1 && !Common.Contains(w)).ToList();

    /// <summary>A page's text in passages of about <see cref="TargetLength"/> characters, kept whole at line ends.</summary>
    public static IReadOnlyList<string> Split(string text)
    {
        var passages = new List<string>();
        var current = new System.Text.StringBuilder();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.Length > TargetLength * 2)
            {
                // One long block: cut it at sentence ends.
                foreach (var piece in Regex.Split(line, @"(?<=[.!?])\s+"))
                    Add(piece);
                continue;
            }
            Add(line);
        }
        if (current.Length > 0) passages.Add(current.ToString());
        return passages;

        void Add(string piece)
        {
            if (current.Length > 0 && current.Length + piece.Length > TargetLength)
            {
                passages.Add(current.ToString());
                current.Clear();
            }
            if (current.Length > 0) current.Append('\n');
            current.Append(piece.Length > TargetLength * 2 ? piece[..(TargetLength * 2)] : piece);
        }
    }

    /// <summary>The best passages for the question: at most <paramref name="perSource"/> from one page, <paramref name="count"/> in all.</summary>
    public static IReadOnlyList<Passage> Best(string question, IEnumerable<(int Source, string Text)> pages, int count = 8, int perSource = 3)
    {
        var terms = Words(question).Distinct().ToList();
        var all = pages.SelectMany(p => Split(p.Text).Select(t => (p.Source, Text: t, Words: Words(t)))).ToList();
        if (all.Count == 0) return [];
        if (terms.Count == 0)
            return all.GroupBy(p => p.Source).SelectMany(g => g.Take(1)).Take(count).Select(p => new Passage(p.Source, p.Text, 0)).ToList();

        // Rarer words count for more, as in a search engine's own ranking.
        var weight = terms.ToDictionary(t => t, t => Math.Log(1 + (double)all.Count / (1 + all.Count(p => p.Words.Contains(t)))));
        var phrase = string.Join(' ', terms);
        var scored = all.Select(p =>
        {
            var counts = p.Words.GroupBy(w => w).ToDictionary(g => g.Key, g => g.Count());
            var score = terms.Sum(t => counts.TryGetValue(t, out var n) ? weight[t] * (1 + Math.Log(n)) : 0);
            var matched = terms.Count(counts.ContainsKey);
            score *= 0.5 + 0.5 * matched / terms.Count; // all the words beat one word many times
            if (terms.Count > 1 && string.Join(' ', p.Words).Contains(phrase, StringComparison.Ordinal)) score *= 1.5;
            return new Passage(p.Source, p.Text, score);
        }).Where(p => p.Score > 0).OrderByDescending(p => p.Score).ToList();

        var picked = new List<Passage>();
        var fromSource = new Dictionary<int, int>();
        foreach (var passage in scored)
        {
            if (picked.Count >= count) break;
            if (fromSource.GetValueOrDefault(passage.Source) >= perSource) continue;
            fromSource[passage.Source] = fromSource.GetValueOrDefault(passage.Source) + 1;
            picked.Add(passage);
        }
        return picked;
    }
}
