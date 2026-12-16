using System.Text.Json;
using FlowDesk.Contracts;
using Microsoft.Extensions.AI;

namespace FlowDesk.Agent.Tests;

public class ComputerUseAgentTests
{
    private static readonly ComputerUseOptions FastOptions = new()
    {
        SettleDelay = TimeSpan.Zero,
        TypingDelay = TimeSpan.Zero,
    };

    private static ComputerUseTaskRequest Request(int? maxSteps = null) => new()
    {
        TaskId = "t1",
        Instructions = "Open the customer screen and enter the customer.",
        Data = JsonDocument.Parse("""{"name":"Ada Lovelace","email":"ada@example.com"}""").RootElement,
        Llm = new LlmSettings { Provider = LlmProviders.Anthropic, Model = "claude-opus-5-5", ApiKey = "secret-key" },
        MaxSteps = maxSteps,
    };

    [Fact]
    public async Task Runs_actions_until_task_complete_and_scales_coordinates()
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("click", new() { ["x"] = 640, ["y"] = 400 }, say: "Opening the customer form."),
            ScriptedChatClient.Call("type_text", new() { ["text"] = "Ada Lovelace", ["x"] = 100, ["y"] = 50 }),
            ScriptedChatClient.Call("press_keys", new() { ["keys"] = "ctrl+s" }),
            ScriptedChatClient.Call("task_complete", new() { ["summary"] = "Saved customer Ada Lovelace." }));
        var computer = new FakeComputer(2560, 1600);
        var progress = new List<TaskProgress>();
        var agent = new ComputerUseAgent(computer, new FakeAgentFactory(model), new NoAppsLauncher(), FastOptions);

        var result = await agent.RunAsync(Request(), new SyncProgress<TaskProgress>(progress.Add));

        Assert.Equal(TaskOutcome.Succeeded, result.Outcome);
        Assert.Equal("Saved customer Ada Lovelace.", result.Summary);
        Assert.Equal(4, result.StepsTaken);
        Assert.Equal(500, result.InputTokens); // four turns plus the completion check

        // 2560x1600 is shown to the model as 1280x800, so every coordinate doubles.
        Assert.Equal(
            ["click Left 1280,800 x1", "click Left 200,100 x1", "type Ada Lovelace", "keys Control+S"],
            computer.Actions);

        Assert.Contains(progress, p => p.Kind == ProgressKind.Thought && p.Message == "Opening the customer form.");
        Assert.Contains(progress, p => p.Kind == ProgressKind.Action && p.Message.StartsWith("Typed \"Ada Lovelace\""));
        Assert.DoesNotContain(progress, p => p.Message.Contains("secret-key"));
    }

    [Fact]
    public async Task Each_turn_after_an_action_carries_a_fresh_screenshot_and_answers_every_tool_call()
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("click", new() { ["x"] = 10, ["y"] = 10 }),
            ScriptedChatClient.Call("task_complete", new() { ["summary"] = "ok" }));
        var computer = new FakeComputer(1280, 800);
        var agent = new ComputerUseAgent(computer, new FakeAgentFactory(model), new NoAppsLauncher(), FastOptions);

        await agent.RunAsync(Request());

        Assert.Equal(2, model.Requests.Count); // the click ended the turn instead of looping inside the agent
        var second = model.Requests[1];
        var calls = second.SelectMany(m => m.Contents.OfType<FunctionCallContent>()).Select(c => c.CallId).ToList();
        var results = second.SelectMany(m => m.Contents.OfType<FunctionResultContent>()).Select(r => r.CallId).ToList();
        Assert.Equal(calls, results);
        Assert.Equal(ChatRole.User, second[^1].Role);
        Assert.Contains(second[^1].Contents, c => c is DataContent d && d.MediaType == "image/png");
        Assert.Equal(3, computer.Captures); // the task, after the click, and the completion check
    }

    [Fact]
    public async Task Asks_for_one_action_per_turn_and_sends_the_system_prompt()
    {
        var model = new ScriptedChatClient(ScriptedChatClient.Call("task_complete", new() { ["summary"] = "ok" }));
        var factory = new FakeAgentFactory(model);
        var agent = new ComputerUseAgent(new FakeComputer(), factory, new NoAppsLauncher(), FastOptions);

        await agent.RunAsync(Request());

        Assert.False(factory.Options!.ChatOptions!.AllowMultipleToolCalls);
        Assert.Contains("1280x800", factory.Options.ChatOptions.Instructions);
        Assert.DoesNotContain(factory.Options.ChatOptions.Tools!, t => t.Name == "open_application");
        Assert.Contains("ada@example.com", model.Requests[0][^1].Text);
    }

    [Fact]
    public async Task Stops_when_the_user_moves_the_mouse()
    {
        FakeComputer? computer = null;
        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("click", new() { ["x"] = 100, ["y"] = 100 }),
            () =>
            {
                computer!.Cursor = new ScreenPoint(900, 700); // the person grabs the mouse while the model thinks
                return ScriptedChatClient.Call("click", new() { ["x"] = 200, ["y"] = 200 })();
            });
        computer = new FakeComputer(1280, 800);
        var agent = new ComputerUseAgent(computer, new FakeAgentFactory(model), new NoAppsLauncher(), FastOptions);

        var result = await agent.RunAsync(Request());

        Assert.Equal(TaskOutcome.InterruptedByUser, result.Outcome);
        Assert.Single(computer.Actions);
    }

    [Fact]
    public async Task Fails_at_the_step_limit()
    {
        var steps = Enumerable.Range(0, 10).Select(_ => ScriptedChatClient.Call("wait", new() { ["seconds"] = 1 })).ToArray();
        var agent = new ComputerUseAgent(new FakeComputer(), new FakeAgentFactory(new ScriptedChatClient(steps)), new NoAppsLauncher(),
            new ComputerUseOptions { SettleDelay = TimeSpan.Zero });

        var result = await agent.RunAsync(Request(maxSteps: 2));

        Assert.Equal(TaskOutcome.Failed, result.Outcome);
        Assert.Contains("limit of 2 steps", result.Summary);
    }

    [Fact]
    public async Task Fails_after_the_model_keeps_talking_without_acting()
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.Say("Which customer?"), ScriptedChatClient.Say("Please tell me."),
            ScriptedChatClient.Say("Still waiting."), ScriptedChatClient.Say("Hello?"));
        var agent = new ComputerUseAgent(new FakeComputer(), new FakeAgentFactory(model), new NoAppsLauncher(), FastOptions);

        var result = await agent.RunAsync(Request());

        Assert.Equal(TaskOutcome.Failed, result.Outcome);
        Assert.Equal(4, model.Requests.Count);
        Assert.Contains("No one is available", model.Requests[1][^2].Text);
    }

    [Fact]
    public async Task Reports_cancellation()
    {
        using var cts = new CancellationTokenSource();
        var model = new ScriptedChatClient(() => { cts.Cancel(); return ScriptedChatClient.Call("click", new() { ["x"] = 1, ["y"] = 1 })(); });
        var agent = new ComputerUseAgent(new FakeComputer(), new FakeAgentFactory(model), new NoAppsLauncher(), FastOptions);

        var result = await agent.RunAsync(Request(), cancellationToken: cts.Token);

        Assert.Equal(TaskOutcome.Cancelled, result.Outcome);
    }

    [Fact]
    public async Task Rejects_out_of_bounds_coordinates_without_acting()
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("click", new() { ["x"] = 5000, ["y"] = 10 }),
            ScriptedChatClient.Call("task_failed", new() { ["reason"] = "gave up" }));
        var computer = new FakeComputer(1280, 800);
        var agent = new ComputerUseAgent(computer, new FakeAgentFactory(model), new NoAppsLauncher(), FastOptions);

        var result = await agent.RunAsync(Request());

        Assert.Equal(TaskOutcome.Failed, result.Outcome);
        Assert.Empty(computer.Actions);
        var toolResult = model.Requests[1].SelectMany(m => m.Contents.OfType<FunctionResultContent>()).Single();
        Assert.Contains("outside the screenshot", toolResult.Result?.ToString());
    }

    [Fact]
    public void Trims_old_screenshots_when_configured()
    {
        var agent = new ComputerUseAgent(new FakeComputer(), new FakeAgentFactory(new ScriptedChatClient()), new NoAppsLauncher(),
            new ComputerUseOptions { KeepRecentScreenshots = 1 });
        ChatMessage Shot() => new(ChatRole.User, [new TextContent("s"), new DataContent(new byte[] { 1 }, "image/png")]);
        var history = new List<ChatMessage> { Shot(), Shot(), Shot() };

        // Fewer than kept + 3: left alone, so the conversation's start stays the same for a caching model server.
        agent.TrimOldScreenshots(history);
        Assert.Equal(3, history.Count(m => m.Contents.OfType<DataContent>().Any()));

        history.Add(Shot());
        agent.TrimOldScreenshots(history);
        Assert.Equal(1, history.Count(m => m.Contents.OfType<DataContent>().Any()));
        Assert.IsType<DataContent>(history[3].Contents[1]);
    }

    [Fact]
    public void Keeps_the_latest_three_screenshots_by_default()
    {
        Assert.Equal(3, new ComputerUseOptions().KeepRecentScreenshots);
    }

}
