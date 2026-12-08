using System.Text.Json;
using FlowDesk.Contracts;
using Microsoft.Extensions.AI;

namespace FlowDesk.Agent.Tests;

internal sealed class FakeInteraction(Func<UserInputRequest, UserInputReply> answer, TimeSpan? delay = null) : IUserInteraction
{
    public List<UserInputRequest> Asked { get; } = [];

    public async Task<UserInputReply> AskAsync(UserInputRequest request, CancellationToken cancellationToken)
    {
        Asked.Add(request);
        if (delay is { } d) await Task.Delay(d, cancellationToken);
        return answer(request);
    }
}

public class UserInteractionTests
{
    private static readonly ComputerUseOptions FastOptions = new()
    {
        SettleDelay = TimeSpan.Zero,
        TypingDelay = TimeSpan.Zero,
    };

    private static ComputerUseTaskRequest Request(bool allowInput = true, bool approval = false, int? timeoutSeconds = null) => new()
    {
        TaskId = "t1",
        Instructions = "Enter the customer and save.",
        Data = JsonDocument.Parse("""{"name":"Ada"}""").RootElement,
        Llm = new LlmSettings { Provider = LlmProviders.Anthropic, Model = "claude-opus-5-5", ApiKey = "k" },
        AllowUserInput = allowInput,
        RequireApproval = approval,
        TimeoutSeconds = timeoutSeconds,
    };

    private static UserInputReply Reply(UserInputRequest r, UserReplyKind kind, string? text = null) =>
        new() { TaskId = r.TaskId, RequestId = r.RequestId, Kind = kind, Text = text };

    private static IReadOnlyList<string> ToolNames(ScriptedChatClient model) =>
        model.LastOptions!.Tools!.Select(t => t.Name).ToList();

    [Fact]
    public async Task Approval_is_relayed_with_a_screenshot_and_the_answer_goes_back_to_the_model()
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("ask_user", new() { ["question"] = "Save customer Ada?", ["kind"] = "approval" }),
            ScriptedChatClient.Call("press_keys", new() { ["keys"] = "ctrl+s" }),
            ScriptedChatClient.Call("task_complete", new() { ["summary"] = "Saved." }));
        var interaction = new FakeInteraction(r => Reply(r, UserReplyKind.Approved));
        var computer = new FakeComputer(1280, 800);
        var agent = new ComputerUseAgent(computer, new FakeAgentFactory(model), new NoAppsLauncher(), FastOptions);

        var result = await agent.RunAsync(Request(approval: true), interaction: interaction);

        Assert.Equal(TaskOutcome.Succeeded, result.Outcome);
        var asked = Assert.Single(interaction.Asked);
        Assert.Equal(UserInputKind.Approval, asked.Kind);
        Assert.Equal("Save customer Ada?", asked.Prompt);
        Assert.Equal("image/jpeg", asked.ScreenshotMediaType);
        Assert.NotEmpty(Convert.FromBase64String(asked.Screenshot!));

        var toolResult = model.Requests[1].SelectMany(m => m.Contents).OfType<FunctionResultContent>().Last();
        Assert.StartsWith("The user approved.", toolResult.Result?.ToString());
        Assert.Contains("ask_user", ToolNames(model));
        Assert.Contains("Approval is required", model.LastOptions!.Instructions);
        Assert.Equal(["keys Control+S"], computer.Actions);
    }

    [Fact]
    public async Task Answers_and_rejections_reach_the_model_as_text()
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("ask_user", new() { ["question"] = "Which branch code?" }),
            ScriptedChatClient.Call("ask_user", new() { ["question"] = "Save?", ["kind"] = "approval" }),
            ScriptedChatClient.Call("task_failed", new() { ["reason"] = "Not approved." }));
        var replies = new Queue<Func<UserInputRequest, UserInputReply>>([
            r => Reply(r, UserReplyKind.Answered, "BR-07"),
            r => Reply(r, UserReplyKind.Rejected, "wrong address"),
        ]);
        var interaction = new FakeInteraction(r => replies.Dequeue()(r));
        var agent = new ComputerUseAgent(new FakeComputer(1280, 800), new FakeAgentFactory(model), new NoAppsLauncher(), FastOptions);

        var result = await agent.RunAsync(Request(), interaction: interaction);

        Assert.Equal(TaskOutcome.Failed, result.Outcome);
        var results = model.Requests[2].SelectMany(m => m.Contents).OfType<FunctionResultContent>().Select(r => r.Result?.ToString()).ToList();
        Assert.Contains(results, r => r!.StartsWith("The user answered: BR-07."));
        Assert.Contains(results, r => r!.StartsWith("The user did NOT approve") && r.Contains("wrong address"));
        Assert.Equal(UserInputKind.Question, interaction.Asked[0].Kind);
    }

    [Fact]
    public async Task Dismissing_the_question_stops_the_task()
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("ask_user", new() { ["question"] = "Continue?" }),
            ScriptedChatClient.Call("click", new() { ["x"] = 1, ["y"] = 1 }));
        var interaction = new FakeInteraction(r => Reply(r, UserReplyKind.Dismissed));
        var computer = new FakeComputer(1280, 800);
        var agent = new ComputerUseAgent(computer, new FakeAgentFactory(model), new NoAppsLauncher(), FastOptions);

        var result = await agent.RunAsync(Request(), interaction: interaction);

        Assert.Equal(TaskOutcome.Cancelled, result.Outcome);
        Assert.StartsWith("Stopped from the chat", result.Summary);
        Assert.Empty(computer.Actions);
        Assert.Single(model.Requests);
    }

    [Fact]
    public async Task Ask_user_is_not_offered_without_permission_or_without_a_channel()
    {
        foreach (var (request, interaction) in new (ComputerUseTaskRequest, IUserInteraction?)[]
                 {
                     (Request(allowInput: false), new FakeInteraction(r => Reply(r, UserReplyKind.Approved))),
                     (Request(allowInput: true), null),
                 })
        {
            var model = new ScriptedChatClient(ScriptedChatClient.Call("task_complete", new() { ["summary"] = "ok" }));
            var agent = new ComputerUseAgent(new FakeComputer(1280, 800), new FakeAgentFactory(model), new NoAppsLauncher(), FastOptions);

            await agent.RunAsync(request, interaction: interaction);

            Assert.DoesNotContain("ask_user", ToolNames(model));
            Assert.Contains("Nobody can answer questions", model.LastOptions!.Instructions);
        }
    }

    [Fact]
    public async Task Time_spent_waiting_for_the_user_does_not_count_against_the_timeout()
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("ask_user", new() { ["question"] = "Which code?" }),
            ScriptedChatClient.Call("task_complete", new() { ["summary"] = "ok" }));
        var interaction = new FakeInteraction(r => Reply(r, UserReplyKind.Answered, "A1"), delay: TimeSpan.FromSeconds(2.5));
        var agent = new ComputerUseAgent(new FakeComputer(1280, 800), new FakeAgentFactory(model), new NoAppsLauncher(), FastOptions);

        var result = await agent.RunAsync(Request(timeoutSeconds: 2), interaction: interaction);

        Assert.Equal(TaskOutcome.Succeeded, result.Outcome);
    }

    [Fact]
    public async Task No_answer_within_the_wait_limit_fails_the_task()
    {
        var model = new ScriptedChatClient(ScriptedChatClient.Call("ask_user", new() { ["question"] = "Which code?" }));
        var interaction = new FakeInteraction(r => Reply(r, UserReplyKind.Answered, "late"), delay: TimeSpan.FromSeconds(30));
        var options = new ComputerUseOptions { SettleDelay = TimeSpan.Zero, MaxUserWait = TimeSpan.FromMilliseconds(200) };
        var agent = new ComputerUseAgent(new FakeComputer(1280, 800), new FakeAgentFactory(model), new NoAppsLauncher(), options);

        var result = await agent.RunAsync(Request(), interaction: interaction);

        Assert.Equal(TaskOutcome.Failed, result.Outcome);
        Assert.StartsWith("Nobody answered in the chat", result.Summary);
    }

    [Fact]
    public async Task Screenshots_are_reported_each_step_when_enabled()
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("click", new() { ["x"] = 1, ["y"] = 1 }),
            ScriptedChatClient.Call("task_complete", new() { ["summary"] = "ok" }));
        var progress = new List<TaskProgress>();
        var options = new ComputerUseOptions { SettleDelay = TimeSpan.Zero, ReportScreenshots = true, ReportedScreenshotMaxWidth = 640 };
        var agent = new ComputerUseAgent(new FakeComputer(2560, 1600), new FakeAgentFactory(model), new NoAppsLauncher(), options);

        await agent.RunAsync(Request(allowInput: false), new SyncProgress<TaskProgress>(progress.Add));

        var shots = progress.Where(p => p.Kind == ProgressKind.Screenshot).ToList();
        Assert.Equal([0, 1], shots.Select(s => s.Step));
        Assert.All(shots, s => Assert.Equal("image/jpeg", s.ScreenshotMediaType));

        using var bitmap = SkiaSharp.SKBitmap.Decode(Convert.FromBase64String(shots[0].Screenshot!));
        Assert.Equal((640, 400), (bitmap.Width, bitmap.Height));
    }
}
