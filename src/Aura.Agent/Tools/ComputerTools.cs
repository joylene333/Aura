using System.ComponentModel;
using Aura.Agent.Logging;
using Aura.Contracts;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aura.Agent.Tools;

internal enum ToolOutcome { None, Completed, Failed, UserTookOver, StoppedFromChat }

/// <summary>
/// The functions the model calls to operate the computer. Every coordinate is in the pixel space
/// of the latest screenshot. Each action ends the model's turn, so the model always looks at a
/// fresh screenshot before it decides the next action.
/// </summary>
internal sealed class ComputerTools(
    IComputer computer,
    ScreenScaler scaler,
    IApplicationLauncher launcher,
    ComputerUseOptions options,
    Action<ProgressKind, string> report,
    Func<UserInputKind, string, CancellationToken, Task<UserInputReply>>? ask = null,
    ILogger? logger = null)
{
    private readonly ILogger _log = logger ?? NullLogger.Instance;
    private ScreenPoint? _lastCursor;

    public ToolOutcome Outcome { get; private set; }
    public string? OutcomeMessage { get; private set; }

    /// <summary>Number of actions actually performed on the machine.</summary>
    public int ActionCount { get; private set; }

    public void RememberCursor() => _lastCursor = computer.GetCursorPosition();

    public IList<AITool> Create()
    {
        var tools = new List<AITool>
        {
            AIFunctionFactory.Create(Click, "click"),
            AIFunctionFactory.Create(MoveMouse, "move_mouse"),
            AIFunctionFactory.Create(Drag, "drag"),
            AIFunctionFactory.Create(Scroll, "scroll"),
            AIFunctionFactory.Create(TypeText, "type_text"),
            AIFunctionFactory.Create(PressKeys, "press_keys"),
            AIFunctionFactory.Create(Wait, "wait"),
            AIFunctionFactory.Create(TaskComplete, "task_complete"),
            AIFunctionFactory.Create(TaskFailed, "task_failed"),
        };

        if (ask is not null)
            tools.Add(AIFunctionFactory.Create(AskUser, "ask_user"));

        if (launcher.Applications.Count > 0)
        {
            var names = string.Join(", ", launcher.Applications.Select(a => $"\"{a.Name}\""));
            tools.Add(AIFunctionFactory.Create(OpenApplication, "open_application",
                $"Starts an application that is allowed on this machine. Allowed names: {names}. " +
                "Use this instead of hunting for the program in the Start menu."));
        }

        return tools;
    }

    [Description("Clicks at a point on the screen. Use clicks=2 for a double-click.")]
    private async Task<string> Click(
        [Description("X coordinate in screenshot pixels.")] int x,
        [Description("Y coordinate in screenshot pixels.")] int y,
        [Description("left, right or middle. Default left.")] string button = "left",
        [Description("1 for a click, 2 for a double-click.")] int clicks = 1,
        CancellationToken cancellationToken = default)
    {
        if (!Begin(out var stop)) return stop;
        if (!TryMap(x, y, out var point, out var error)) return Refuse("click", error);
        if (!TryParseButton(button, out var mouseButton)) return Refuse("click", $"Unknown button '{button}'. Use left, right or middle.");

        clicks = Math.Clamp(clicks, 1, 3);
        _log.LogInformation("Click {Button} x{Clicks} at ({X}, {Y}), screen pixel ({PhysicalX}, {PhysicalY})", mouseButton, clicks, x, y, point.X, point.Y);
        computer.Click(point, mouseButton, clicks);
        return await End($"{(clicks == 2 ? "Double-clicked" : clicks == 3 ? "Triple-clicked" : "Clicked")} {mouseButton.ToString().ToLowerInvariant()} at ({x}, {y})", cancellationToken);
    }

    [Description("Moves the mouse pointer without clicking, for example to reveal a tooltip or menu.")]
    private async Task<string> MoveMouse(int x, int y, CancellationToken cancellationToken = default)
    {
        if (!Begin(out var stop)) return stop;
        if (!TryMap(x, y, out var point, out var error)) return Refuse("move_mouse", error);

        _log.LogInformation("Move the mouse to ({X}, {Y})", x, y);
        computer.MoveMouse(point);
        return await End($"Moved the mouse to ({x}, {y})", cancellationToken);
    }

    [Description("Presses the left button at one point, moves to another and releases it.")]
    private async Task<string> Drag(int fromX, int fromY, int toX, int toY, CancellationToken cancellationToken = default)
    {
        if (!Begin(out var stop)) return stop;
        if (!TryMap(fromX, fromY, out var from, out var error) || !TryMap(toX, toY, out var to, out error)) return Refuse("drag", error);

        _log.LogInformation("Drag from ({FromX}, {FromY}) to ({ToX}, {ToY})", fromX, fromY, toX, toY);
        computer.Drag(from, to);
        return await End($"Dragged from ({fromX}, {fromY}) to ({toX}, {toY})", cancellationToken);
    }

    [Description("Scrolls with the mouse wheel over a point.")]
    private async Task<string> Scroll(
        int x, int y,
        [Description("up, down, left or right.")] string direction,
        [Description("Number of wheel notches, 1 to 20. Default 3.")] int amount = 3,
        CancellationToken cancellationToken = default)
    {
        if (!Begin(out var stop)) return stop;
        if (!TryMap(x, y, out var point, out var error)) return Refuse("scroll", error);

        amount = Math.Clamp(amount, 1, 20);
        var (vertical, horizontal) = direction.Trim().ToLowerInvariant() switch
        {
            "up" => (amount, 0),
            "down" => (-amount, 0),
            "left" => (0, -amount),
            "right" => (0, amount),
            _ => (0, 0),
        };
        if (vertical == 0 && horizontal == 0) return Refuse("scroll", $"Unknown direction '{direction}'. Use up, down, left or right.");

        _log.LogInformation("Scroll {Direction} {Amount} at ({X}, {Y})", direction, amount, x, y);
        computer.Scroll(point, vertical, horizontal);
        return await End($"Scrolled {direction} {amount} at ({x}, {y})", cancellationToken);
    }

    [Description("Types text into the focused control. If x and y are given, clicks there first to focus the field. " +
                 "Set clearFirst to replace the field's current content (Ctrl+A, then type).")]
    private async Task<string> TypeText(
        [Description("The exact text to type.")] string text,
        [Description("Optional X of the field to click first.")] int? x = null,
        [Description("Optional Y of the field to click first.")] int? y = null,
        [Description("Select all existing text in the field before typing.")] bool clearFirst = false,
        CancellationToken cancellationToken = default)
    {
        if (!Begin(out var stop)) return stop;

        LogData.Add(text);
        _log.LogInformation("Type {Text}{Where}{Clear}", Sensitive.Data(text),
            x is not null && y is not null ? $" at ({x}, {y})" : "", clearFirst ? ", replacing the field's content" : "");

        if (x is not null && y is not null)
        {
            if (!TryMap(x.Value, y.Value, out var point, out var error)) return Refuse("type_text", error);
            computer.Click(point, MouseButton.Left, 1);
            await Task.Delay(150, cancellationToken);
        }

        if (clearFirst)
        {
            computer.PressKeys([VirtualKey.Control, VirtualKey.A]);
            await Task.Delay(50, cancellationToken);
        }

        computer.TypeText(text ?? "", options.TypingDelay);
        var where = x is not null && y is not null ? $" at ({x}, {y})" : "";
        return await End($"Typed \"{Abbreviate(text)}\"{where}", cancellationToken);
    }

    [Description("Presses a key or key chord, for example \"enter\", \"tab\", \"shift+tab\", \"ctrl+s\", \"alt+f4\", \"f2\", \"down\". " +
                 "Use repeat to press it several times, for example tab 3 times.")]
    private async Task<string> PressKeys(
        [Description("Key names joined with '+'.")] string keys,
        [Description("How many times to press it, 1 to 30. Default 1.")] int repeat = 1,
        CancellationToken cancellationToken = default)
    {
        if (!Begin(out var stop)) return stop;
        if (!KeyChordParser.TryParse(keys, out var chord, out var error)) return Refuse("press_keys", error!);

        repeat = Math.Clamp(repeat, 1, 30);
        _log.LogInformation("Press {Keys} x{Repeat}", string.Join("+", chord), repeat);
        for (var i = 0; i < repeat; i++)
        {
            computer.PressKeys(chord);
            if (repeat > 1) await Task.Delay(60, cancellationToken);
        }
        return await End($"Pressed {keys}{(repeat > 1 ? $" x{repeat}" : "")}", cancellationToken);
    }

    [Description("Waits for the application to finish loading or saving, then takes a new screenshot.")]
    private async Task<string> Wait(
        [Description("Seconds to wait, 1 to 30.")] int seconds = 2,
        CancellationToken cancellationToken = default)
    {
        if (!Begin(out var stop)) return stop;
        seconds = Math.Clamp(seconds, 1, 30);
        _log.LogInformation("Wait {Seconds}s", seconds);
        await Task.Delay(TimeSpan.FromSeconds(seconds), cancellationToken);
        return await End($"Waited {seconds}s", cancellationToken, countsAsAction: false);
    }

    private async Task<string> OpenApplication(
        [Description("One of the allowed application names.")] string name,
        CancellationToken cancellationToken = default)
    {
        if (!Begin(out var stop)) return stop;
        if (!launcher.TryLaunch(name, out var message))
        {
            _log.LogWarning("open_application refused: {Message}", message);
            report(ProgressKind.Warning, message);
            return message;
        }
        _log.LogInformation("{Message}", message);

        await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
        return await End(message, cancellationToken);
    }

    [Description("Asks the person who requested this task, in their chat, and waits for the reply. Use kind \"approval\" " +
                 "for a yes/no decision before an important step (for example before saving or submitting), and kind " +
                 "\"question\" when a value is missing or the screen does not match the instructions. Ask one clear, " +
                 "self-contained question; the person sees your current screen with it.")]
    private async Task<string> AskUser(
        [Description("The question or the step to approve, written for the person, e.g. \"Save customer 'Acme Ltd' with the details shown?\"")] string question,
        [Description("approval or question. Default question.")] string kind = "question",
        CancellationToken cancellationToken = default)
    {
        if (!Begin(out var stop)) return stop;
        if (string.IsNullOrWhiteSpace(question)) return "The question is empty. Nothing was asked.";

        var inputKind = kind?.Trim().ToLowerInvariant() switch
        {
            "approval" or "approve" or "confirm" => UserInputKind.Approval,
            _ => UserInputKind.Question,
        };

        report(ProgressKind.Info, inputKind == UserInputKind.Approval
            ? $"Waiting for approval in the chat: {question.Trim()}"
            : $"Waiting for an answer in the chat: {question.Trim()}");

        UserInputReply reply;
        try
        {
            reply = await ask!(inputKind, question.Trim(), cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // The task is stopping: do not let the model take another turn.
            EndTurn();
            throw;
        }
        catch (TimeoutException ex)
        {
            Outcome = ToolOutcome.Failed;
            OutcomeMessage = ex.Message + " Asked: " + question.Trim();
            EndTurn();
            return "Nobody answered. The task has been stopped.";
        }

        // The person may have used this computer to reply, so the pointer has moved legitimately.
        RememberCursor();
        EndTurn();

        var text = string.IsNullOrWhiteSpace(reply.Text) ? null : reply.Text.Trim();
        switch (reply.Kind)
        {
            case UserReplyKind.Approved:
                report(ProgressKind.Info, "Approved in the chat." + (text is null ? "" : $" Note: {text}"));
                return "The user approved." + (text is null ? "" : $" They added: {text}") +
                       " Go ahead. A new screenshot follows; if the user replied on this computer, bring the application back to the front first.";
            case UserReplyKind.Answered:
                report(ProgressKind.Info, $"Answer from the chat: {text ?? "(empty)"}");
                return $"The user answered: {text ?? "(empty answer)"}. A new screenshot follows; if the user replied on this " +
                       "computer, bring the application back to the front first.";
            case UserReplyKind.Rejected:
                report(ProgressKind.Info, "Not approved in the chat." + (text is null ? "" : $" Reason: {text}"));
                return "The user did NOT approve, so do not do that step." + (text is null ? "" : $" They said: {text}.") +
                       " Follow their instructions if they gave any; otherwise undo nothing and call task_failed explaining what is left undone.";
            default:
                Outcome = ToolOutcome.StoppedFromChat;
                OutcomeMessage = "Stopped from the chat." + (text is null ? "" : $" {text}");
                report(ProgressKind.Info, "The question was dismissed in the chat, so the task stops.");
                return "The user dismissed the question and stopped the task. Do not take further actions.";
        }
    }

    [Description("Call when every part of the task is done AND you have checked on screen that it worked (for example the record shows as saved).")]
    private string TaskComplete([Description("What you did, including anything the requester should know.")] string summary)
    {
        _log.LogInformation("The model called task_complete");
        Outcome = ToolOutcome.Completed;
        OutcomeMessage = summary;
        EndTurn();
        return "Task marked complete.";
    }

    [Description("Call when the task cannot be finished: required data is missing, the app shows an error you cannot fix, or the screen does not match the instructions.")]
    private string TaskFailed([Description("What went wrong and what you had already done.")] string reason)
    {
        _log.LogWarning("The model called task_failed");
        Outcome = ToolOutcome.Failed;
        OutcomeMessage = reason;
        EndTurn();
        return "Task marked failed.";
    }

    /// <summary>Refuses to act once the task is over, or if a person has grabbed the mouse.</summary>
    private bool Begin(out string stopMessage)
    {
        stopMessage = "";
        if (Outcome != ToolOutcome.None)
        {
            _log.LogDebug("Ignored a tool call after the task ended ({Outcome})", Outcome);
            stopMessage = "The task is already over. Do not take further actions.";
            EndTurn();
            return false;
        }

        if (_lastCursor is { } last)
        {
            var now = computer.GetCursorPosition();
            var dx = now.X - last.X;
            var dy = now.Y - last.Y;
            if (dx * dx + dy * dy > options.UserTakeoverThresholdPixels * options.UserTakeoverThresholdPixels)
            {
                _log.LogInformation("The mouse moved {Distance:0} px since Aura's last action, so the person has taken over",
                    Math.Sqrt(dx * dx + dy * dy));
                Outcome = ToolOutcome.UserTookOver;
                OutcomeMessage = "The person at this computer moved the mouse, so Aura stopped and handed back control.";
                stopMessage = "Stopped: the user took control of the computer.";
                EndTurn();
                return false;
            }
        }

        return true;
    }

    private async Task<string> End(string description, CancellationToken cancellationToken, bool countsAsAction = true)
    {
        if (countsAsAction) ActionCount++;
        report(ProgressKind.Action, description);
        await Task.Delay(options.SettleDelay, cancellationToken);
        RememberCursor();
        EndTurn();
        return description + ". A new screenshot follows.";
    }

    /// <summary>
    /// Stops the function-invocation loop after this call so control comes back to
    /// <see cref="ComputerUseAgent"/>, which attaches a fresh screenshot before the next turn.
    /// </summary>
    private static void EndTurn()
    {
        if (FunctionInvokingChatClient.CurrentContext is { } context)
            context.Terminate = true;
    }

    private bool TryMap(int x, int y, out ScreenPoint point, out string error)
    {
        if (!scaler.IsInScaledBounds(x, y))
        {
            point = default;
            error = $"({x}, {y}) is outside the screenshot ({scaler.Scaled.Width}x{scaler.Scaled.Height}). No action taken.";
            return false;
        }

        point = scaler.ToPhysical(x, y);
        error = "";
        return true;
    }

    /// <summary>The model asked for something impossible: tell it why, and keep a record.</summary>
    private string Refuse(string tool, string reason)
    {
        _log.LogWarning("Refused {Tool}: {Reason}", tool, Sensitive.Text(reason));
        return reason;
    }

    private static bool TryParseButton(string button, out MouseButton result) =>
        Enum.TryParse(string.IsNullOrWhiteSpace(button) ? "left" : button.Trim(), ignoreCase: true, out result);

    internal static string Abbreviate(string? text, int max = 60)
    {
        text ??= "";
        var oneLine = text.ReplaceLineEndings(" ⏎ ");
        return oneLine.Length <= max ? oneLine : oneLine[..max] + "…";
    }
}
