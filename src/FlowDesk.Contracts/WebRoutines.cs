using System.Reflection;

namespace FlowDesk.Contracts;

/// <summary>
/// A web routine: steps on a website, saved once and replayed in FlowDesk's own hidden browser without any model
/// (open a page, choose a value in a dropdown, click a button, collect a list's links over all its pages, download
/// them). Routines are data: a fixed set of <see cref="WebRoutineActions"/>, never code.
/// </summary>
[Obfuscation(Exclude = true, ApplyToMembers = true)]
public sealed class WebRoutine
{
    public required string Name { get; init; }

    public string? Description { get; init; }

    /// <summary>Values a run may change, written <c>{name}</c> in the steps (the category to choose, for example).</summary>
    public IReadOnlyList<WebRoutineInput> Inputs { get; init; } = [];

    public required IReadOnlyList<WebRoutineStep> Steps { get; init; }
}

[Obfuscation(Exclude = true, ApplyToMembers = true)]
public sealed class WebRoutineInput
{
    /// <summary>Letters, digits and underscores, such as <c>category</c>.</summary>
    public required string Name { get; init; }

    /// <summary>The value used when a run does not give one.</summary>
    public string? Default { get; init; }

    /// <summary>What it is, in words (the dropdown or box it goes in).</summary>
    public string? Label { get; init; }
}

public static class WebRoutineActions
{
    /// <summary>Opens <see cref="WebRoutineStep.Url"/>.</summary>
    public const string Open = "open";

    /// <summary>Types <see cref="WebRoutineStep.Value"/> into a box.</summary>
    public const string Fill = "fill";

    /// <summary>Chooses the option whose text is <see cref="WebRoutineStep.Value"/> in a dropdown.</summary>
    public const string Choose = "choose";

    /// <summary>Clicks a button, link or box, then waits until the page has finished changing.</summary>
    public const string Click = "click";

    /// <summary>Waits until an element (<see cref="WebRoutineStep.Target"/>) or a text (<see cref="WebRoutineStep.Text"/>) is on the page.</summary>
    public const string WaitFor = "waitFor";

    /// <summary>Collects the links of a list's rows, page after page, keeping only the rows <see cref="WebRoutineStep.Where"/> names.</summary>
    public const string Collect = "collect";

    /// <summary>Downloads every link collected so far.</summary>
    public const string Download = "download";

    /// <summary>Clicks a button that starts a download, and saves the file.</summary>
    public const string ClickDownload = "clickDownload";

    public static readonly IReadOnlyList<string> All = new[] { Open, Fill, Choose, Click, WaitFor, Collect, Download, ClickDownload };
}

[Obfuscation(Exclude = true, ApplyToMembers = true)]
public sealed class WebRoutineStep
{
    /// <summary>One of <see cref="WebRoutineActions"/>.</summary>
    public required string Action { get; init; }

    /// <summary>For open: the page's address.</summary>
    public string? Url { get; init; }

    /// <summary>
    /// A CSS selector of the element (fill, choose, click, waitFor, clickDownload), or of the list's rows (collect).
    /// </summary>
    public string? Target { get; init; }

    /// <summary>
    /// What the element is, in words ("Category", "Search"): shown to people, and used to find the element again by its
    /// label when <see cref="Target"/> no longer matches after a change to the site.
    /// </summary>
    public string? Label { get; init; }

    /// <summary>The element's kind: dropdown, textbox, button, link, checkbox (finding it again by its label).</summary>
    public string? Kind { get; init; }

    /// <summary>For fill and choose: the text or option. <c>{name}</c> is replaced by the run's input.</summary>
    public string? Value { get; init; }

    /// <summary>For waitFor: a text that must appear.</summary>
    public string? Text { get; init; }

    /// <summary>For collect: keep only rows with a part whose whole text is this (ignoring case). <c>{name}</c> is replaced.</summary>
    public string? Where { get; init; }

    /// <summary>For collect: a CSS selector of the links inside a row (default: every link).</summary>
    public string? Links { get; init; }

    /// <summary>For collect: only links to these kinds of file (pdf, xlsx…); empty for every link.</summary>
    public IReadOnlyList<string>? FileTypes { get; init; }

    /// <summary>For collect: go through every page of the list (true), or read only the page shown.</summary>
    public bool? AllPages { get; init; }

    /// <summary>For collect: read at most this many pages.</summary>
    public int? MaxPages { get; init; }

    /// <summary>
    /// For collect: only each row's main link (its title link, or its first link to a page), for a list of results
    /// rather than files to save. Absent or false: every link of the row (of <see cref="FileTypes"/>).
    /// </summary>
    public bool? MainLink { get; init; }
}

/// <summary>
/// Sent by the server: do a request in plain words (<see cref="Prompt"/>), replay a routine, or learn one (with the
/// model) from instructions.
/// </summary>
[Obfuscation(Exclude = true, ApplyToMembers = true)]
public sealed class WebRoutineRequest
{
    public required string RunId { get; init; }

    /// <summary>
    /// The routine to replay; no model is used. With <see cref="Prompt"/>: the steps learned the first time the same
    /// request was done, replayed first (the request is done with the model again only when they fail).
    /// </summary>
    public WebRoutine? Routine { get; init; }

    /// <summary>Values for the routine's inputs; the others keep their defaults.</summary>
    public IReadOnlyDictionary<string, string>? Inputs { get; init; }

    /// <summary>
    /// What to learn, in words ("On … choose Category = Reports, click Search, download every PDF"). FlowDesk's
    /// model does it once in the browser, and the steps that worked come back as <see cref="WebRoutineResult.Learned"/>.
    /// </summary>
    public string? Learn { get; init; }

    /// <summary>The learned routine's name.</summary>
    public string? Name { get; init; }

    /// <summary>
    /// A request in plain words ("open https://…, choose Reports, click Search and download the PDFs"). With
    /// <see cref="Routine"/>, its steps are replayed with <see cref="Inputs"/>; otherwise (or when the replay fails)
    /// FlowDesk does the request with the model and records the steps, as for <see cref="Learn"/>. With only
    /// <see cref="Candidates"/> (older servers), the model picks one of them first.
    /// </summary>
    public string? Prompt { get; init; }

    /// <summary>For <see cref="Prompt"/>, from older servers: the saved routines it may be (one model call picks).</summary>
    public IReadOnlyList<WebRoutine>? Candidates { get; init; }

    /// <summary>The model, for learning and for matching a prompt. Its key is kept in memory only.</summary>
    public LlmSettings? Llm { get; init; }

    /// <summary>A folder name inside this computer's folder for routine downloads (default: the routine's name).</summary>
    public string? Folder { get; init; }
}

[Obfuscation(Exclude = true, ApplyToMembers = true)]
public enum WebRoutineOutcome
{
    Succeeded,
    Failed,
    Cancelled,
}

[Obfuscation(Exclude = true, ApplyToMembers = true)]
public sealed class WebRoutineResult
{
    public required string RunId { get; init; }
    public required WebRoutineOutcome Outcome { get; init; }

    /// <summary>What happened, for a person ("Saved 52 files in …", or the step that failed and why).</summary>
    public required string Message { get; init; }

    /// <summary>The folder the files went to, on that computer.</summary>
    public string? Folder { get; init; }

    public IReadOnlyList<WebRoutineFile> Files { get; init; } = [];

    /// <summary>The links collected from lists (title and address), at most 500.</summary>
    public IReadOnlyList<WebRoutineLink> Links { get; init; } = [];

    /// <summary>The 1-based number of the step that failed.</summary>
    public int? FailedStep { get; init; }

    /// <summary>What was done, one line per step.</summary>
    public IReadOnlyList<string> Log { get; init; } = [];

    /// <summary>
    /// After learning: the steps that worked. Only set when the run did what was asked (a routine that collects or
    /// downloads got at least one link or file), so a routine that found nothing is never kept.
    /// </summary>
    public WebRoutine? Learned { get; init; }

    /// <summary>The routine that was replayed (or tried first).</summary>
    public string? Used { get; init; }

    /// <summary>For a prompt: the inputs the matched routine was run with.</summary>
    public IReadOnlyDictionary<string, string>? UsedInputs { get; init; }

    /// <summary>
    /// The <see cref="Learned"/> steps are the new version of <see cref="Used"/>: its replay failed and the request was
    /// done again with the model, or a list it reads had changed and was found again.
    /// </summary>
    public bool Replaces { get; init; }

    /// <summary>How many model calls the run made (0 for a replay).</summary>
    public int ModelCalls { get; init; }

    public TimeSpan Duration { get; init; }
}

/// <summary>Sent while a routine runs: one line of what it did ("3. Click \"Search\"").</summary>
[Obfuscation(Exclude = true, ApplyToMembers = true)]
public sealed class WebRoutineProgress
{
    public required string RunId { get; init; }
    public required string Text { get; init; }
}

public static class WebRoutineFileStatus
{
    public const string Saved = "saved";
    public const string AlreadyThere = "alreadyThere";
    public const string Failed = "failed";
}

[Obfuscation(Exclude = true, ApplyToMembers = true)]
public sealed class WebRoutineFile
{
    public required string Name { get; init; }
    public required string Url { get; init; }

    /// <summary>One of <see cref="WebRoutineFileStatus"/>.</summary>
    public required string Status { get; init; }

    public long Bytes { get; init; }

    /// <summary>The row's title in the list, when it came from one.</summary>
    public string? Title { get; init; }

    public string? Error { get; init; }
}

[Obfuscation(Exclude = true, ApplyToMembers = true)]
public sealed class WebRoutineLink
{
    public required string Url { get; init; }
    public string? Title { get; init; }
}
