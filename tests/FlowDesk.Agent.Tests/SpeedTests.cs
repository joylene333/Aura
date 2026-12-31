using System.Diagnostics;
using System.Text.Json;
using FlowDesk.Agent.Tools;
using FlowDesk.Contracts;
using Microsoft.Extensions.AI;

namespace FlowDesk.Agent.Tests;

/// <summary>
/// A form with three fields one above the other, on a 1280x800 screen (the size the model sees). Clicking a field
/// focuses it; select-all then typing replaces its value. It can lose characters typed quickly, and reformat values.
/// </summary>
internal sealed class FakeForm : IComputer, IFocusReader
{
    private readonly FakeComputer _screen = new(1280, 800);
    private bool _selected;
    private int _focused = -1;

    public string[] Names { get; } = ["First name", "Last name", "Salary"];
    public string[] Values { get; } = ["", "", ""];
    public static readonly ScreenRect[] Boxes = [new(100, 100, 400, 30), new(100, 200, 400, 30), new(100, 300, 400, 30)];

    /// <summary>Typing faster than 20 ms a character loses every third character.</summary>
    public bool LosesQuickTyping { get; set; }
    public Func<int, string, string> Format { get; set; } = (_, value) => value;
    public bool Readable { get; set; } = true;
    public List<TimeSpan> TypingDelays { get; } = [];

    public ScreenSize GetScreenSize() => _screen.GetScreenSize();
    public RawScreenshot CaptureScreen() => _screen.CaptureScreen();
    public ScreenPoint GetCursorPosition() => _screen.GetCursorPosition();
    public void MoveMouse(ScreenPoint point) => _screen.MoveMouse(point);
    public void Drag(ScreenPoint from, ScreenPoint to) => _screen.Drag(from, to);
    public void Scroll(ScreenPoint point, int vertical, int horizontal) => _screen.Scroll(point, vertical, horizontal);

    public void Click(ScreenPoint point, MouseButton button, int clickCount)
    {
        _screen.Click(point, button, clickCount);
        _selected = false;
        _focused = Array.FindIndex(Boxes, b => point.X >= b.Left && point.X < b.Left + b.Width && point.Y >= b.Top && point.Y < b.Top + b.Height);
    }

    public List<IReadOnlyList<VirtualKey>> Keys { get; } = [];

    public void PressKeys(IReadOnlyList<VirtualKey> chord)
    {
        Keys.Add(chord);
        _screen.PressKeys(chord);
        if (chord.Contains(VirtualKey.A) && (chord.Contains(VirtualKey.Control) || chord.Contains(VirtualKey.LeftWindows))) _selected = true;
    }

    public void TypeText(string text, TimeSpan delay)
    {
        _screen.TypeText(text, delay);
        TypingDelays.Add(delay);
        if (_focused < 0) return;
        if (LosesQuickTyping && delay < TimeSpan.FromMilliseconds(20))
            text = new string(text.Where((_, i) => i % 3 != 2).ToArray());
        Values[_focused] = Format(_focused, _selected ? text : Values[_focused] + text);
        _selected = false;
    }

    /// <summary>A web page around the fields: a click outside them leaves the keyboard focus on the page itself.</summary>
    public bool OnWebPage { get; set; }

    public FocusedControl? Read(TimeSpan timeout) => Readable && _focused >= 0
        ? new FocusedControl(4242, "edit", Names[_focused], Values[_focused], Bounds: Boxes[_focused])
        : OnWebPage ? new FocusedControl(4242, "document", "Form", "https://forms.example.com/contact", IsWebPage: true) : null;
}

/// <summary>Takes its time reading the controls and the focused field.</summary>
internal sealed class SlowReaders(TimeSpan delay) : IUiAutomation, IFocusReader
{
    public UiSnapshot? Snapshot(TimeSpan timeout)
    {
        Thread.Sleep(delay);
        return new UiSnapshot("Form", 42, [], Truncated: false);
    }

    public FocusedControl? Read(TimeSpan timeout)
    {
        Thread.Sleep(delay);
        return null;
    }

    public UiActionResult SetValue(int controlId, string text) => UiActionResult.Failed("no");
    public UiActionResult Press(int controlId) => UiActionResult.Failed("no");
    public UiActionResult SetChecked(int controlId, bool isChecked) => UiActionResult.Failed("no");
    public UiActionResult SelectOption(int controlId, string option) => UiActionResult.Failed("no");
}

/// <summary>A screen that looks different every time it is captured, like a video or an animation.</summary>
internal sealed class RestlessScreen : IComputer
{
    private readonly FakeComputer _inner = new(1280, 800);
    private byte _frame;

    public ScreenSize GetScreenSize() => _inner.GetScreenSize();
    public RawScreenshot CaptureScreen()
    {
        var pixels = new byte[1280 * 800 * 4];
        Array.Fill(pixels, _frame += 60);
        return new RawScreenshot(new ScreenSize(1280, 800), pixels);
    }
    public ScreenPoint GetCursorPosition() => _inner.GetCursorPosition();
    public void MoveMouse(ScreenPoint point) => _inner.MoveMouse(point);
    public void Click(ScreenPoint point, MouseButton button, int clickCount) => _inner.Click(point, button, clickCount);
    public void Drag(ScreenPoint from, ScreenPoint to) => _inner.Drag(from, to);
    public void Scroll(ScreenPoint point, int vertical, int horizontal) => _inner.Scroll(point, vertical, horizontal);
    public void PressKeys(IReadOnlyList<VirtualKey> chord) => _inner.PressKeys(chord);
    public void TypeText(string text, TimeSpan delay) => _inner.TypeText(text, delay);
}

/// <summary>
/// The speed work, on Windows, a Mac and Linux: filling a form in one call, reading back every entry (and retyping one that
/// lost characters), skipping the final check once the work is proven, the data check before starting, the pause that
/// ends when the screen is still, reading the screen in parallel, and where the time went.
/// </summary>
public class SpeedTests
{
    public static TheoryData<DesktopPlatform> Platforms => [DesktopPlatform.Windows, DesktopPlatform.MacOS, DesktopPlatform.Linux];

    private static LlmSettings Llm => new() { Provider = LlmProviders.OpenAICompatible, Model = "test-model", ApiKey = "" };

    private static ComputerUseOptions Options(DesktopPlatform platform = DesktopPlatform.Windows) =>
        new() { Platform = platform, SettleDelay = TimeSpan.Zero, TypingDelay = TimeSpan.Zero };

    private static Dictionary<string, object?> At(int field, string value) => new()
    {
        ["x"] = FakeForm.Boxes[field].Left + 20, ["y"] = FakeForm.Boxes[field].Top + 15, ["value"] = value,
    };

    private static Func<ChatResponse> Fill(params Dictionary<string, object?>[] fields) =>
        ScriptedChatClient.Call("fill_form", new() { ["fields"] = fields });

    private static Func<ChatResponse> Saved => ScriptedChatClient.Call("note_saved", new() { ["what"] = "Employee saved, confirmation shown" });
    private static Func<ChatResponse> Complete => ScriptedChatClient.Call("task_complete", new() { ["summary"] = "Entered the employee." });
    private static Func<ChatResponse> Stop => ScriptedChatClient.Call("task_failed", new() { ["reason"] = "stop" });

    private sealed record Run(TaskResult Result, ScriptedChatClient Model, FakeAgentFactory Factory, List<TaskProgress> Progress)
    {
        public List<string> Answers => Model.Requests[^1].SelectMany(m => m.Contents.OfType<FunctionResultContent>())
            .Select(r => r.Result?.ToString() ?? "").ToList();
    }

    private static async Task<Run> Go(IComputer computer, ComputerUseOptions options, IFocusReader? focus, Func<ChatResponse>[] calls,
        IChatClient? checker = null, IUserInteraction? interaction = null, IChatClient? dataChecker = null, ComputerUseTaskRequest? request = null,
        IUiAutomation? ui = null)
    {
        var model = new ScriptedChatClient(calls);
        var factory = new FakeAgentFactory(model, checker) { DataChecker = dataChecker ?? new RepeatingChatClient("OK") };
        var agent = new ComputerUseAgent(computer, factory, new NoAppsLauncher(), options, uiAutomation: ui, focusReader: focus);
        var progress = new List<TaskProgress>();
        var result = await agent.RunAsync(request ?? new ComputerUseTaskRequest { TaskId = "speed", Instructions = "Enter the employee.", Llm = Llm },
            new SyncProgress<TaskProgress>(progress.Add), interaction: interaction);
        return new Run(result, model, factory, progress);
    }

    [Theory]
    [MemberData(nameof(Platforms))]
    public async Task A_form_is_filled_in_one_call_and_every_field_reads_back(DesktopPlatform platform)
    {
        var form = new FakeForm();
        var run = await Go(form, Options(platform), form, [Fill(At(0, "Ada"), At(1, "Lovelace"), At(2, "5000")), Stop]);

        Assert.Equal(["Ada", "Lovelace", "5000"], form.Values);
        var answer = run.Answers[0];
        Assert.StartsWith("Filled 3 of 3 fields.", answer);
        Assert.Contains("1. (120, 115) = \"Ada\". It reads back \"Ada\".", answer);
        Assert.Contains("3. (120, 315) = \"5000\". It reads back \"5000\".", answer);
        // One step for the whole form.
        Assert.Equal(2, run.Result.StepsTaken);
    }

    [Theory]
    [MemberData(nameof(Platforms))]
    public async Task Proven_work_needs_no_final_check(DesktopPlatform platform)
    {
        var form = new FakeForm();
        var checker = new ScriptedChatClient(ScriptedChatClient.Say("NOT CONFIRMED: should not be asked"));
        var run = await Go(form, Options(platform), form, [Fill(At(0, "Ada"), At(1, "Lovelace")), Saved, Complete], checker);

        Assert.Equal(TaskOutcome.Succeeded, run.Result.Outcome);
        Assert.Empty(checker.Requests);
        Assert.Contains(run.Progress, p => p.Message.Contains("the final check of the screen was not needed"));
    }

    [Fact]
    public async Task The_final_check_still_runs_when_something_was_entered_after_the_proof()
    {
        var form = new FakeForm();
        var checker = new ScriptedChatClient(ScriptedChatClient.Say("CONFIRMED"));
        var run = await Go(form, Options(), form, [Fill(At(0, "Ada")), Saved, Fill(At(1, "Lovelace")), Complete], checker);

        Assert.Equal(TaskOutcome.Succeeded, run.Result.Outcome);
        Assert.Single(checker.Requests);
    }

    [Fact]
    public async Task The_final_check_still_runs_when_the_fields_cannot_be_read()
    {
        var form = new FakeForm { Readable = false };
        var checker = new ScriptedChatClient(ScriptedChatClient.Say("CONFIRMED"));
        var run = await Go(form, Options(), form, [Fill(At(0, "Ada")), Saved, Complete], checker);

        Assert.Equal(["Ada", "", ""], form.Values);
        Assert.DoesNotContain("reads back", run.Model.Requests[^1].SelectMany(m => m.Contents.OfType<FunctionResultContent>()).First().Result?.ToString());
        Assert.Single(checker.Requests);
    }

    [Theory]
    [MemberData(nameof(Platforms))]
    public async Task Characters_lost_in_quick_typing_are_typed_again_slowly(DesktopPlatform platform)
    {
        var form = new FakeForm { LosesQuickTyping = true };
        var options = Options(platform);
        var run = await Go(form, options, form, [Fill(At(0, "Augusta Ada")), Stop]);

        Assert.Equal("Augusta Ada", form.Values[0]);
        Assert.Contains("Some characters were lost the first time, so FlowDesk typed it again more slowly; it reads back \"Augusta Ada\".", run.Answers[0]);
        // Typed quickly, then again slowly (in pieces, so that a stop is not kept waiting).
        Assert.Equal([TimeSpan.Zero, options.SlowTypingDelay], form.TypingDelays.Distinct());
    }

    [Fact]
    public async Task Type_text_reads_the_field_back_too()
    {
        var form = new FakeForm { LosesQuickTyping = true };
        var run = await Go(form, Options(), form,
            [ScriptedChatClient.Call("type_text", new() { ["text"] = "Lovelace", ["x"] = 120, ["y"] = 215 }), Stop]);

        Assert.Equal("Lovelace", form.Values[1]);
        Assert.StartsWith("Typed \"Lovelace\" at (120, 215). Some characters were lost the first time", run.Answers[0]);
    }

    [Theory]
    [MemberData(nameof(Platforms))]
    public async Task A_field_that_reads_back_differently_stops_the_form(DesktopPlatform platform)
    {
        var form = new FakeForm { Format = (field, value) => field == 0 && value == "1000" ? "1,000.00" : value };
        var checker = new ScriptedChatClient(ScriptedChatClient.Say("CONFIRMED"));
        var run = await Go(form, Options(platform), form, [Fill(At(0, "1000"), At(1, "Lovelace")), Saved, Complete], checker);

        Assert.Equal(["1,000.00", "", ""], form.Values); // the second field was not filled
        var answer = run.Model.Requests[1].SelectMany(m => m.Contents.OfType<FunctionResultContent>()).Last().Result?.ToString() ?? "";
        Assert.StartsWith("Filled 1 of 2 fields.", answer);
        Assert.Contains("⚠ The field now reads \"1,000.00\", not what was typed", answer);
        Assert.Contains("FlowDesk stopped after that field because it did not read back as given.", answer);
        // Not proven, so the final check runs.
        Assert.Single(checker.Requests);
    }

    [Fact]
    public async Task A_field_with_no_place_fills_nothing_and_a_value_with_a_line_break_is_skipped()
    {
        var form = new FakeForm();
        var run = await Go(form, Options(), form,
            [Fill(At(0, "Ada"), new() { ["value"] = "Lovelace" }), Fill(At(0, "Ada"), At(1, "Love\nlace")), Stop]);

        Assert.Equal(["Ada", "", ""], form.Values);
        Assert.Equal("Field 2 needs either its number in the control list or the x and y of a point inside its box. Nothing was filled.", run.Answers[0]);
        Assert.StartsWith("Filled 1 of 1 field.", run.Answers[1]);
        Assert.Contains("2. Skipped (120, 215): its value contains a tab or a line break", run.Answers[1]);
    }

    [Fact]
    public async Task Fields_from_the_control_list_are_set_directly_and_read_back()
    {
        var ui = new FakeUiAutomation();
        ui.Result = call => call.StartsWith("set 1 ", StringComparison.Ordinal)
            ? UiActionResult.Done("set", call["set 1 ".Length..])
            : UiActionResult.Done("done");
        var screen = new FakeComputer();
        var run = await Go(screen, Options(), null,
            [ScriptedChatClient.Call("fill_form", new() { ["fields"] = new[] { new Dictionary<string, object?> { ["control"] = 1, ["value"] = "Acme Ltd" } } }), Stop],
            ui: ui);

        Assert.Contains("set 1 Acme Ltd", ui.Calls);
        Assert.Contains("1. [1] Edit \"Customer name\" = \"Acme Ltd\". It reads back \"Acme Ltd\".", run.Answers[0]);
    }

    [Fact]
    public async Task Fill_form_is_refused_when_repeated_on_a_screen_that_does_not_change()
    {
        var screen = new FakeComputer(1280, 800) { StaticScreen = true };
        var run = await Go(screen, Options(), null, [Fill(At(0, "Ada")), Fill(At(0, "Ada")), Stop]);

        Assert.StartsWith("Nothing was done: you already filled 1 of 1 field", run.Answers[1]);
    }

    // ---- the data check -------------------------------------------------------------------------

    private static ComputerUseTaskRequest AskingRequest => new()
    {
        TaskId = "data", Instructions = "Create the user in the ERP.", Llm = Llm, AllowUserInput = true,
        Data = JsonDocument.Parse("""{"first":"Ada"}""").RootElement,
    };

    private static Func<ChatResponse> Plan(int n) => ScriptedChatClient.Call("update_plan", new() { ["plan"] = $"1. Step {n}" });

    [Fact]
    public async Task A_missing_value_is_asked_about_while_the_work_starts()
    {
        var interaction = new FakeInteraction(r => new UserInputReply { TaskId = r.TaskId, RequestId = r.RequestId, Kind = UserReplyKind.Answered, Text = "Sales" });
        var dataChecker = new RepeatingChatClient("QUESTION: Which department should the user be in?");
        var run = await Go(new FakeComputer(), Options(), null, [Plan(1), Plan(2), Plan(3), Stop], interaction: interaction,
            dataChecker: dataChecker, request: AskingRequest);

        Assert.Equal(1, dataChecker.Calls);
        var asked = Assert.Single(interaction.Asked);
        Assert.Equal("Which department should the user be in?", asked.Prompt);
        Assert.Contains(run.Model.Requests[^1].SelectMany(m => m.Contents.OfType<TextContent>()),
            t => t.Text.Contains("They answered: Sales. Use their answer from now on"));
        Assert.Equal("FlowDeskDataCheck", run.Factory.DataCheckOptions?.Name);
    }

    [Fact]
    public async Task In_a_task_without_data_the_agent_who_sees_the_screen_decides_whether_to_ask()
    {
        var interaction = new FakeInteraction(r => new UserInputReply { TaskId = r.TaskId, RequestId = r.RequestId, Kind = UserReplyKind.Answered, Text = "Blue" });
        var request = new ComputerUseTaskRequest { TaskId = "words", Instructions = "Book the meeting room for Friday.", Llm = Llm, AllowUserInput = true };
        IChatClient Checker() => new RepeatingChatClient("QUESTION: What is the name of the room?");

        var quiet = await Go(new FakeComputer(), Options(), null, [Plan(1), Plan(2), Plan(3), Stop], interaction: interaction, dataChecker: Checker(), request: request);
        Assert.Empty(interaction.Asked);
        Assert.Single(quiet.Model.Requests[^1].SelectMany(m => m.Contents.OfType<TextContent>()),
            t => t.Text.Contains("made without seeing the screen, wondered: What is the name of the room?"));

        var ask = ScriptedChatClient.Call("ask_user", new() { ["question"] = "Which room?", ["kind"] = "question" });
        await Go(new FakeComputer(), Options(), null, [Plan(1), Plan(2), ask, Stop], interaction: interaction, dataChecker: Checker(), request: request);
        Assert.Equal("Which room?", Assert.Single(interaction.Asked).Prompt);
    }

    [Fact]
    public async Task Nothing_is_asked_when_the_data_is_complete()
    {
        var interaction = new FakeInteraction(r => throw new InvalidOperationException("nothing should be asked"));
        var run = await Go(new FakeComputer(), Options(), null, [Plan(1), Plan(2), Stop], interaction: interaction, request: AskingRequest);

        Assert.Empty(interaction.Asked);
        Assert.NotNull(run.Factory.DataCheckOptions);
        Assert.Equal(TaskOutcome.Failed, run.Result.Outcome); // the script stops it
    }

    [Fact]
    public async Task Dismissing_the_data_question_stops_the_task()
    {
        var interaction = new FakeInteraction(r => new UserInputReply { TaskId = r.TaskId, RequestId = r.RequestId, Kind = UserReplyKind.Dismissed });
        var run = await Go(new FakeComputer(), Options(), null, [Plan(1), Plan(2), Plan(3), Stop], interaction: interaction,
            dataChecker: new RepeatingChatClient("QUESTION: Which department?"), request: AskingRequest);

        Assert.Equal(TaskOutcome.Cancelled, run.Result.Outcome);
        Assert.StartsWith("Stopped from the chat when FlowDesk asked about the task's data.", run.Result.Summary);
    }

    [Fact]
    public async Task There_is_no_data_check_when_nobody_can_be_asked_or_it_is_off()
    {
        var off = Options();
        off.CheckDataFirst = false;
        var interaction = new FakeInteraction(r => throw new InvalidOperationException("nothing should be asked"));
        var withoutAsking = await Go(new FakeComputer(), Options(), null, [Stop]);
        var switchedOff = await Go(new FakeComputer(), off, null, [Stop], interaction: interaction, request: AskingRequest);

        Assert.Null(withoutAsking.Factory.DataCheckOptions);
        Assert.Null(switchedOff.Factory.DataCheckOptions);
    }

    // ---- waiting, reading and timing ------------------------------------------------------------

    [Fact]
    public async Task The_pause_after_an_action_ends_as_soon_as_the_screen_is_still()
    {
        var options = new ComputerUseOptions { SettleDelay = TimeSpan.FromSeconds(3), TypingDelay = TimeSpan.Zero, VerifyCompletion = false };
        var timer = Stopwatch.StartNew();
        var run = await Go(new FakeComputer(1280, 800), options, null,
            [ScriptedChatClient.Call("click", new() { ["x"] = 100, ["y"] = 100 }), Complete]);

        Assert.Equal(TaskOutcome.Succeeded, run.Result.Outcome);
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(2.5), $"took {timer.Elapsed}");
    }

    [Fact]
    public async Task A_screen_that_keeps_changing_is_waited_for_up_to_the_longest_pause()
    {
        var options = new ComputerUseOptions { SettleDelay = TimeSpan.FromMilliseconds(600), TypingDelay = TimeSpan.Zero, VerifyCompletion = false };
        var timer = Stopwatch.StartNew();
        await Go(new RestlessScreen(), options, null, [ScriptedChatClient.Call("click", new() { ["x"] = 100, ["y"] = 100 }), Complete]);

        Assert.True(timer.Elapsed >= TimeSpan.FromMilliseconds(550), $"took {timer.Elapsed}");
    }

    [Fact]
    public async Task The_controls_and_the_focus_are_read_at_the_same_time()
    {
        var slow = new SlowReaders(TimeSpan.FromMilliseconds(500));
        var timer = Stopwatch.StartNew();
        var run = await Go(new FakeComputer(1280, 800), Options(), slow, [Stop], ui: slow);

        // Two observations (the first screen and the one after the step): one after the other, 2 s.
        Assert.Equal(TaskOutcome.Failed, run.Result.Outcome);
        Assert.True(timer.Elapsed < TimeSpan.FromMilliseconds(1700), $"took {timer.Elapsed}");
    }

    [Fact]
    public async Task The_result_says_where_the_time_went()
    {
        var form = new FakeForm();
        var run = await Go(form, Options(), form, [Fill(At(0, "Ada")), Plan(1), Stop]);

        var timing = Assert.IsType<TaskTiming>(run.Result.Timing);
        Assert.Equal(run.Result.StepsTaken, timing.ModelTurns);
        Assert.True(timing.Acting > TimeSpan.Zero);
        Assert.True(timing.ReadingScreen > TimeSpan.Zero);
        Assert.Equal(TimeSpan.Zero, timing.WaitingForPeople);
        var line = Assert.Single(run.Progress, p => p.Message.StartsWith("Time: ", StringComparison.Ordinal)).Message;
        Assert.Matches(@"^Time: 0:\d\d in all: the model 0:\d\d \(2 turns\), FlowDesk acting 0:\d\d, reading the screen 0:\d\d\.$", line);
    }

    [Fact]
    public void Time_reads_as_minutes_and_seconds()
    {
        Assert.Equal("3:05", TaskTimes.Clock(TimeSpan.FromSeconds(185)));
        Assert.Equal("1:02:03", TaskTimes.Clock(new TimeSpan(1, 2, 3)));
        var times = new TaskTimes();
        times.AddModel(TimeSpan.FromSeconds(70));
        times.AddWaiting(TimeSpan.FromSeconds(30));
        Assert.Equal("Time: 2:00 in all: the model 1:10 (1 turn), FlowDesk acting 0:00, reading the screen 0:00, waiting for people 0:30.",
            times.Describe(TimeSpan.FromMinutes(2)));
    }

    [Theory]
    [InlineData("Ada", "Ada", true, true)]
    [InlineData("Ada ", "Ada", true, true)]
    [InlineData("Lady Ada", "Ada", true, false)]
    [InlineData("Lady Ada", "Ada", false, true)]
    public void A_field_holds_what_was_typed(string value, string typed, bool replaced, bool holds) =>
        Assert.Equal(holds, ComputerTools.Holds(value, typed, replaced));

    [Theory]
    [InlineData("Augsta", "Augusta", true)]
    [InlineData("Augusta", "Augusta", false)]
    [InlineData("Agusta!", "Augusta", false)]
    [InlineData("", "Augusta", true)]
    public void Lost_characters_are_told_from_other_changes(string value, string typed, bool lost) =>
        Assert.Equal(lost, ComputerTools.Lost(value, typed));
}
