using FlowDesk.Contracts;
using Microsoft.Extensions.AI;

namespace FlowDesk.Agent.Tests;

/// <summary>A control is taken by its number and its name: a number from an earlier list may belong to something else now.</summary>
public class ControlNameTests
{
    private static readonly ScreenRect Somewhere = new(100, 100, 80, 20);

    private static async Task<(FakeUiAutomation Ui, List<string> Answers)> RunAsync(params Func<ChatResponse>[] calls)
    {
        var ui = new FakeUiAutomation();
        ui.Controls.Clear();
        ui.Controls.AddRange(
            [
                FakeUiAutomation.Control(1, "Button", "Back to Inbox", Somewhere, UiControlAbilities.Invoke),
                FakeUiAutomation.Control(2, "Button", "New Tab", Somewhere, UiControlAbilities.Invoke),
                FakeUiAutomation.Control(3, "Button", "Delete", Somewhere, UiControlAbilities.Invoke),
                FakeUiAutomation.Control(4, "Button", "Delete", Somewhere, UiControlAbilities.Invoke),
                FakeUiAutomation.Control(5, "Button", "", Somewhere, UiControlAbilities.Invoke),
                FakeUiAutomation.Control(6, "Edit", "City", Somewhere, UiControlAbilities.SetValue, value: ""),
                FakeUiAutomation.Control(7, "Edit", "Name", Somewhere, UiControlAbilities.SetValue, value: ""),
                FakeUiAutomation.Control(8, "Link", "Report for October - Thank you for your patience. Here is t…", Somewhere, UiControlAbilities.Invoke),
            ]);
        var model = new ScriptedChatClient([.. calls, ScriptedChatClient.Call("task_failed", new() { ["reason"] = "enough" })]);
        await new ComputerUseAgent(new FakeComputer(), new FakeAgentFactory(model), new FakeLauncher(),
            new ComputerUseOptions { SettleDelay = TimeSpan.Zero, TypingDelay = TimeSpan.Zero, RepeatCheck = false }, uiAutomation: ui).RunAsync(new ComputerUseTaskRequest
            {
                TaskId = "name-1", Instructions = "Open the second mail.",
                Llm = new LlmSettings { Provider = LlmProviders.OpenAICompatible, Model = "test-model", ApiKey = "", Endpoint = "http://model-server:11434/v1" },
            });
        var answers = model.Requests[^1].SelectMany(m => m.Contents.OfType<FunctionResultContent>()).Select(r => $"{r.Result}").ToList();
        return (ui, answers);
    }

    private static Func<ChatResponse> Press(int control, string? name) =>
        ScriptedChatClient.Call("press_control", name is null ? new() { ["control"] = control } : new() { ["control"] = control, ["name"] = name });

    [Theory]
    [InlineData(1, "Back to Inbox")]
    [InlineData(1, "back to  inbox")]
    [InlineData(1, "Back")]                        // part of the name
    [InlineData(1, "\"Back to Inbox\" button")]
    [InlineData(2, "Button")]                      // only its kind
    [InlineData(2, null)]
    [InlineData(2, "")]
    [InlineData(5, "Archive")]                     // the list has no name for it
    [InlineData(8, "Report for October")]
    [InlineData(8, "Report for October - Thank you for your patience. Here is t")]
    public async Task A_number_with_its_name_or_without_one_works_as_before(int control, string? name) =>
        Assert.Equal([$"press {control}"], (await RunAsync(Press(control, name))).Ui.Calls);

    [Fact]
    public async Task A_number_from_an_earlier_list_presses_nothing_else()
    {
        var (ui, answers) = await RunAsync(Press(2, "Parking next week"));
        Assert.Empty(ui.Calls);
        Assert.Contains(answers, a => a.Contains("[2] is now Button \"New Tab\", not \"Parking next week\", which is not in the latest list"));
    }

    [Fact]
    public async Task The_one_control_of_that_name_is_taken()
    {
        Assert.Equal(["press 1"], (await RunAsync(Press(2, "Back to Inbox"))).Ui.Calls);
        var fill = ScriptedChatClient.Call("set_field", new() { ["control"] = 6, ["text"] = "Robin", ["name"] = "Name" });
        Assert.Equal(["set 7 Robin"], (await RunAsync(fill)).Ui.Calls);
    }

    [Fact]
    public async Task With_several_of_that_name_the_model_has_to_choose()
    {
        var (ui, answers) = await RunAsync(Press(2, "Delete"));
        Assert.Empty(ui.Calls);
        Assert.Contains(answers, a => a.Contains("which 2 controls are called"));
    }

    [Fact]
    public async Task The_same_call_again_is_carried_out() =>
        Assert.Equal(["press 2"], (await RunAsync(Press(2, "Plus sign"), Press(2, "Plus sign"))).Ui.Calls);
}
