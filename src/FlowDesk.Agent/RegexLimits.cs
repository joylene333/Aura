using System.Text.RegularExpressions;

namespace FlowDesk.Agent;

/// <summary>
/// The time limit every regular expression in FlowDesk runs with, so no text (a page, a model's answer, a log line) can
/// keep a match busy for long. FlowDesk's patterns finish in microseconds; the limit only guards against the unexpected.
/// </summary>
internal static class RegexLimits
{
    /// <summary>The limit in milliseconds, for <see cref="GeneratedRegexAttribute"/>.</summary>
    public const int Milliseconds = 1000;

    /// <summary>The limit, for the static <see cref="Regex"/> methods and constructors.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(Milliseconds);

    /// <summary>What <paramref name="match"/> gives, or <paramref name="fallback"/> if it ran past the limit.</summary>
    public static T Or<T>(Func<T> match, T fallback)
    {
        try
        {
            return match();
        }
        catch (RegexMatchTimeoutException)
        {
            return fallback;
        }
    }
}
