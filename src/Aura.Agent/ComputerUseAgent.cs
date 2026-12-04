using System.Diagnostics;
using System.Text.Json;
using Aura.Agent.Tools;
using Aura.Contracts;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aura.Agent;

/// <summary>
/// Runs one computer-use task: screenshot, ask the model, perform the action it picks, repeat,
/// until the model calls task_complete or task_failed, a limit is hit, or the run is cancelled.
/// </summary>
public sealed class ComputerUseAgent(
    IComputer computer,
    IAgentFactory agentFactory,
    IApplicationLauncher launcher,
    ComputerUseOptions? options = null,
    ILogger<ComputerUseAgent>? logger = null)
{
    private readonly ComputerUseOptions _options = options ?? new ComputerUseOptions();
    private readonly ILogger _logger = logger ?? NullLogger<ComputerUseAgent>.Instance;

    private const string OldScreenshotNote = "[Earlier screenshot removed to save space.]";

    public async Task<TaskResult> RunAsync(
        ComputerUseTaskRequest request,
        IProgress<TaskProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        var step = 0;
        long inputTokens = 0, outputTokens = 0;
        var sawUsage = false;

        void Report(ProgressKind kind, string message) =>
            progress?.Report(new TaskProgress { TaskId = request.TaskId, Step = step, Kind = kind, Message = message });

        TaskResult Result(TaskOutcome outcome, string summary) => new()
        {
            TaskId = request.TaskId,
            Outcome = outcome,
            Summary = summary,
            StepsTaken = step,
            Duration = stopwatch.Elapsed,
            InputTokens = sawUsage ? inputTokens : null,
            OutputTokens = sawUsage ? outputTokens : null,
            Metadata = request.Metadata,
        };

        var maxSteps = Math.Clamp(request.MaxSteps ?? _options.DefaultMaxSteps, 1, 500);
        var timeout = request.TimeoutSeconds is > 0 ? TimeSpan.FromSeconds(request.TimeoutSeconds.Value) : _options.DefaultTimeout;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        var ct = timeoutCts.Token;

        try
        {
            var scaler = new ScreenScaler(computer.GetScreenSize(), _options.MaxScreenshotWidth, _options.MaxScreenshotHeight);
            var tools = new ComputerTools(computer, scaler, launcher, _options, Report);

            var agent = agentFactory.Create(request.Llm, new ChatClientAgentOptions
            {
                Name = "Aura",
                Description = "Operates the desktop to complete data-entry tasks.",
                ChatOptions = new ChatOptions
                {
                    Instructions = SystemPrompt.Build(scaler.Scaled, launcher.Applications),
                    Tools = tools.Create(),
                    // One action per turn: the model must see the result before acting again.
                    AllowMultipleToolCalls = false,
                    ToolMode = ChatToolMode.Auto,
                    MaxOutputTokens = request.Llm.MaxOutputTokens ?? 16_000,
                },
            });

            Report(ProgressKind.Info, $"Started with {request.Llm} on a {scaler.Physical.Width}x{scaler.Physical.Height} screen.");

            if (!string.IsNullOrWhiteSpace(request.Application))
            {
                if (launcher.TryLaunch(request.Application, out var launchMessage))
                {
                    Report(ProgressKind.Info, launchMessage);
                    await Task.Delay(TimeSpan.FromSeconds(3), ct);
                }
                else
                {
                    Report(ProgressKind.Warning, launchMessage);
                }
            }

            var history = new List<ChatMessage> { BuildTaskMessage(request, Screenshot(scaler)) };
            tools.RememberCursor();
            var idleTurns = 0;

            while (true)
            {
                ct.ThrowIfCancellationRequested();

                if (step >= maxSteps)
                    return Result(TaskOutcome.Failed, $"Stopped after reaching the limit of {maxSteps} steps.");

                step++;
                var response = await agent.RunAsync(history, session: null, options: null, ct);
                history.AddRange(response.Messages);

                if (response.Usage is { } usage)
                {
                    sawUsage = true;
                    inputTokens += usage.InputTokenCount ?? 0;
                    outputTokens += usage.OutputTokenCount ?? 0;
                }

                foreach (var text in response.Messages
                             .Where(m => m.Role == ChatRole.Assistant)
                             .Select(m => m.Text)
                             .Where(t => !string.IsNullOrWhiteSpace(t)))
                {
                    Report(ProgressKind.Thought, text.Trim());
                }

                switch (tools.Outcome)
                {
                    case ToolOutcome.Completed:
                        return Result(TaskOutcome.Succeeded, tools.OutcomeMessage ?? "Done.");
                    case ToolOutcome.Failed:
                        return Result(TaskOutcome.Failed, tools.OutcomeMessage ?? "The agent could not finish the task.");
                    case ToolOutcome.UserTookOver:
                        return Result(TaskOutcome.InterruptedByUser, tools.OutcomeMessage!);
                }

                if (response.FinishReason == ChatFinishReason.ContentFilter)
                    return Result(TaskOutcome.Failed, "The model declined to continue (content filter or refusal).");

                CloseDanglingToolCalls(history);

                var actedThisTurn = response.Messages.Any(m => m.Contents.OfType<FunctionCallContent>().Any());
                if (!actedThisTurn)
                {
                    if (++idleTurns > _options.MaxIdleTurns)
                        return Result(TaskOutcome.Failed, "The model stopped acting without completing the task: " +
                                                          ComputerTools.Abbreviate(response.Text, 300));
                    history.Add(new ChatMessage(ChatRole.User,
                        "No one is available to answer. Continue with the next action using the tools, " +
                        "call task_complete if everything is done and verified, or task_failed if you cannot proceed."));
                }
                else
                {
                    idleTurns = 0;
                }

                TrimOldScreenshots(history);
                history.Add(new ChatMessage(ChatRole.User,
                [
                    new TextContent($"Screenshot after step {step}:"),
                    Screenshot(scaler),
                ]));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Result(TaskOutcome.Cancelled, "Cancelled.");
        }
        catch (OperationCanceledException)
        {
            return Result(TaskOutcome.Failed, $"Timed out after {timeout.TotalMinutes:0.#} minutes.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Task {TaskId} failed", request.TaskId);
            return Result(TaskOutcome.Failed, $"Error: {ex.Message}");
        }
    }

    private DataContent Screenshot(ScreenScaler scaler)
    {
        var raw = computer.CaptureScreen();
        return new DataContent(ImageEncoder.ToPng(raw, scaler.Scaled), "image/png");
    }

    private static ChatMessage BuildTaskMessage(ComputerUseTaskRequest request, DataContent screenshot)
    {
        var data = request.Data is { ValueKind: not JsonValueKind.Undefined and not JsonValueKind.Null } d
            ? JsonSerializer.Serialize(d, new JsonSerializerOptions { WriteIndented = true })
            : "(none)";

        var text = $"""
            Task
            {request.Instructions.Trim()}

            Data to enter (JSON)
            {data}

            Here is the current screen. Start with the first action.
            """;

        return new ChatMessage(ChatRole.User, [new TextContent(text), screenshot]);
    }

    /// <summary>
    /// If a turn was cut short after a tool call without a result, add one so the next request is
    /// valid for every provider (each tool call must be answered).
    /// </summary>
    internal static void CloseDanglingToolCalls(List<ChatMessage> history)
    {
        var answered = history.SelectMany(m => m.Contents.OfType<FunctionResultContent>()).Select(r => r.CallId).ToHashSet();
        var dangling = history.SelectMany(m => m.Contents.OfType<FunctionCallContent>())
            .Where(c => !answered.Contains(c.CallId))
            .Select(c => (AIContent)new FunctionResultContent(c.CallId, "Not executed: only one action is performed per turn."))
            .ToList();

        if (dangling.Count > 0)
            history.Add(new ChatMessage(ChatRole.Tool, dangling));
    }

    internal void TrimOldScreenshots(List<ChatMessage> history)
    {
        if (_options.KeepRecentScreenshots <= 0) return;

        var withImages = history.Where(m => m.Contents.OfType<DataContent>().Any(c => c.HasTopLevelMediaType("image"))).ToList();
        foreach (var message in withImages.Take(Math.Max(0, withImages.Count - _options.KeepRecentScreenshots)))
        {
            for (var i = 0; i < message.Contents.Count; i++)
            {
                if (message.Contents[i] is DataContent dc && dc.HasTopLevelMediaType("image"))
                    message.Contents[i] = new TextContent(OldScreenshotNote);
            }
        }
    }
}
