using System.Reflection;

namespace FlowDesk.Contracts;

/// <summary>
/// A web search FlowDesk runs on its computer, in its own browser, beside any task: it searches, reads the top pages,
/// and answers the question with sources.
/// </summary>
[Obfuscation(Exclude = true, ApplyToMembers = true)]
public sealed class WebSearchRequest
{
    public required string SearchId { get; init; }

    /// <summary>The question or search words, as the person or agent asked them.</summary>
    public required string Query { get; init; }

    /// <summary>The model that writes the answer from the pages. Without one, the answer lists what was found.</summary>
    public LlmSettings? Llm { get; init; }

    /// <summary>How many result pages to read, 1 to 5 (FlowDesk's default otherwise).</summary>
    public int? MaxPages { get; init; }
}

[Obfuscation(Exclude = true, ApplyToMembers = true)]
public enum WebSearchOutcome
{
    /// <summary>Something was found and answered.</summary>
    Succeeded,
    /// <summary>The search ran, but no engine gave results (they were all blocked, or nothing matched).</summary>
    NothingFound,
    Failed,
}

[Obfuscation(Exclude = true, ApplyToMembers = true)]
public sealed class WebSearchResult
{
    public required string SearchId { get; init; }
    public required WebSearchOutcome Outcome { get; init; }

    /// <summary>The answer in Markdown, citing its sources as [1], [2]; or why there is none.</summary>
    public required string Answer { get; init; }

    public IReadOnlyList<WebSource> Sources { get; init; } = [];

    /// <summary>The search engine whose results were used.</summary>
    public string? Engine { get; init; }

    public TimeSpan Duration { get; init; }

    /// <summary>Came from FlowDesk's recent searches, without searching again.</summary>
    public bool FromCache { get; init; }

    /// <summary>Where the search's time went (none for an answer from recent searches).</summary>
    public WebSearchTiming? Timing { get; init; }
}

/// <summary>Where a web search's time went.</summary>
[Obfuscation(Exclude = true, ApplyToMembers = true)]
public sealed class WebSearchTiming
{
    /// <summary>Starting the browser; zero when it was already open.</summary>
    public TimeSpan Browser { get; init; }

    /// <summary>The search engines' results pages, including tries again after a captcha.</summary>
    public TimeSpan Searching { get; init; }

    /// <summary>Reading the top result pages.</summary>
    public TimeSpan Reading { get; init; }

    /// <summary>The model writing the answer.</summary>
    public TimeSpan Writing { get; init; }
}

/// <summary>A page found by the search, numbered as the answer cites it.</summary>
[Obfuscation(Exclude = true, ApplyToMembers = true)]
public sealed class WebSource
{
    public required int Number { get; init; }
    public required string Title { get; init; }
    public required string Url { get; init; }
    public string? Snippet { get; init; }

    /// <summary>FlowDesk opened the page and read it (otherwise only the search engine's snippet is known).</summary>
    public bool Read { get; init; }
}
