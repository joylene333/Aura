using System.Diagnostics;
using System.Text.Json;
using Aura.Agent.Logging;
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
    ILogger<ComputerUseAgent>? logger = null,
    IScreenOverlay? overlay = null)
{
    private readonly ComputerUseOptions _options = options ?? new ComputerUseOptions();
    private readonly IScreenOverlay _overlay = overlay ?? NullScreenOverlay.Instance;
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger<ComputerUseAgent>.Instance;
    private readonly IComputer _computer = new LoggedComputer(computer, (ILogger?)logger ?? NullLogger<ComputerUseAgent>.Instance);

    private const string OldScreenshotNote = "[Earlier screenshot removed to save space.]";

    /// <param name="request">The task.</param>
    /// <param name="progress">Receives each step as it happens.</param>
    /// <param name="cancellationToken">Stops the task.</param>
    /// <param name="interaction">
    /// How to reach the requester while the task runs. With it, and when the request allows it,
    /// the model gets an ask_user tool for missing values and approvals.
    /// </param>
    public async Task<TaskResult> RunAsync(
        ComputerUseTaskRequest request,
        IProgress<TaskProgress>? progress = null,
        CancellationToken cancellationToken = default,
        IUserInteraction? interaction = null)
    {
        var stopwatch = Stopwatch.StartNew();
        var step = 0;
        long inputTokens = 0, outputTokens = 0;
        var sawUsage = false;

        void Report(ProgressKind kind, string message, string? screenshot = null)
        {
            // The frame on the screen tells the person what Aura is doing right now.
            if (kind == ProgressKind.Action) _overlay.Show(OverlayState.Working(message));
            progress?.Report(new TaskProgress
            {
                TaskId = request.TaskId,
                Step = step,
                Kind = kind,
                Message = message,
                Screenshot = screenshot,
                ScreenshotMediaType = screenshot is null ? null : "image/jpeg",
            });
        }

        // Approval implies questions: the approval itself is a question to the requester.
        var canAsk = interaction is not null && (request.AllowUserInput || request.RequireApproval);

        TaskResult Result(TaskOutcome outcome, string summary)
        {
            var result = new TaskResult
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
            _logger.Log(outcome is TaskOutcome.Failed ? LogLevel.Warning : LogLevel.Information,
                "Task finished: {Outcome} after {Steps} steps in {Duration:mm\\:ss}, {InputTokens} input and {OutputTokens} output tokens. {Summary}",
                outcome, step, result.Duration, result.InputTokens?.ToString() ?? "unknown", result.OutputTokens?.ToString() ?? "unknown",
                Sensitive.Text(summary));
            return result;
        }

        var maxSteps = Math.Clamp(request.MaxSteps ?? _options.DefaultMaxSteps, 1, 500);
        var timeout = request.TimeoutSeconds is > 0 ? TimeSpan.FromSeconds(request.TimeoutSeconds.Value) : _options.DefaultTimeout;

        // The key is masked in the log for exactly as long as this task holds it.
        using var apiKey = LogSecrets.Register(request.Llm.ApiKey);
        using var logScope = _logger.BeginScope("task {TaskId}", request.TaskId);
        using var taskData = LogData.BeginTask();
        LogData.AddJson(request.Data);
        _logger.LogInformation(
            "Task started: {Provider} model {Model}{Endpoint}, application {Application}, up to {MaxSteps} steps and {Timeout:0.#} minutes, " +
            "questions {CanAsk}, approval {Approval}. Instructions {Instructions}. Data {Data}",
            request.Llm.Provider, request.Llm.Model, EndpointHost(request.Llm.Endpoint), request.Application ?? "(none)", maxSteps,
            timeout.TotalMinutes, canAsk ? "on" : "off", request.RequireApproval ? "required" : "off",
            Sensitive.Data(request.Instructions), Sensitive.Data(DescribeData(request.Data)));

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var clock = new PausableTimeout(timeoutCts, timeout);
        var ct = timeoutCts.Token;

        try
        {
            _overlay.Show(OverlayState.Working("Starting…"));
            var scaler = new ScreenScaler(_computer.GetScreenSize(), _options.MaxScreenshotWidth, _options.MaxScreenshotHeight);
            Func<UserInputKind, string, CancellationToken, Task<UserInputReply>>? ask = null;
            if (canAsk)
            {
                ask = async (kind, prompt, token) =>
                {
                    _logger.LogInformation("Asking in the chat ({Kind}): {Question}", kind, Sensitive.Text(prompt));
                    var asked = Stopwatch.StartNew();
                    var shot = CaptureScreen();
                    var askRequest = new UserInputRequest
                    {
                        TaskId = request.TaskId,
                        RequestId = Guid.NewGuid().ToString("N"),
                        Kind = kind,
                        Prompt = prompt,
                        Step = step,
                        Screenshot = Convert.ToBase64String(ImageEncoder.ToJpeg(shot, ReportedSize(shot.Size), _options.ReportedScreenshotJpegQuality)),
                        ScreenshotMediaType = "image/jpeg",
                    };

                    // Waiting for a person does not count against the task's timeout.
                    clock.Pause();
                    _overlay.Show(OverlayState.WaitingForUser(prompt));
                    try
                    {
                        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        waitCts.CancelAfter(_options.MaxUserWait);
                        try
                        {
                            var reply = await interaction!.AskAsync(askRequest, waitCts.Token);
                            LogData.Add(reply.Text);
                            _logger.LogInformation("Reply from the chat after {Seconds:0}s: {Reply}, text {Text}",
                                asked.Elapsed.TotalSeconds, reply.Kind, Sensitive.Data(reply.Text));
                            return reply;
                        }
                        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                        {
                            _logger.LogWarning("Nobody answered in the chat within {Minutes:0} minutes", _options.MaxUserWait.TotalMinutes);
                            throw new TimeoutException(
                                $"Nobody answered in the chat within {_options.MaxUserWait.TotalMinutes:0} minutes.");
                        }
                    }
                    finally
                    {
                        _overlay.Show(OverlayState.Working("Continuing…"));
                        clock.Resume();
                    }
                };
            }

            var tools = new ComputerTools(_computer, scaler, launcher, _options, (kind, message) => Report(kind, message), ask, _logger);

            var agent = agentFactory.Create(request.Llm, new ChatClientAgentOptions
            {
                Name = "Aura",
                Description = "Operates the desktop to complete data-entry tasks.",
                ChatOptions = new ChatOptions
                {
                    Instructions = SystemPrompt.Build(scaler.Scaled, launcher.Applications, canAsk, canAsk && request.RequireApproval),
                    Tools = tools.Create(),
                    // One action per turn: the model must see the result before acting again.
                    AllowMultipleToolCalls = false,
                    ToolMode = ChatToolMode.Auto,
                    MaxOutputTokens = request.Llm.MaxOutputTokens ?? 16_000,
                },
            });

            Report(ProgressKind.Info, $"Started with {request.Llm} on a {scaler.Physical.Width}x{scaler.Physical.Height} screen.");
            _logger.LogInformation("Screen {Width}x{Height}, sent to the model as {ScaledWidth}x{ScaledHeight}",
                scaler.Physical.Width, scaler.Physical.Height, scaler.Scaled.Width, scaler.Scaled.Height);

            if (!string.IsNullOrWhiteSpace(request.Application))
            {
                if (launcher.TryLaunch(request.Application, out var launchMessage))
                {
                    _logger.LogInformation("{Message}", launchMessage);
                    Report(ProgressKind.Info, launchMessage);
                    await Task.Delay(TimeSpan.FromSeconds(3), ct);
                }
                else
                {
                    _logger.LogWarning("{Message}", launchMessage);
                    Report(ProgressKind.Warning, launchMessage);
                }
            }

            var history = new List<ChatMessage> { BuildTaskMessage(request, Screenshot(scaler, Report)) };
            tools.RememberCursor();
            var idleTurns = 0;

            while (true)
            {
                // The caller's token first: its flag is set before linked tokens are cancelled.
                cancellationToken.ThrowIfCancellationRequested();
                ct.ThrowIfCancellationRequested();

                if (step >= maxSteps)
                    return Result(TaskOutcome.Failed, $"Stopped after reaching the limit of {maxSteps} steps.");

                step++;
                var thinking = Stopwatch.StartNew();
                var response = await agent.RunAsync(history, session: null, options: null, ct);
                history.AddRange(response.Messages);

                if (response.Usage is { } usage)
                {
                    sawUsage = true;
                    inputTokens += usage.InputTokenCount ?? 0;
                    outputTokens += usage.OutputTokenCount ?? 0;
                }
                _logger.LogDebug("Step {Step}: the model answered in {Seconds:0.0}s ({InputTokens} input, {OutputTokens} output tokens, finish reason {FinishReason})",
                    step, thinking.Elapsed.TotalSeconds, response.Usage?.InputTokenCount, response.Usage?.OutputTokenCount, response.FinishReason?.Value ?? "none");

                foreach (var text in response.Messages
                             .Where(m => m.Role == ChatRole.Assistant)
                             .Select(m => m.Text)
                             .Where(t => !string.IsNullOrWhiteSpace(t)))
                {
                    _logger.LogInformation("Model: {Thought}", Sensitive.Text(text.Trim()));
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
                    case ToolOutcome.StoppedFromChat:
                        return Result(TaskOutcome.Cancelled, tools.OutcomeMessage!);
                }

                if (response.FinishReason == ChatFinishReason.ContentFilter)
                    return Result(TaskOutcome.Failed, "The model declined to continue (content filter or refusal).");

                CloseDanglingToolCalls(history);

                var actedThisTurn = response.Messages.Any(m => m.Contents.OfType<FunctionCallContent>().Any());
                if (!actedThisTurn)
                {
                    _logger.LogInformation("The model replied without acting ({IdleTurns} in a row)", idleTurns + 1);
                    if (++idleTurns > _options.MaxIdleTurns)
                        return Result(TaskOutcome.Failed, "The model stopped acting without completing the task: " +
                                                          ComputerTools.Abbreviate(response.Text, 300));
                    history.Add(new ChatMessage(ChatRole.User, canAsk
                        ? "Plain replies are not seen by anyone. Continue with the next action using the tools, use ask_user " +
                          "if you need something from the user, call task_complete if everything is done and verified, " +
                          "or task_failed if you cannot proceed."
                        : "No one is available to answer. Continue with the next action using the tools, " +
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
                    Screenshot(scaler, Report),
                ]));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Result(TaskOutcome.Cancelled, "Cancelled.");
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("The task ran out of time ({Minutes:0.#} minutes)", timeout.TotalMinutes);
            return Result(TaskOutcome.Failed, $"Timed out after {timeout.TotalMinutes:0.#} minutes of work.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Task {TaskId} failed", request.TaskId);
            return Result(TaskOutcome.Failed, $"Error: {ex.Message}");
        }
        finally
        {
            _overlay.Hide();
        }
    }

    /// <summary>Captures the screen without Aura's own frame in the picture.</summary>
    private RawScreenshot CaptureScreen()
    {
        using (_overlay.ConcealForCapture())
            return _computer.CaptureScreen();
    }

    private DataContent Screenshot(ScreenScaler scaler, Action<ProgressKind, string, string?> report)
    {
        var timer = Stopwatch.StartNew();
        var raw = CaptureScreen();
        var captured = timer.Elapsed;
        if (_options.ReportScreenshots)
        {
            var jpeg = ImageEncoder.ToJpeg(raw, ReportedSize(raw.Size), _options.ReportedScreenshotJpegQuality);
            report(ProgressKind.Screenshot, "Screen", Convert.ToBase64String(jpeg));
            _logger.LogDebug("Screenshot captured in {CaptureMs:0} ms, {Kilobytes:0} KB sent to the server", captured.TotalMilliseconds, jpeg.Length / 1024.0);
        }
        else
        {
            _logger.LogDebug("Screenshot captured in {CaptureMs:0} ms", captured.TotalMilliseconds);
        }
        return new DataContent(ImageEncoder.ToPng(raw, scaler.Scaled), "image/png");
    }

    private static string EndpointHost(string? endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ? $" at {uri.Host}" : "";

    private static string? DescribeData(JsonElement? data) =>
        data is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } d ? d.GetRawText() : null;

    private ScreenSize ReportedSize(ScreenSize physical) =>
        new ScreenScaler(physical, _options.ReportedScreenshotMaxWidth, int.MaxValue).Scaled;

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

/// <summary>A timeout that can be paused, so time spent waiting for a person is not counted.</summary>
internal sealed class PausableTimeout
{
    private readonly CancellationTokenSource _cts;
    private readonly Stopwatch _running = new();
    private readonly Lock _gate = new();
    private TimeSpan _remaining;
    private int _pauses;

    public PausableTimeout(CancellationTokenSource cts, TimeSpan timeout)
    {
        _cts = cts;
        _remaining = timeout;
        _cts.CancelAfter(timeout);
        _running.Start();
    }

    public void Pause()
    {
        lock (_gate)
        {
            if (_pauses++ > 0) return;
            _running.Stop();
            _remaining -= _running.Elapsed;
            _running.Reset();
            if (!_cts.IsCancellationRequested) _cts.CancelAfter(Timeout.InfiniteTimeSpan);
        }
    }

    public void Resume()
    {
        lock (_gate)
        {
            if (--_pauses > 0) return;
            if (!_cts.IsCancellationRequested)
                _cts.CancelAfter(_remaining > TimeSpan.Zero ? _remaining : TimeSpan.FromMilliseconds(1));
            _running.Start();
        }
    }
}
