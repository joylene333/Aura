using System.Reflection;

namespace FlowDesk.Agent.Hosting;

/// <summary>The kinds of web work FlowDesk does in its own hidden browser, beside any desktop task.</summary>
[Obfuscation(Exclude = true, ApplyToMembers = true)]
public enum WebRunKind
{
    Search,
    Routine,
}

/// <summary>A web search or web routine that has started.</summary>
/// <param name="Request">What was asked, in one line (the request, or the routine's name).</param>
public sealed record WebRunStarted(string RunId, WebRunKind Kind, string Request, DateTimeOffset Started)
{
    public string ShortId => WebRunText.ShortId(RunId);
}

/// <summary>A line of what a running web search or web routine is doing.</summary>
public sealed record WebRunProgress(string RunId, WebRunKind Kind, string Text)
{
    public string ShortId => WebRunText.ShortId(RunId);
}

/// <summary>A web search or web routine that has ended, and how.</summary>
/// <param name="Outcome">Succeeded, Failed, Cancelled, …</param>
/// <param name="Summary">One paragraph: what was done, the time it took, the model calls and the files.</param>
public sealed record WebRunFinished(string RunId, WebRunKind Kind, string Outcome, string Summary, TimeSpan Duration)
{
    public string ShortId => WebRunText.ShortId(RunId);
}

internal static class WebRunText
{
    /// <summary>The first eight characters of a run's id: enough to tell runs apart in the log and the app.</summary>
    public static string ShortId(string? runId)
    {
        var id = new string((runId ?? "").Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_').ToArray());
        return id.Length == 0 ? "run" : id[..Math.Min(8, id.Length)];
    }

    public static string Name(WebRunKind kind) => kind == WebRunKind.Search ? "search" : "routine";

    /// <summary>One line, at most <paramref name="max"/> characters.</summary>
    public static string OneLine(string? text, int max)
    {
        var line = string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= max ? line : line[..max].TrimEnd() + "…";
    }
}

/// <summary>The one-paragraph summaries of finished web runs, for FlowDesk's window and the recording.</summary>
public static class WebRunSummary
{
    public static string Search(FlowDesk.Contracts.WebSearchResult result)
    {
        var how = result.FromCache ? "answered from the same search done a moment ago"
            : result.Engine is { Length: > 0 } engine ? $"searched with {engine}, {result.Sources.Count(s => s.Read)} page(s) read" : "no results";
        var first = WebRunText.OneLine(result.Answer, 300);
        return $"{result.Outcome} in {Time(result.Duration)}: {how}. {first}";
    }

    public static string Routine(FlowDesk.Contracts.WebRoutineResult result, TimeSpan duration)
    {
        var how = result switch
        {
            { Used: not null, Replaces: true, ModelCalls: 0 } => "the learned steps were repaired without the model",
            { Used: not null, Replaces: true } => "the learned steps did not work, so it was done again with the model; the new steps are kept",
            { Used: not null } => "the learned steps ran without the model",
            { Learned: not null } => "done with the model; the steps are kept, so the next request like this runs without the model",
            _ => result.ModelCalls > 0 ? "done with the model" : "",
        };
        var parts = new List<string> { $"{result.Outcome} in {Time(duration)}" };
        var failed = result.Files.Count(f => f.Status == FlowDesk.Contracts.WebRoutineFileStatus.Failed);
        if (how.Length > 0) parts.Add(how);
        parts.Add($"{result.ModelCalls} model call(s)");
        if (result.Files.Count > 0 || result.Folder is not null)
            parts.Add((failed > 0 ? $"{result.Files.Count - failed} of " : "") + $"{result.Files.Count} file(s)" + (result.Folder is { Length: > 0 } folder ? $" in {folder}" : ""));
        if (result.Links.Count > 0) parts.Add($"{result.Links.Count} link(s)");
        if (result.FailedStep is { } step) parts.Add($"failed at step {step}");
        return string.Join("; ", parts) + ". " + WebRunText.OneLine(result.Message, 600);
    }

    /// <summary>The result with another message.</summary>
    public static FlowDesk.Contracts.WebRoutineResult With(FlowDesk.Contracts.WebRoutineResult r, string message) => new()
    {
        RunId = r.RunId, Outcome = r.Outcome, Message = message, Folder = r.Folder, Files = r.Files, Links = r.Links,
        FailedStep = r.FailedStep, Log = r.Log, Learned = r.Learned, ModelCalls = r.ModelCalls, Duration = r.Duration,
        Used = r.Used, UsedInputs = r.UsedInputs, Replaces = r.Replaces,
    };

    /// <summary>1m 35s, or 8.2s.</summary>
    public static string Time(TimeSpan time) =>
        time.TotalMinutes >= 1 ? $"{(int)time.TotalMinutes}m {time.Seconds:00}s" : $"{time.TotalSeconds:0.0}s";
}
