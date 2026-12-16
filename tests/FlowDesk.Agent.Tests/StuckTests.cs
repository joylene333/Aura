using FlowDesk.Agent.Tools;
using FlowDesk.Contracts;
using Microsoft.Extensions.AI;

namespace FlowDesk.Agent.Tests;

/// <summary>
/// FlowDesk going round in circles: the same action again after it changed nothing is refused with a hint, and after
/// six steps that changed nothing the person is asked what to do, or the task stops when nobody can be asked.
/// </summary>
public class StuckTests
{
    public static TheoryData<DesktopPlatform> Platforms => [DesktopPlatform.Windows, DesktopPlatform.MacOS, DesktopPlatform.Linux];

    private static Func<ChatResponse> Click(int x, int y) => ScriptedChatClient.Call("click", new() { ["x"] = x, ["y"] = y });

    private static Func<ChatResponse> Zoom() =>
        ScriptedChatClient.Call("zoom", new() { ["x"] = 100, ["y"] = 100, ["width"] = 100, ["height"] = 60 });

    private static UserInputReply Reply(UserInputRequest r, UserReplyKind kind, string? text = null) =>
        new() { TaskId = r.TaskId, RequestId = r.RequestId, Kind = kind, Text = text };

    /// <summary>Runs the calls, then task_failed("stop"), on a screen that ignores FlowDesk unless the test says otherwise.</summary>
    private static async Task<(TaskResult Result, ScriptedChatClient Model, FakeInteraction? Chat)> Run(
        FakeComputer computer, DesktopPlatform platform, Func<UserInputRequest, UserInputReply>? answer, params Func<ChatResponse>[] calls)
    {
        var model = new ScriptedChatClient([.. calls, ScriptedChatClient.Call("task_failed", new() { ["reason"] = "stop" })]);
        var options = new ComputerUseOptions { Platform = platform, SettleDelay = TimeSpan.Zero, TypingDelay = TimeSpan.Zero };
        var agent = new ComputerUseAgent(computer, new FakeAgentFactory(model), new NoAppsLauncher(), options);
        var chat = answer is null ? null : new FakeInteraction(answer);
        var result = await agent.RunAsync(new ComputerUseTaskRequest
        {
            TaskId = "stuck",
            Instructions = "Play the game.",
            Llm = new LlmSettings { Provider = LlmProviders.OpenAICompatible, Model = "test-model", ApiKey = "" },
            AllowUserInput = chat is not null,
        }, interaction: chat);
        return (result, model, chat);
    }

    private static List<string> Answers(ScriptedChatClient model) =>
        model.Requests[^1].SelectMany(m => m.Contents.OfType<FunctionResultContent>()).Select(r => r.Result?.ToString() ?? "").ToList();

    private static int Clicks(FakeComputer computer) => computer.Actions.Count(a => a.StartsWith("click", StringComparison.Ordinal));

    [Theory]
    [MemberData(nameof(Platforms))]
    public async Task Clicking_again_where_a_click_changed_nothing_is_refused_with_a_hint(DesktopPlatform platform)
    {
        var computer = new FakeComputer { StaticScreen = true };
        var (_, model, _) = await Run(computer, platform, null, Click(325, 633), Click(325, 633), Click(330, 628), Click(500, 300));

        var answers = Answers(model);
        Assert.StartsWith("Clicked left at (325, 633)", answers[0]);
        Assert.StartsWith("Nothing was done: you already clicked left at (325, 633), and the screen did not change, so doing it " +
                          "again won't help. Try something different: if the cell, field or item is already selected, type the value " +
                          "or press a key", answers[1]);
        Assert.StartsWith("Nothing was done", answers[2]); // a few pixels off is the same place
        Assert.StartsWith("Clicked left at (500, 300)", answers[3]); // somewhere else goes ahead
        Assert.Equal(2, Clicks(computer));
    }

    [Theory]
    [MemberData(nameof(Platforms))]
    public async Task Repeating_an_action_that_changes_the_screen_goes_ahead(DesktopPlatform platform)
    {
        var computer = new FakeComputer();
        var (_, model, _) = await Run(computer, platform, null, Click(325, 633), Click(325, 633), Click(325, 633),
            ScriptedChatClient.Call("press_keys", new() { ["keys"] = "down" }), ScriptedChatClient.Call("press_keys", new() { ["keys"] = "down" }));

        Assert.DoesNotContain(Answers(model), a => a.StartsWith("Nothing was done", StringComparison.Ordinal));
        Assert.Equal(3, Clicks(computer));
    }

    [Fact]
    public async Task Once_the_screen_changes_by_itself_the_same_action_may_be_tried_again()
    {
        var computer = new FakeComputer { StaticScreen = true };
        var (_, model, _) = await Run(computer, DesktopPlatform.Windows, null,
            Click(325, 633),
            () =>
            {
                // The application finished loading while FlowDesk looked closer.
                computer.StaticScreen = false;
                computer.Touch();
                return Zoom()();
            },
            () =>
            {
                computer.StaticScreen = true;
                return Click(325, 633)();
            });

        Assert.StartsWith("Clicked left at (325, 633)", Answers(model)[2]);
        Assert.Equal(2, Clicks(computer));
    }

    [Theory]
    [MemberData(nameof(Platforms))]
    public async Task After_six_steps_that_changed_nothing_the_person_is_asked_what_to_do(DesktopPlatform platform)
    {
        var computer = new FakeComputer { StaticScreen = true };
        var calls = Enumerable.Range(1, 6).Select(i => Click(100 * i, 100))
            .Concat(Enumerable.Range(1, 5).Select(i => Click(100 * i, 300))) // after the answer: not stuck again yet
            .ToArray();
        var (result, model, chat) = await Run(computer, platform, r => Reply(r, UserReplyKind.Answered, "Type the digit 5 instead"), calls);

        var asked = Assert.Single(chat!.Asked);
        Assert.Equal(UserInputKind.Question, asked.Kind);
        Assert.Equal("FlowDesk seems stuck: its last 6 actions changed nothing on the screen (Clicked left at (100, 100), Clicked left " +
                     "at (200, 100), Clicked left at (300, 100), Clicked left at (400, 100), Clicked left at (500, 100), Clicked left at " +
                     "(600, 100)). What should it do? Say what to do next, or stop the task.", asked.Prompt);
        Assert.NotNull(asked.Screenshot);

        var told = model.Requests[6].SelectMany(m => m.Contents.OfType<TextContent>()).Select(t => t.Text);
        Assert.Contains(told, t => t.Contains("They answered: Type the digit 5 instead. Follow their answer, and do not repeat the actions that changed nothing."));
        Assert.Equal(11, Clicks(computer));
        Assert.Equal(TaskOutcome.Failed, result.Outcome);
        Assert.Equal("stop", result.Summary);
    }

    [Theory]
    [MemberData(nameof(Platforms))]
    public async Task With_nobody_to_ask_a_stuck_task_stops_and_says_why(DesktopPlatform platform)
    {
        var computer = new FakeComputer { StaticScreen = true };
        var (result, _, _) = await Run(computer, platform, null, Enumerable.Repeat(Click(325, 633), 9).ToArray());

        Assert.Equal(TaskOutcome.Failed, result.Outcome);
        Assert.Equal("FlowDesk seems stuck: its last 6 actions changed nothing on the screen (Clicked left at (325, 633), click (refused) ×5). " +
                     "It stopped rather than keep repeating them.", result.Summary);
        Assert.Equal(1, Clicks(computer));
        Assert.Equal(6, result.StepsTaken); // the click that changed nothing, then five refused repeats
    }

    [Fact]
    public async Task The_person_can_stop_a_stuck_task()
    {
        var computer = new FakeComputer { StaticScreen = true };
        var (result, _, _) = await Run(computer, DesktopPlatform.Windows, r => Reply(r, UserReplyKind.Dismissed),
            Enumerable.Range(1, 8).Select(i => Click(100 * i, 100)).ToArray());

        Assert.Equal(TaskOutcome.Cancelled, result.Outcome);
        Assert.Equal("Stopped from the chat after FlowDesk got stuck.", result.Summary);
        Assert.Equal(6, Clicks(computer));
    }

    [Fact]
    public async Task Looking_closer_and_planning_are_not_counted()
    {
        var computer = new FakeComputer { StaticScreen = true };
        var plan = ScriptedChatClient.Call("update_plan", new() { ["plan"] = "1. Find the empty cell" });
        var (result, _, chat) = await Run(computer, DesktopPlatform.Windows, r => Reply(r, UserReplyKind.Answered, "go on"),
            Click(100, 100), Zoom(), Click(200, 100), plan, Click(300, 100), Zoom(), Zoom(), Click(400, 100), Click(500, 100));

        Assert.Empty(chat!.Asked);
        Assert.Equal("stop", result.Summary);
    }

    [Fact]
    public async Task The_check_can_be_turned_off()
    {
        var computer = new FakeComputer { StaticScreen = true };
        var model = new ScriptedChatClient([.. Enumerable.Repeat(Click(325, 633), 8), ScriptedChatClient.Call("task_failed", new() { ["reason"] = "stop" })]);
        var options = new ComputerUseOptions { SettleDelay = TimeSpan.Zero, RepeatCheck = false, StuckAfterUnchangedSteps = 0 };
        var agent = new ComputerUseAgent(computer, new FakeAgentFactory(model), new NoAppsLauncher(), options);
        var result = await agent.RunAsync(new ComputerUseTaskRequest
        {
            TaskId = "off", Instructions = "Play.", Llm = new LlmSettings { Provider = LlmProviders.OpenAICompatible, Model = "test-model", ApiKey = "" },
        });

        Assert.Equal("stop", result.Summary);
        Assert.Equal(8, Clicks(computer));
    }

    // ---- what counts as a change ----------------------------------------------------------------

    private static RawScreenshot Screen(params ScreenRect[] white)
    {
        const int width = 1280, height = 800;
        var pixels = new byte[width * height * 4];
        foreach (var r in white)
            for (var y = r.Top; y < r.Top + r.Height; y++)
            for (var x = r.Left; x < r.Left + r.Width; x++)
                Array.Fill(pixels, (byte)255, (y * width + x) * 4, 4);
        return new RawScreenshot(new ScreenSize(width, height), pixels);
    }

    [Fact]
    public void A_blinking_cursor_is_not_a_change_but_a_dialog_or_a_selection_is()
    {
        var before = ScreenFingerprint.Of(Screen());
        Assert.True(before.LooksLike(ScreenFingerprint.Of(Screen(new ScreenRect(600, 400, 2, 20)))));         // text cursor
        Assert.True(before.LooksLike(ScreenFingerprint.Of(Screen(new ScreenRect(1200, 780, 3, 12)))));        // a clock digit
        Assert.False(before.LooksLike(ScreenFingerprint.Of(Screen(new ScreenRect(400, 300, 300, 200)))));     // a dialog
        Assert.False(before.LooksLike(ScreenFingerprint.Of(Screen(new ScreenRect(320, 600, 60, 60)))));       // a highlighted cell
    }

    [Fact]
    public void A_new_value_in_the_focused_field_is_a_change_even_when_the_picture_barely_moves()
    {
        var watch = new ProgressWatch(new ComputerUseOptions());
        var typed = new ActionKey("type_text", "False|5");
        var shot = Screen();

        watch.Observed(shot, "Focus: cell, value \"\"");
        watch.Performed(typed, "Typed \"5\"");
        watch.Observed(shot, "Focus: cell, value \"5\"");
        Assert.Equal(0, watch.UnchangedSteps);
        Assert.Null(watch.Repeats(typed));

        watch.Performed(typed, "Typed \"5\"");
        watch.Observed(shot, "Focus: cell, value \"5\"");
        Assert.Equal(1, watch.UnchangedSteps);
        Assert.NotNull(watch.Repeats(typed));
    }
}
