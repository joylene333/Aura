using System.Reflection;

namespace FlowDesk.Contracts;

[Obfuscation(Exclude = true, ApplyToMembers = true)]
public enum UserInputKind
{
    /// <summary>A yes/no decision before an important step, for example saving or submitting a record.</summary>
    Approval,
    /// <summary>A question that needs a typed answer, for example a missing value.</summary>
    Question,
}

/// <summary>
/// FlowDesk asks the person in the web app's chat for a decision or a missing value. The task waits
/// until a <see cref="UserInputReply"/> with the same <see cref="RequestId"/> arrives.
/// </summary>
[Obfuscation(Exclude = true, ApplyToMembers = true)]
public sealed class UserInputRequest
{
    public required string TaskId { get; init; }

    /// <summary>Unique per request. Sending the same request again (after a reconnect) is safe.</summary>
    public required string RequestId { get; init; }

    public required UserInputKind Kind { get; init; }

    /// <summary>What FlowDesk wants to know, written for the person in the chat.</summary>
    public required string Prompt { get; init; }

    /// <summary>The screen at the moment of asking (JPEG, base64), so the person sees what FlowDesk sees.</summary>
    public string? Screenshot { get; init; }
    public string? ScreenshotMediaType { get; init; }

    public int Step { get; init; }
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
}

[Obfuscation(Exclude = true, ApplyToMembers = true)]
public enum UserReplyKind
{
    /// <summary>The person approved the step.</summary>
    Approved,
    /// <summary>The person said no. <see cref="UserInputReply.Text"/> may say why or what to do instead.</summary>
    Rejected,
    /// <summary>The person answered a question in <see cref="UserInputReply.Text"/>.</summary>
    Answered,
    /// <summary>The person dismissed the request: stop the task.</summary>
    Dismissed,
}

[Obfuscation(Exclude = true, ApplyToMembers = true)]
public sealed class UserInputReply
{
    public required string TaskId { get; init; }
    public required string RequestId { get; init; }
    public required UserReplyKind Kind { get; init; }
    public string? Text { get; init; }
}
