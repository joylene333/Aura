using System.Text.Json;
using FlowDesk.Agent.Tools;
using FlowDesk.Contracts;
using Microsoft.Extensions.AI;

namespace FlowDesk.Agent.Tests;

/// <summary>
/// A model (often a smaller one) calls a tool with an argument missing, misnamed or of the wrong kind. Each such call
/// is answered with what the tool needs, and the task goes on, on Windows, a Mac and Linux. Before, three in a row
/// ended the task with "The arguments dictionary is missing a value for the required parameter".
/// </summary>
public class BadToolCallTests
{
    public static TheoryData<DesktopPlatform> Platforms => [DesktopPlatform.Windows, DesktopPlatform.MacOS, DesktopPlatform.Linux];

    private static LlmSettings Llm => new() { Provider = LlmProviders.OpenAICompatible, Model = "test-model", ApiKey = "" };

    private static async Task<(TaskResult Result, List<string> Answers, FakeComputer Screen, List<TaskProgress> Progress)> Run(
        DesktopPlatform platform, IUiAutomation? ui, params Func<ChatResponse>[] calls)
    {
        var model = new ScriptedChatClient(calls);
        var screen = new FakeComputer(1280, 800);
        var options = new ComputerUseOptions { Platform = platform, SettleDelay = TimeSpan.Zero, TypingDelay = TimeSpan.Zero, VerifyCompletion = false };
        var agent = new ComputerUseAgent(screen, new FakeAgentFactory(model), new NoAppsLauncher(), options, uiAutomation: ui);
        var progress = new List<TaskProgress>();
        var result = await agent.RunAsync(new ComputerUseTaskRequest { TaskId = "bad", Instructions = "Play the game.", Llm = Llm },
            new SyncProgress<TaskProgress>(progress.Add));
        var answers = model.Requests[^1].SelectMany(m => m.Contents.OfType<FunctionResultContent>()).Select(r => r.Result?.ToString() ?? "").ToList();
        return (result, answers, screen, progress);
    }

    private static Func<ChatResponse> Done => ScriptedChatClient.Call("task_complete", new() { ["summary"] = "Done." });

    [Fact]
    public async Task A_control_tool_without_its_number_is_answered_and_the_task_goes_on()
    {
        var ui = new FakeUiAutomation();
        var (result, answers, _, progress) = await Run(DesktopPlatform.Windows, ui,
            ScriptedChatClient.Call("press_control", new()),
            ScriptedChatClient.Call("press_control", new() { ["id"] = 5 }),
            ScriptedChatClient.Call("set_field", new() { ["text"] = "Ada" }),
            ScriptedChatClient.Call("press_control", new() { ["control"] = 5 }),
            Done);

        Assert.Equal(TaskOutcome.Succeeded, result.Outcome);
        Assert.Equal(["press 5"], ui.Calls);
        Assert.StartsWith("Nothing was done: press_control needs \"control\", which the call did not give. press_control takes: " +
                          "control (required, a whole number): The control's number in the latest control list.", answers[0]);
        Assert.StartsWith("Nothing was done: press_control needs \"control\", which the call did not give (it gave \"id\").", answers[1]);
        Assert.StartsWith("Nothing was done: set_field needs \"control\", which the call did not give (it gave \"text\").", answers[2]);
        Assert.Contains("set_field takes: control (required, a whole number)", answers[2]);
        Assert.Contains("text (required, text): The exact text to enter.", answers[2]);
        Assert.StartsWith("Done: press 5", answers[3]);
        // Each bad call is a step of its own, with a fresh screenshot, and is shown in the step log.
        Assert.Equal(5, result.StepsTaken);
        Assert.Equal(3, progress.Count(p => p.Kind == ProgressKind.Warning && p.Message.Contains("incorrectly")));
    }

    [Theory]
    [MemberData(nameof(Platforms))]
    public async Task A_click_with_a_coordinate_missing_or_unreadable_does_nothing_and_says_why(DesktopPlatform platform)
    {
        var (result, answers, screen, _) = await Run(platform, null,
            ScriptedChatClient.Call("click", new() { ["x"] = 100 }),
            ScriptedChatClient.Call("click", new() { ["x"] = 100, ["y"] = JsonDocument.Parse("\"top\"").RootElement }),
            ScriptedChatClient.Call("click", new() { ["x"] = 100, ["y"] = 200 }),
            Done);

        Assert.Equal(TaskOutcome.Succeeded, result.Outcome);
        Assert.Equal(["click Left 100,200 x1"], screen.Actions);
        Assert.StartsWith("Nothing was done: click needs \"y\", which the call did not give (it gave \"x\").", answers[0]);
        Assert.StartsWith("Nothing was done: the arguments of click could not be read (", answers[1]);
        Assert.Contains("click takes: x (required, a whole number): X coordinate in screenshot pixels.", answers[1]);
    }

    [Fact]
    public async Task A_model_that_keeps_calling_wrongly_is_stopped_by_the_stuck_check_not_by_an_error()
    {
        var calls = Enumerable.Range(0, 10).Select(_ => ScriptedChatClient.Call("click", new() { ["x"] = 100 })).ToArray();
        var (result, _, _, _) = await Run(DesktopPlatform.Windows, null, calls);

        Assert.Equal(TaskOutcome.Failed, result.Outcome);
        Assert.StartsWith("FlowDesk seems stuck", result.Summary);
        Assert.DoesNotContain("arguments dictionary", result.Summary);
    }

    [Fact]
    public void The_parameters_are_described_from_the_schema()
    {
        var schema = JsonDocument.Parse("""
            {"type":"object","properties":{"keys":{"description":"Key names.","type":"string"},"repeat":{"type":"integer"}},"required":["keys"]}
            """).RootElement;
        Assert.Equal("press_keys takes: keys (required, text): Key names.; repeat (a whole number).", ToolCalls.Parameters("press_keys", schema));
        Assert.Equal(["keys"], ToolCalls.Missing(schema, new AIFunctionArguments { ["repeat"] = 2 }));
        Assert.Equal(["keys"], ToolCalls.Missing(schema, new AIFunctionArguments { ["keys"] = null }));
        Assert.Empty(ToolCalls.Missing(schema, new AIFunctionArguments { ["keys"] = "enter" }));
    }
}
