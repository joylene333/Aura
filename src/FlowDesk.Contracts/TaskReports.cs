using System.Reflection;

namespace FlowDesk.Contracts;

[Obfuscation(Exclude = true, ApplyToMembers = true)]
public enum ProgressKind
{
    /// <summary>Lifecycle message: started, launching app, ...</summary>
    Info,
    /// <summary>What the model said it is about to do.</summary>
    Thought,
    /// <summary>An action FlowDesk performed: click, type, key press, ...</summary>
    Action,
    /// <summary>Something went wrong but the task continues.</summary>
    Warning,
    /// <summary>What the screen looks like now; <see cref="TaskProgress.Screenshot"/> holds the image.</summary>
    Screenshot,
}

/// <summary>One step of a running task, streamed to the web app as it happens.</summary>
[Obfuscation(Exclude = true, ApplyToMembers = true)]
public sealed class TaskProgress
{
    public required string TaskId { get; init; }
    public required int Step { get; init; }
    public required ProgressKind Kind { get; init; }
    public required string Message { get; init; }

    /// <summary>
    /// For <see cref="ProgressKind.Screenshot"/>: the screen as a base64 image (JPEG, reduced size).
    /// Only sent when the connection asks for screenshots, as the plain WebSocket protocol does.
    /// </summary>
    public string? Screenshot { get; init; }
    public string? ScreenshotMediaType { get; init; }

    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
}

[Obfuscation(Exclude = true, ApplyToMembers = true)]
public enum TaskOutcome
{
    Succeeded,
    Failed,
    Cancelled,
    /// <summary>The person at the machine moved the mouse, so FlowDesk stopped and handed back control.</summary>
    InterruptedByUser,
    /// <summary>Another task was already running, or the request was invalid.</summary>
    Rejected,
}

/// <summary>Final report for a task. Exactly one is sent per <see cref="ComputerUseTaskRequest"/>.</summary>
[Obfuscation(Exclude = true, ApplyToMembers = true)]
public sealed class TaskResult
{
    public required string TaskId { get; init; }
    public required TaskOutcome Outcome { get; init; }

    /// <summary>The agent's own summary of what it did, or why it stopped.</summary>
    public required string Summary { get; init; }

    public int StepsTaken { get; init; }
    public TimeSpan Duration { get; init; }

    /// <summary>Token usage across the run, when the provider reports it.</summary>
    public long? InputTokens { get; init; }
    public long? OutputTokens { get; init; }

    public Dictionary<string, string>? Metadata { get; init; }

    /// <summary>Where the task's time went.</summary>
    public TaskTiming? Timing { get; init; }

    /// <summary>
    /// Tips the agent saved about using an application, for the next task in it. The server keeps them for a person to
    /// review on the admin page: they are sent with tasks only once approved.
    /// </summary>
    public IReadOnlyList<AppNote>? LearnedNotes { get; init; }
}

/// <summary>A tip about using an application, such as "Click the board once, then move with the arrow keys".</summary>
[Obfuscation(Exclude = true, ApplyToMembers = true)]
public sealed class AppNote
{
    /// <summary>The application's name, as people call it or as FlowDesk found it installed.</summary>
    public required string Application { get; init; }

    public required string Note { get; init; }
}

/// <summary>Where a task's time went: the parts add up to a little less than <see cref="TaskResult.Duration"/>.</summary>
[Obfuscation(Exclude = true, ApplyToMembers = true)]
public sealed class TaskTiming
{
    /// <summary>Waiting for the model to answer, including FlowDesk's own checks with it.</summary>
    public TimeSpan Model { get; init; }
    public int ModelTurns { get; init; }

    /// <summary>Clicking, typing and waiting for the application to settle after each action.</summary>
    public TimeSpan Acting { get; init; }

    /// <summary>Taking screenshots and reading the controls and the focused field.</summary>
    public TimeSpan ReadingScreen { get; init; }

    /// <summary>Waiting for people to answer questions and approvals.</summary>
    public TimeSpan WaitingForPeople { get; init; }
}

[Obfuscation(Exclude = true, ApplyToMembers = true)]
public enum AgentState
{
    Idle,
    Busy,
}

/// <summary>Sent when the agent connects and whenever it starts or finishes a task.</summary>
[Obfuscation(Exclude = true, ApplyToMembers = true)]
public sealed class AgentStatus
{
    public required string MachineName { get; init; }
    public required AgentState State { get; init; }
    public string? CurrentTaskId { get; init; }
    public string AgentVersion { get; init; } = "";
    public int ProtocolVersion { get; init; } = AgentSocketProtocol.Version;

    /// <summary>Applications listed in FlowDesk's own settings on this computer.</summary>
    public IReadOnlyList<string> Applications { get; init; } = [];

    /// <summary>
    /// Applications FlowDesk found installed (the Start menu's), by name, so the admin page can map the names
    /// people use to them. Empty when FlowDesk may only open the applications listed in its settings.
    /// </summary>
    public IReadOnlyList<string> InstalledApplications { get; init; } = [];

    /// <summary>FlowDesk may only open the applications listed in its own settings.</summary>
    public bool OnlyListedApplications { get; init; }

    /// <summary>The kind of computer: "windows" or "macos" (empty from versions before Mac support, which ran on Windows only).</summary>
    public string Platform { get; init; } = "";

    /// <summary>What it can do besides tasks (<see cref="AgentSocketProtocol.Features"/>); empty from older versions.</summary>
    public IReadOnlyList<string> Features { get; init; } = [];

    /// <summary>A setting from the server that FlowDesk could not use, and what it did instead (null when none).</summary>
    public string? SettingsProblem { get; init; }
}
