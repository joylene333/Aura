using System.Text.RegularExpressions;

namespace FlowDesk.Agent.Logging;

/// <summary>The rules the file log uses to keep secrets and customer data out.</summary>
public static partial class LogRedactor
{
    public const string SecretMask = "[secret]";

    /// <summary>
    /// Replaces registered secrets (<see cref="LogSecrets"/>) and anything shaped like a credential:
    /// provider API keys, bearer tokens, key=value credentials, JWTs and long opaque tokens (which
    /// also catches base64 images). Applied to every line in every mode.
    /// </summary>
    public static string RedactSecrets(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        // A line that could not be checked in time is not written as it is: it might hold a secret.
        return RegexLimits.Or(() => Redact(text), $"[a line of {text.Length} characters, not shown: it could not be checked for secrets]");
    }

    private static string Redact(string text)
    {

        foreach (var secret in LogSecrets.Current)
            text = text.Replace(secret, SecretMask, StringComparison.Ordinal);

        text = ProviderKey().Replace(text, SecretMask);
        text = Jwt().Replace(text, SecretMask);
        text = AuthorizationScheme().Replace(text, m => m.Groups[1].Value + " " + SecretMask);
        text = NamedCredential().Replace(text, m => m.Groups[1].Value + m.Groups[2].Value + SecretMask);
        text = OpaqueToken().Replace(text, m => LooksLikeKey(m.Value) ? SecretMask : m.Value);
        return text;
    }

    /// <summary>
    /// Long runs with letters and digits look like keys; long identifiers and words do not. Pure hex
    /// is left alone: request and task IDs are 32 hex digits, and they matter when reading a log.
    /// </summary>
    private static bool LooksLikeKey(string run) =>
        run.Any(char.IsAsciiDigit) && run.Any(char.IsAsciiLetter) && !run.TrimEnd('=').All(char.IsAsciiHexDigit) && !LooksLikeName(run);

    /// <summary>
    /// A long name made of words, such as a file name (<c>Annual_Report_2024_Final_Version_v2</c>): parts split by _ or -
    /// that are each a word (all lower case, all capitals or Capitalised), a number or a short code, with two words at least.
    /// Keys are random: at least one of their parts is a long run of mixed letters and digits, or of mixed-case letters.
    /// </summary>
    internal static bool LooksLikeName(string run)
    {
        var parts = run.TrimEnd('=').Split('_', '-');
        if (parts.Length < 3) return false;
        var words = 0;
        foreach (var part in parts)
        {
            if (part.Length == 0) continue;
            var word = part.Length <= 20 && part.All(char.IsAsciiLetter) &&
                       (part.All(char.IsAsciiLetterLower) || part.All(char.IsAsciiLetterUpper) ||
                        (char.IsAsciiLetterUpper(part[0]) && part[1..].All(char.IsAsciiLetterLower)));
            var number = part.Length <= 8 && part.All(char.IsAsciiDigit);
            // Short codes, and hex ids like the ones in recording folder names (pure hex is never taken for a key, above).
            var code = part.Length <= 4 || (part.Length <= 32 && part.All(char.IsAsciiHexDigit));
            if (!word && !number && !code) return false;
            if (word && part.Length >= 3) words++;
        }
        // Codes alone (AB12-CD34-…) are how licence keys look: a name has words.
        return words >= 2;
    }

    /// <summary>
    /// Masks the parts of model-written prose that are most likely to be customer data: quoted
    /// values, email addresses and numbers of five or more digits (phone, account, card and ID numbers,
    /// dates). The rest of the sentence stays, so the log still says what the model was doing.
    /// </summary>
    public static string MaskText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        // Text that could not be checked in time is described by its length only.
        return RegexLimits.Or(() => Mask(text), Describe(text));
    }

    private static string Mask(string text)
    {
        text = Email().Replace(text, "[email]");
        text = Quoted().Replace(text, m =>
        {
            var inner = m.Value[1..^1];
            if (inner.StartsWith('[') && inner.EndsWith(']') && !inner[1..^1].Contains('[')) return m.Value; // already masked
            return $"{m.Value[0]}{Describe(inner)}{m.Value[^1]}";
        });
        text = LongNumber().Replace(text, m => m.Value.Count(char.IsAsciiDigit) >= 5 ? "[number]" : m.Value);
        return text;
    }

    /// <summary>What is written instead of a hidden value: its length only.</summary>
    public static string Describe(string? value) => value switch
    {
        null => "(none)",
        "" => "[empty]",
        { Length: 1 } => "[1 character]",
        _ => $"[{value.Length} characters]",
    };

    [GeneratedRegex(@"\bsk-(?:ant-|proj-)?[A-Za-z0-9_\-]{16,}", RegexOptions.None, RegexLimits.Milliseconds)]
    private static partial Regex ProviderKey();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_\-]{5,}\.[A-Za-z0-9_\-]{5,}\.[A-Za-z0-9_\-]*", RegexOptions.None, RegexLimits.Milliseconds)]
    private static partial Regex Jwt();

    [GeneratedRegex(@"\b(Bearer|Basic)\s+[A-Za-z0-9._~+/=\-]{8,}", RegexOptions.IgnoreCase, RegexLimits.Milliseconds)]
    private static partial Regex AuthorizationScheme();

    [GeneratedRegex(@"\b(access_token|api[_-]?key|x-api-key|apikey|token|password|passwd|pwd|secret|client_secret|authorization)(""?\s*[:=]\s*""?)(?!\[secret\])[^\s""'&,;}]+",
        RegexOptions.IgnoreCase, RegexLimits.Milliseconds)]
    private static partial Regex NamedCredential();

    [GeneratedRegex(@"(?<![A-Za-z0-9_\-])[A-Za-z0-9_\-]{32,}={0,2}", RegexOptions.None, RegexLimits.Milliseconds)]
    private static partial Regex OpaqueToken();

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9\-]+(?:\.[A-Za-z0-9\-]+)*\.[A-Za-z]{2,}", RegexOptions.None, RegexLimits.Milliseconds)]
    private static partial Regex Email();

    // "…", “…”, ‘…’ and '…' (but not the apostrophes in don't or the user's).
    [GeneratedRegex(@"""[^""\r\n]+""|“[^”\r\n]+”|‘[^’\r\n]+’|(?<![\p{L}\p{N}])'[^'\r\n]+'(?![\p{L}\p{N}])", RegexOptions.None, RegexLimits.Milliseconds)]
    private static partial Regex Quoted();

    [GeneratedRegex(@"\+?\d[\d \-./()]*\d", RegexOptions.None, RegexLimits.Milliseconds)]
    private static partial Regex LongNumber();
}
