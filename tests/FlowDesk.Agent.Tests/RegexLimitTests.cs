using System.Reflection;
using System.Text.RegularExpressions;
using FlowDesk.Agent.Logging;

namespace FlowDesk.Agent.Tests;

/// <summary>Every regular expression in FlowDesk runs with a time limit, and a match that runs past it falls back safely.</summary>
public class RegexLimitTests
{
    [Fact]
    public void Every_generated_regular_expression_has_the_time_limit()
    {
        var generated = typeof(RegexLimits).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            .Where(m => m.GetCustomAttribute<GeneratedRegexAttribute>() is not null)
            .ToList();
        Assert.True(generated.Count >= 14, $"Found only {generated.Count} generated regular expressions.");
        foreach (var method in generated)
        {
            var regex = (Regex)method.Invoke(null, null)!;
            Assert.True(regex.MatchTimeout == RegexLimits.Timeout, $"{method.DeclaringType!.Name}.{method.Name} has no time limit.");
        }
    }

    [Fact]
    public void A_match_past_the_limit_gives_the_fallback()
    {
        // A pattern that backtracks without end on this text, with a tiny limit.
        var slow = new Regex("^(a+)+$", RegexOptions.None, TimeSpan.FromMilliseconds(10));
        Assert.False(RegexLimits.Or(() => slow.IsMatch(new string('a', 40) + "!"), false));
        Assert.True(RegexLimits.Or(() => slow.IsMatch("aaa"), false));
    }

    [Fact]
    public void Redaction_still_works_with_the_limit()
    {
        Assert.Equal("key [secret]", LogRedactor.RedactSecrets("key sk-" + "test0123456789abcdefgh"));
        Assert.Equal("call [email] about \"[4 characters]\"", LogRedactor.MaskText("call ada@example.com about \"Acme\""));
    }
}
