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

    [GeneratedRegex(@"[\p{L}\p{N}]+", RegexOptions.None, RegexLimits.Milliseconds)]
    private static partial Regex WordPattern();

    /// <summary>The words that tell passages apart: lower case, without the common ones. Numbers are kept, even one digit
    /// ("season 8", "Windows 11"): they are often what the question is about.</summary>
    public static IReadOnlyList<string> Words(string text) =>
        RegexLimits.Or(() => WordPattern().Matches(text.ToLowerInvariant()).Select(m => m.Value).ToList(),
                text.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToList())
            .Where(w => (w.Length > 1 || char.IsDigit(w[0])) && !Common.Contains(w)).ToList();

    private static bool IsNumber(string word) => word.All(char.IsDigit);

    /// <summary>
    /// How well a word of a page stands for a word of the question: 1 when they are the same, 0.7 when they are close
    /// (a plural, a doubled last letter as in "big" and "Bigg", or a letter or two off in a longer word, as in "colour" and
    /// "color" or "session" and "season"), else 0. Numbers and short words must be the same.
    /// </summary>
    public static double Likeness(string term, string word)
    {
        if (term == word) return 1;
        if (IsNumber(term) || IsNumber(word) || term[0] != word[0]) return 0;
        var (shorter, longer) = term.Length <= word.Length ? (term, word) : (word, term);
        if (shorter.Length >= 3 && longer.Length == shorter.Length + 1 && longer.StartsWith(shorter, StringComparison.Ordinal)
            && (longer[^1] == 's' || longer[^1] == shorter[^1]))
            return 0.7;
        var allowed = shorter.Length >= 6 ? 2 : shorter.Length >= 5 ? 1 : 0;
        return allowed > 0 && longer.Length - shorter.Length <= allowed && Distance(shorter, longer, allowed) <= allowed ? 0.7 : 0;
    }

    /// <summary>Edit distance (insert, delete, replace), stopping once it is over <paramref name="limit"/>.</summary>
    private static int Distance(string a, string b, int limit)
    {
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) previous[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            var best = i;
            for (var j = 1; j <= b.Length; j++)
            {
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
                best = Math.Min(best, current[j]);
            }
            if (best > limit) return limit + 1;
            (previous, current) = (current, previous);
        }
        return previous[b.Length];
    }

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
                foreach (var piece in RegexLimits.Or(() => Regex.Split(line, @"(?<=[.!?])\s+", RegexOptions.None, RegexLimits.Timeout), [line]))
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
    public static IReadOnlyList<Passage> Best(string question, IEnumerable<(int Source, string Text)> pages, int count = 8, int perSource = 3) =>
        Best(question, pages.Select(p => (p.Source, "", p.Text)), count, perSource);

    /// <summary>
    /// The best passages for the question, with each page's title: at most <paramref name="perSource"/> from one page,
    /// <paramref name="count"/> in all. Rarer words count for more; close spellings count a little less than the same
    /// word; a passage that has none of the question's numbers (and whose page title has none either) counts for less;
    /// and a page whose title is about the question counts for more. For the pages in <paramref name="topOf"/>, the first
    /// passage at their top (of the first two) that is about the question at all is taken first: a page's current value
    /// (today's rate, the latest result) is usually there, while its tables of earlier values repeat the words more often.
    /// </summary>
    public static IReadOnlyList<Passage> Best(string question, IEnumerable<(int Source, string Title, string Text)> pages, int count = 8, int perSource = 3,
        IReadOnlyCollection<int>? topOf = null)
    {
        var terms = Words(question).Distinct().ToList();
        var all = pages.SelectMany(p =>
        {
            var title = Words(p.Title ?? "");
            return Split(p.Text).Select((t, position) => (p.Source, Text: t, Words: Words(t), Title: title, Position: position));
        }).ToList();
        if (all.Count == 0) return [];
        if (terms.Count == 0)
            return all.GroupBy(p => p.Source).SelectMany(g => g.Take(1)).Take(count).Select(p => new Passage(p.Source, p.Text, 0)).ToList();

        var likeness = new Dictionary<(string, string), double>();
        double Like(string term, string word)
        {
            if (!likeness.TryGetValue((term, word), out var like)) likeness[(term, word)] = like = Likeness(term, word);
            return like;
        }
        // For each passage and question word: how many of its words stand for it, and how well.
        var found = all.Select(p => terms.Select(t =>
        {
            double best = 0, times = 0;
            foreach (var word in p.Words)
            {
                var like = Like(t, word);
                if (like <= 0) continue;
                times++;
                best = Math.Max(best, like);
            }
            return (Best: best, Times: times);
        }).ToArray()).ToList();

        // Rarer words count for more, as in a search engine's own ranking.
        var weight = terms.Select((t, i) => Math.Log(1 + (double)all.Count / (1 + found.Count(f => f[i].Best > 0)))).ToArray();
        var numbers = terms.Where(IsNumber).ToList();
        var phrase = string.Join(' ', terms);
        var scored = all.Select((p, index) =>
        {
            var f = found[index];
            var score = terms.Select((_, i) => f[i].Best > 0 ? weight[i] * f[i].Best * (1 + Math.Log(f[i].Times)) : 0).Sum();
            var matched = terms.Select((_, i) => f[i].Best).Sum();
            score *= 0.5 + 0.5 * matched / terms.Count; // all the words beat one word many times
            if (terms.Count > 1 && string.Join(' ', p.Words).Contains(phrase, StringComparison.Ordinal)) score *= 1.5;
            // "Season 8": a passage about another season, on a page that is not about season 8 either, is less likely the answer.
            if (numbers.Count > 0 && !numbers.Any(n => p.Words.Contains(n) || p.Title.Contains(n))) score *= 0.5;
            if (p.Title.Count > 0)
                score *= 1 + 0.5 * terms.Select(t => p.Title.Select(w => Like(t, w)).DefaultIfEmpty(0).Max()).Sum() / terms.Count;
            return (Passage: new Passage(p.Source, p.Text, score), p.Position);
        }).Where(p => p.Passage.Score > 0).OrderByDescending(p => p.Passage.Score).ToList();

        var picked = new List<Passage>();
        var fromSource = new Dictionary<int, int>();
        void Take(Passage passage)
        {
            if (picked.Count >= count || picked.Contains(passage) || fromSource.GetValueOrDefault(passage.Source) >= perSource) return;
            fromSource[passage.Source] = fromSource.GetValueOrDefault(passage.Source) + 1;
            picked.Add(passage);
        }
        foreach (var source in (topOf ?? []).Distinct())
            if (scored.Where(p => p.Passage.Source == source && p.Position < 2).OrderBy(p => p.Position).FirstOrDefault() is { Passage: { } top })
                Take(top);
        foreach (var (passage, _) in scored) Take(passage);
        return picked;
    }
}
