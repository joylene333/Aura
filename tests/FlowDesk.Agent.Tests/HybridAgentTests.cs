using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using FlowDesk.Contracts;
using Microsoft.Extensions.AI;

namespace FlowDesk.Agent.Tests;

/// <summary>Reads a fixed control list and records what the agent asked it to do.</summary>
internal sealed class FakeUiAutomation : IUiAutomation
{
    public List<UiControl> Controls { get; } =
    [
        Control(1, "Edit", "Customer name", new ScreenRect(200, 100, 400, 40), UiControlAbilities.SetValue, value: "", focused: true),
        Control(2, "Edit", "Password", new ScreenRect(200, 160, 400, 40), UiControlAbilities.SetValue, value: "hunter2-secret", password: true),
        Control(3, "CheckBox", "Active", new ScreenRect(200, 220, 20, 20), UiControlAbilities.Toggle, isChecked: false),
        Control(4, "ComboBox", "Country", new ScreenRect(200, 260, 300, 30), UiControlAbilities.ExpandCollapse, value: "France"),
        Control(5, "Button", "Save", new ScreenRect(1000, 1400, 200, 60), UiControlAbilities.Invoke),
        Control(6, "Button", "Archive", new ScreenRect(1300, 1400, 200, 60), UiControlAbilities.Invoke, enabled: false),
    ];

    public List<string> Calls { get; } = [];
    public int Snapshots { get; private set; }
    public Func<string, UiActionResult> Result { get; set; } = call => UiActionResult.Done($"Done: {call}");

    public UiSnapshot? Snapshot(TimeSpan timeout)
    {
        Snapshots++;
        return new UiSnapshot("Customers - ERP", 42, Controls.ToList(), Truncated: false);
    }

    public UiActionResult SetValue(int controlId, string text) => Do($"set {controlId} {text}");
    public UiActionResult Press(int controlId) => Do($"press {controlId}");
    public UiActionResult SetChecked(int controlId, bool isChecked) => Do($"check {controlId} {isChecked}");
    public UiActionResult SelectOption(int controlId, string option) => Do($"select {controlId} {option}");

    /// <summary>What the window says when asked whether it shows a web page; null: it cannot tell.</summary>
    public bool? WebPage { get; set; }
    public int WebPageLooks { get; private set; }

    public bool? ShowsWebPage(TimeSpan timeout)
    {
        WebPageLooks++;
        return WebPage;
    }

    private UiActionResult Do(string call)
    {
        Calls.Add(call);
        return Result(call);
    }

    public static UiControl Control(int id, string type, string name, ScreenRect bounds, UiControlAbilities abilities,
        string? value = null, bool password = false, bool? isChecked = null, bool enabled = true, bool focused = false, int process = 42) =>
        new(id, type, name, null, value, password, enabled, false, focused, isChecked, bounds, abilities, process);
}

/// <summary>Allows points left of x = 2000, process 42, and the foreground window unless told otherwise.</summary>
internal sealed class FakeWindowGuard : IWindowGuard
{
    public bool ForegroundAllowed { get; set; } = true;
    public IReadOnlyList<string> AllowedNames { get; } = ["ERP"];

    public string? CheckPoint(ScreenPoint point) => point.X < 2000 ? null : $"The point {point.X},{point.Y} is outside the ERP.";
    public string? CheckForeground() => ForegroundAllowed ? null : "The focused window is not the ERP.";
    public string? CheckProcess(int processId) => processId == 42 ? null : $"Process {processId} is not the ERP.";
}

/// <summary>Throws the given exceptions first, then answers like <paramref name="inner"/>.</summary>
internal sealed class FlakyChatClient(IChatClient inner, params Exception[] failures) : IChatClient
{
    private int _calls;
    public int Calls => _calls;

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var call = _calls++;
        if (call < failures.Length) throw failures[call];
        return inner.GetResponseAsync(messages, options, cancellationToken);
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await GetResponseAsync(messages, options, cancellationToken);
        foreach (var update in response.ToChatResponseUpdates()) yield return update;
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}

public class HybridAgentTests
{
    private static ComputerUseOptions Fast() => new()
    {
        SettleDelay = TimeSpan.Zero,
        TypingDelay = TimeSpan.Zero,
        ModelRetryDelay = TimeSpan.FromMilliseconds(1),
    };

    private static ComputerUseTaskRequest Request() => new()
    {
        TaskId = "t1",
        Instructions = "Create the customer Ada Lovelace and save it.",
        Data = JsonDocument.Parse("""{"name":"Ada Lovelace"}""").RootElement,
        Llm = new LlmSettings { Provider = LlmProviders.Anthropic, Model = "test-model", ApiKey = "sk-ant-" + "test-0123456789abcdefghijklmnop" },
    };

    /// <summary>What the tools answered, across every request the model received.</summary>
    private static List<string> ToolResults(ScriptedChatClient model) =>
        model.Requests.Last().SelectMany(m => m.Contents.OfType<FunctionResultContent>()).Select(r => r.Result?.ToString() ?? "").ToList();

    private static int CountTexts(List<ChatMessage> request, string prefix) =>
        request.SelectMany(m => m.Contents.OfType<TextContent>()).Count(t => t.Text.StartsWith(prefix, StringComparison.Ordinal));

    // ---- control list ---------------------------------------------------------------------------

    [Fact]
    public void Control_list_uses_screenshot_coordinates_and_never_shows_passwords()
    {
        var ui = new FakeUiAutomation();
        var scaler = new ScreenScaler(new ScreenSize(2560, 1600), 1280, 800);

        var text = UiControlList.Format(ui.Snapshot(TimeSpan.Zero)!, scaler);

        Assert.StartsWith(UiControlList.Heading + " \"Customers - ERP\"", text);
        Assert.Contains("[1] Edit \"Customer name\" value \"\" focused at (200, 60)", text);
        Assert.Contains("[2] Edit \"Password\" password at", text);
        Assert.DoesNotContain("hunter2", text);
        Assert.Contains("[3] CheckBox \"Active\" unchecked", text);
        Assert.Contains("[6] Button \"Archive\" disabled", text);
    }

    [Fact]
    public void Empty_control_list_points_the_model_at_the_screenshot()
    {
        var text = UiControlList.Format(new UiSnapshot("Paint", 1, [], false), new ScreenScaler(new ScreenSize(1280, 800), 1280, 800));
        Assert.Contains("none readable", text);
    }

    [Fact]
    public async Task Control_tools_act_through_UI_Automation_without_the_mouse()
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("set_field", new() { ["control"] = 1, ["text"] = "Ada Lovelace" }),
            ScriptedChatClient.Call("set_checked", new() { ["control"] = 3, ["checked"] = true }),
            ScriptedChatClient.Call("select_option", new() { ["control"] = 4, ["option"] = "United Kingdom" }),
            ScriptedChatClient.Call("press_control", new() { ["control"] = 5 }),
            ScriptedChatClient.Call("task_complete", new() { ["summary"] = "Saved." }));
        var computer = new FakeComputer();
        var ui = new FakeUiAutomation();
        var factory = new FakeAgentFactory(model);
        var agent = new ComputerUseAgent(computer, factory, new NoAppsLauncher(), Fast(), uiAutomation: ui);

        var result = await agent.RunAsync(Request());

        Assert.Equal(TaskOutcome.Succeeded, result.Outcome);
        Assert.Equal(["set 1 Ada Lovelace", "check 3 True", "select 4 United Kingdom", "press 5"], ui.Calls);
        Assert.Empty(computer.Actions);
        Assert.Contains(factory.Options!.ChatOptions!.Tools!, t => t.Name == "set_field");
        Assert.Contains(UiControlList.Heading, model.Requests[^1][^1].Text); // earlier copies are trimmed in place
        Assert.Contains("set_field", factory.Options.ChatOptions.Instructions);
    }

    [Fact]
    public async Task Without_UI_Automation_there_are_no_control_tools()
    {
        var model = new ScriptedChatClient(ScriptedChatClient.Call("task_complete", new() { ["summary"] = "ok" }));
        var factory = new FakeAgentFactory(model);
        var agent = new ComputerUseAgent(new FakeComputer(), factory, new NoAppsLauncher(), Fast());

        await agent.RunAsync(Request());

        Assert.DoesNotContain(factory.Options!.ChatOptions!.Tools!, t => t.Name is "set_field" or "press_control");
        Assert.DoesNotContain(UiControlList.Heading, model.Requests[^1][^1].Text);
    }

    [Fact]
    public async Task Controls_that_UI_Automation_cannot_operate_fall_back_to_mouse_and_keyboard()
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("set_field", new() { ["control"] = 1, ["text"] = "Ada" }),
            ScriptedChatClient.Call("press_control", new() { ["control"] = 5 }),
            ScriptedChatClient.Call("task_complete", new() { ["summary"] = "ok" }));
        var computer = new FakeComputer();
        var ui = new FakeUiAutomation { Result = _ => UiActionResult.NotSupported("no pattern") };
        var agent = new ComputerUseAgent(computer, new FakeAgentFactory(model), new NoAppsLauncher(), Fast(), uiAutomation: ui);

        await agent.RunAsync(Request());

        // The centres of the field (400, 120) and the button (1100, 1430), in physical pixels.
        Assert.Equal(["click Left 400,120 x1", "keys Control+A", "type Ada", "click Left 1100,1430 x1"], computer.Actions);
    }

    [Fact]
    public async Task Unknown_control_numbers_and_failed_actions_are_reported_to_the_model()
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("press_control", new() { ["control"] = 99 }),
            ScriptedChatClient.Call("set_checked", new() { ["control"] = 3, ["checked"] = false }),
            ScriptedChatClient.Call("press_control", new() { ["control"] = 6 }),
            ScriptedChatClient.Call("task_failed", new() { ["reason"] = "stuck" }));
        var computer = new FakeComputer();
        var ui = new FakeUiAutomation { Result = call => UiActionResult.Failed("The control is disabled.") };
        var agent = new ComputerUseAgent(computer, new FakeAgentFactory(model), new NoAppsLauncher(), Fast(), uiAutomation: ui);

        await agent.RunAsync(Request());

        var results = ToolResults(model);
        Assert.Contains(results, r => r.Contains("no control [99]"));
        Assert.Contains(results, r => r.Contains("already unchecked"));
        Assert.Contains(results, r => r.Contains("The control is disabled."));
        Assert.Equal(["press 6"], ui.Calls);
        Assert.Empty(computer.Actions);
    }

    // ---- window limit ---------------------------------------------------------------------------

    [Fact]
    public async Task Window_limit_refuses_clicks_typing_and_keys_outside_the_allowed_applications()
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("click", new() { ["x"] = 1200, ["y"] = 400 }),  // physical 2400: outside
            ScriptedChatClient.Call("press_keys", new() { ["keys"] = "win+r" }),
            ScriptedChatClient.Call("type_text", new() { ["text"] = "calc" }),      // focus is elsewhere
            ScriptedChatClient.Call("click", new() { ["x"] = 100, ["y"] = 100 }),   // inside: allowed
            ScriptedChatClient.Call("task_failed", new() { ["reason"] = "stopped" }));
        var computer = new FakeComputer();
        var guard = new FakeWindowGuard { ForegroundAllowed = false };
        var factory = new FakeAgentFactory(model);
        var agent = new ComputerUseAgent(computer, factory, new NoAppsLauncher(), Fast(), windowGuard: guard);

        await agent.RunAsync(Request());

        Assert.Equal(["click Left 200,200 x1"], computer.Actions);
        var all = model.Requests.SelectMany(r => r).SelectMany(m => m.Contents.OfType<FunctionResultContent>())
            .Select(r => r.Result?.ToString() ?? "").ToList();
        Assert.Contains(all, r => r.Contains("outside the ERP"));
        Assert.Contains(all, r => r.Contains("Windows-key shortcuts are not allowed"));
        Assert.Contains(all, r => r.Contains("The focused window is not the ERP."));
        Assert.Contains("ERP", factory.Options!.ChatOptions!.Instructions);
    }

    [Fact]
    public async Task Window_limit_refuses_controls_of_other_processes()
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("press_control", new() { ["control"] = 7 }),
            ScriptedChatClient.Call("task_failed", new() { ["reason"] = "stopped" }));
        var ui = new FakeUiAutomation();
        ui.Controls.Add(FakeUiAutomation.Control(7, "Button", "Run", new ScreenRect(10, 10, 50, 20), UiControlAbilities.Invoke, process: 666));
        var agent = new ComputerUseAgent(new FakeComputer(), new FakeAgentFactory(model), new NoAppsLauncher(), Fast(),
            uiAutomation: ui, windowGuard: new FakeWindowGuard());

        await agent.RunAsync(Request());

        Assert.Empty(ui.Calls);
        Assert.Contains(ToolResults(model), r => r.Contains("Process 666 is not the ERP."));
    }

    [Fact]
    public void Allowed_executables_match_by_full_path_or_file_name()
    {
        var allowed = new AllowedExecutables([new AllowedApplication("ERP", "/opt/erp/erp.exe"), new AllowedApplication("Notes", "notes.exe")]);

        Assert.True(allowed.IsAllowed("/opt/erp/erp.exe"));
        Assert.True(allowed.IsAllowed("/somewhere/else/ERP.EXE"));
        Assert.True(allowed.IsAllowed("/usr/bin/notes.exe"));
        Assert.False(allowed.IsAllowed("/usr/bin/cmd.exe"));
        Assert.False(allowed.IsAllowed(null));
        Assert.Equal(["ERP", "Notes"], allowed.Names);
        Assert.True(new AllowedExecutables([]).IsEmpty);
    }

    // ---- harness: plan, completion check, retries -----------------------------------------------

    [Fact]
    public async Task The_plan_is_shown_with_every_screenshot_and_only_the_latest_copies_are_kept()
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("update_plan", new() { ["plan"] = "1. Fill in the name\n2. Save" }),
            ScriptedChatClient.Call("click", new() { ["x"] = 10, ["y"] = 10 }),
            ScriptedChatClient.Call("click", new() { ["x"] = 20, ["y"] = 20 }),
            ScriptedChatClient.Call("task_complete", new() { ["summary"] = "ok" }));
        var progress = new List<TaskProgress>();
        var agent = new ComputerUseAgent(new FakeComputer(), new FakeAgentFactory(model), new NoAppsLauncher(), Fast(), uiAutomation: new FakeUiAutomation());

        var result = await agent.RunAsync(Request(), new SyncProgress<TaskProgress>(progress.Add));

        Assert.Equal(TaskOutcome.Succeeded, result.Outcome);
        Assert.Equal(3, result.StepsTaken); // turns: plan + click, click, task_complete (planning does not end a turn)
        Assert.Contains(progress, p => p.Message.StartsWith("Plan: 1. Fill in the name"));

        var last = model.Requests[^1];
        Assert.Equal(1, CountTexts(last, "Your plan so far:"));
        Assert.Contains("2. Save", last[^1].Text);
        Assert.Equal(1, CountTexts(last, UiControlList.Heading));
        Assert.True(CountTexts(last, UiControlList.RemovedNote) >= 2);
    }

    [Fact]
    public async Task A_completion_the_screen_does_not_confirm_sends_the_agent_back_to_work()
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("task_complete", new() { ["summary"] = "Saved." }),
            ScriptedChatClient.Call("press_keys", new() { ["keys"] = "ctrl+s" }),
            ScriptedChatClient.Call("task_complete", new() { ["summary"] = "Saved for real." }));
        var checker = new ScriptedChatClient(
            ScriptedChatClient.Say("NOT CONFIRMED: the form still shows unsaved changes."),
            ScriptedChatClient.Say("CONFIRMED"));
        var computer = new FakeComputer();
        var progress = new List<TaskProgress>();
        var agent = new ComputerUseAgent(computer, new FakeAgentFactory(model, checker), new NoAppsLauncher(), Fast());

        var result = await agent.RunAsync(Request(), new SyncProgress<TaskProgress>(progress.Add));

        Assert.Equal(TaskOutcome.Succeeded, result.Outcome);
        Assert.Equal("Saved for real.", result.Summary);
        Assert.Equal(["keys Control+S"], computer.Actions);
        Assert.Contains(progress, p => p.Kind == ProgressKind.Warning && p.Message.Contains("unsaved changes"));
        Assert.Contains("did not confirm", model.Requests[1][^1].Text);
        Assert.Equal(2, checker.Requests.Count);
        Assert.DoesNotContain(checker.Requests[0], m => m.Contents.OfType<FunctionCallContent>().Any()); // no agent history
    }

    [Fact]
    public async Task After_too_many_unconfirmed_completions_the_task_ends_with_a_note()
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("task_complete", new() { ["summary"] = "Saved." }),
            ScriptedChatClient.Call("task_complete", new() { ["summary"] = "Saved." }));
        var checker = new ScriptedChatClient(ScriptedChatClient.Say("NOT CONFIRMED: no record visible."), ScriptedChatClient.Say("NOT CONFIRMED: no record visible."));
        var options = Fast();
        options.MaxRejectedCompletions = 1;
        var agent = new ComputerUseAgent(new FakeComputer(), new FakeAgentFactory(model, checker), new NoAppsLauncher(), options);

        var result = await agent.RunAsync(Request());

        Assert.Equal(TaskOutcome.Succeeded, result.Outcome);
        Assert.StartsWith("Saved. (Note:", result.Summary);
        Assert.Contains("no record visible", result.Summary);
    }

    [Fact]
    public async Task The_completion_check_can_be_turned_off()
    {
        var model = new ScriptedChatClient(ScriptedChatClient.Call("task_complete", new() { ["summary"] = "ok" }));
        var checker = new ScriptedChatClient(ScriptedChatClient.Say("NOT CONFIRMED: no"));
        var options = Fast();
        options.VerifyCompletion = false;
        var agent = new ComputerUseAgent(new FakeComputer(), new FakeAgentFactory(model, checker), new NoAppsLauncher(), options);

        var result = await agent.RunAsync(Request());

        Assert.Equal("ok", result.Summary);
        Assert.Empty(checker.Requests);
    }

    [Fact]
    public async Task Temporary_provider_errors_are_retried()
    {
        var script = new ScriptedChatClient(ScriptedChatClient.Call("task_complete", new() { ["summary"] = "ok" }));
        var model = new FlakyChatClient(script,
            new HttpRequestException("Too many requests", null, HttpStatusCode.TooManyRequests),
            new HttpRequestException("Overloaded", null, (HttpStatusCode)529));
        var progress = new List<TaskProgress>();
        var agent = new ComputerUseAgent(new FakeComputer(), new FakeAgentFactory(model), new NoAppsLauncher(), Fast());

        var result = await agent.RunAsync(Request(), new SyncProgress<TaskProgress>(progress.Add));

        Assert.Equal(TaskOutcome.Succeeded, result.Outcome);
        Assert.Equal(3, model.Calls);
        Assert.Equal(2, progress.Count(p => p.Kind == ProgressKind.Warning && p.Message.Contains("temporary problem")));
    }

    [Fact]
    public async Task Other_provider_errors_are_not_retried()
    {
        var script = new ScriptedChatClient(ScriptedChatClient.Call("task_complete", new() { ["summary"] = "ok" }));
        var model = new FlakyChatClient(script, new HttpRequestException("Unauthorized", null, HttpStatusCode.Unauthorized));
        var agent = new ComputerUseAgent(new FakeComputer(), new FakeAgentFactory(model), new NoAppsLauncher(), Fast());

        var result = await agent.RunAsync(Request());

        Assert.Equal(TaskOutcome.Failed, result.Outcome);
        Assert.Equal(1, model.Calls);
    }

    [Fact]
    public async Task Retries_stop_after_the_configured_number()
    {
        var script = new ScriptedChatClient(ScriptedChatClient.Call("task_complete", new() { ["summary"] = "ok" }));
        var failures = Enumerable.Range(0, 5).Select(_ => (Exception)new HttpRequestException("busy", null, HttpStatusCode.ServiceUnavailable)).ToArray();
        var model = new FlakyChatClient(script, failures);
        var options = Fast();
        options.ModelRetries = 2;
        var agent = new ComputerUseAgent(new FakeComputer(), new FakeAgentFactory(model), new NoAppsLauncher(), options);

        var result = await agent.RunAsync(Request());

        Assert.Equal(TaskOutcome.Failed, result.Outcome);
        Assert.Equal(3, model.Calls);
    }

    [Theory]
    [InlineData(429, true)]
    [InlineData(503, true)]
    [InlineData(529, true)]
    [InlineData(400, false)]
    [InlineData(401, false)]
    [InlineData(403, false)]
    public void Transient_errors_are_recognised_by_status(int status, bool transient) =>
        Assert.Equal(transient, TransientErrors.IsTransient(new HttpRequestException("x", null, (HttpStatusCode)status), CancellationToken.None));

    [Fact]
    public void Cancellation_and_timeouts_are_never_retried()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.False(TransientErrors.IsTransient(new TaskCanceledException(), cts.Token));
        // A model that did not answer in time is not asked again: it is most likely still working on the first copy.
        Assert.False(TransientErrors.IsTransient(new TaskCanceledException(), CancellationToken.None));
        Assert.False(TransientErrors.IsTransient(new TimeoutException(), CancellationToken.None));
    }

    // ---- recording ------------------------------------------------------------------------------

    [Fact]
    public async Task Recording_writes_the_task_steps_screenshots_and_result_without_secrets()
    {
        var dir = Path.Combine(Path.GetTempPath(), "flowdesk-recording-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var model = new ScriptedChatClient(
                ScriptedChatClient.Call("click", new() { ["x"] = 10, ["y"] = 10 }, say: "Clicking. Key sk-ant-" + "leaked-0123456789abcdefghij"),
                ScriptedChatClient.Call("task_complete", new() { ["summary"] = "Saved." }));
            var recorder = new FileSessionRecorder(dir);
            var agent = new ComputerUseAgent(new FakeComputer(320, 200), new FakeAgentFactory(model), new NoAppsLauncher(), Fast(), recorder: recorder);

            await agent.RunAsync(Request());

            var folder = Assert.Single(Directory.GetDirectories(dir));
            Assert.EndsWith("-t1", folder);
            var task = File.ReadAllText(Path.Combine(folder, "task.json"));
            Assert.Contains("Ada Lovelace", task);
            Assert.DoesNotContain("sk-ant-test", task);
            var steps = File.ReadAllText(Path.Combine(folder, "steps.jsonl"));
            Assert.Contains("\"kind\":\"action\"", steps);
            Assert.DoesNotContain("sk-ant-leaked", steps);
            Assert.True(File.Exists(Path.Combine(folder, "0001.jpg")));
            Assert.Contains("succeeded", File.ReadAllText(Path.Combine(folder, "result.json")), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Recordings_older_than_the_retention_period_are_deleted()
    {
        var dir = Path.Combine(Path.GetTempPath(), "flowdesk-recording-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var old = Directory.CreateDirectory(Path.Combine(dir, "20000101-000000-old")).FullName;
            Directory.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-8));
            var recent = Directory.CreateDirectory(Path.Combine(dir, "recent")).FullName;
            Directory.SetLastWriteTimeUtc(recent, DateTime.UtcNow.AddDays(-6));

            using (new FileSessionRecorder(dir).Start(Request())) { }

            Assert.False(Directory.Exists(old));
            Assert.True(Directory.Exists(recent));
            Assert.Equal(2, Directory.GetDirectories(dir).Length);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void A_recorder_that_cannot_write_does_not_stop_the_task()
    {
        var file = Path.GetTempFileName(); // a file where the folder should be
        try
        {
            using var recording = new FileSessionRecorder(file).Start(Request());
            recording.Event(1, "action", "Clicked");
            recording.Finish(new TaskResult { TaskId = "t1", Outcome = TaskOutcome.Succeeded, Summary = "ok" });
        }
        finally
        {
            File.Delete(file);
        }
    }
}
