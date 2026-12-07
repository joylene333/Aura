using Aura.Contracts;
using Microsoft.Extensions.AI;

namespace Aura.Agent.Tests;

/// <summary>Allows "ERP"; records each start and hands out process 4242.</summary>
internal sealed class ErpLauncher : IApplicationLauncher
{
    public IReadOnlyList<AllowedApplication> Applications { get; } = [new("ERP", @"C:\ERP\erp.exe")];
    public int Starts { get; private set; }

    public bool TryLaunch(string name, out string message, out int? processId)
    {
        processId = null;
        if (this.Find(name) is not { } app)
        {
            message = $"'{name}' is not allowed. Allowed: ERP.";
            return false;
        }
        Starts++;
        processId = 4242;
        message = $"Started {app.Name}.";
        return true;
    }
}

/// <summary>Answers each Activate call from a script; the last answer repeats.</summary>
internal sealed class FakeApplicationWindows(params WindowActivation[] answers) : IApplicationWindows
{
    public List<(string Name, int? ProcessId)> Calls { get; } = [];
    public bool Open { get; set; } = true;

    public bool HasWindow(AllowedApplication application) => Open;

    public WindowActivation Activate(AllowedApplication application, int? processId = null)
    {
        Calls.Add((application.Name, processId));
        return answers.Length == 0 ? WindowActivation.NotFound : answers[Math.Min(Calls.Count - 1, answers.Length - 1)];
    }
}

public class ApplicationWindowTests
{
    private static ComputerUseOptions Fast(int startTimeoutMs = 10_000) => new()
    {
        SettleDelay = TimeSpan.Zero,
        TypingDelay = TimeSpan.Zero,
        ApplicationPollInterval = TimeSpan.FromMilliseconds(1),
        ApplicationStartTimeout = TimeSpan.FromMilliseconds(startTimeoutMs),
        ApplicationStartWait = TimeSpan.Zero,
        VerifyCompletion = false,
    };

    private static ComputerUseTaskRequest Request(string? application = null) => new()
    {
        TaskId = "t1",
        Instructions = "Open the customer list.",
        Application = application,
        Llm = new LlmSettings { Provider = LlmProviders.OpenAICompatible, Model = "test-model", ApiKey = "", Endpoint = "http://localhost:11434/v1" },
    };

    private static List<string> AllToolResults(ScriptedChatClient model) =>
        model.Requests.SelectMany(r => r).SelectMany(m => m.Contents.OfType<FunctionResultContent>())
            .Select(r => r.Result?.ToString() ?? "").Distinct().ToList();

    private static ScriptedChatClient Model(string tool) => new(
        ScriptedChatClient.Call(tool, new() { ["name"] = "erp" }),
        ScriptedChatClient.Call("task_failed", new() { ["reason"] = "stop" }));

    [Fact]
    public async Task Open_application_brings_an_already_open_application_forward_instead_of_starting_it_again()
    {
        var model = Model("open_application");
        var launcher = new ErpLauncher();
        var windows = new FakeApplicationWindows(WindowActivation.Activated);
        var agent = new ComputerUseAgent(new FakeComputer(), new FakeAgentFactory(model), launcher, Fast(), applicationWindows: windows);

        await agent.RunAsync(Request());

        Assert.Equal(0, launcher.Starts);
        Assert.Equal([("ERP", (int?)null)], windows.Calls);
        Assert.Contains(AllToolResults(model), r => r.Contains("ERP was already open; its window is now in front"));
    }

    [Fact]
    public async Task Open_application_starts_the_application_and_brings_its_window_forward_once_it_appears()
    {
        var model = Model("open_application");
        var launcher = new ErpLauncher();
        // Not open yet, still starting twice, then its window shows and comes forward.
        var windows = new FakeApplicationWindows(WindowActivation.NotFound, WindowActivation.NotFound, WindowActivation.NotFound,
            WindowActivation.Activated);
        var agent = new ComputerUseAgent(new FakeComputer(), new FakeAgentFactory(model), launcher, Fast(), applicationWindows: windows);

        await agent.RunAsync(Request());

        Assert.Equal(1, launcher.Starts);
        Assert.Equal(4, windows.Calls.Count);
        Assert.All(windows.Calls.Skip(1), c => Assert.Equal(4242, c.ProcessId));
        Assert.Contains(AllToolResults(model), r => r.Contains("Started ERP. Its window is in front"));
    }

    [Fact]
    public async Task Open_application_says_so_when_no_window_appears_or_it_cannot_come_forward()
    {
        var model = Model("open_application");
        var agent = new ComputerUseAgent(new FakeComputer(), new FakeAgentFactory(model), new ErpLauncher(), Fast(startTimeoutMs: 50),
            applicationWindows: new FakeApplicationWindows(WindowActivation.NotFound));
        await agent.RunAsync(Request());
        Assert.Contains(AllToolResults(model), r => r.Contains("No window of it has appeared yet") && r.Contains("switch_to_application"));

        var model2 = Model("open_application");
        var agent2 = new ComputerUseAgent(new FakeComputer(), new FakeAgentFactory(model2), new ErpLauncher(), Fast(startTimeoutMs: 50),
            applicationWindows: new FakeApplicationWindows(WindowActivation.NotFound, WindowActivation.NotInFront));
        await agent2.RunAsync(Request());
        Assert.Contains(AllToolResults(model2), r => r.Contains("Windows did not let Aura bring its window to the front"));
    }

    [Fact]
    public async Task Switch_to_application_brings_an_open_application_forward()
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("switch_to_application", new() { ["name"] = "ERP" }),
            ScriptedChatClient.Call("switch_to_application", new() { ["name"] = "cmd" }),
            ScriptedChatClient.Call("task_failed", new() { ["reason"] = "stop" }));
        var launcher = new ErpLauncher();
        var factory = new FakeAgentFactory(model);
        var agent = new ComputerUseAgent(new FakeComputer(), factory, launcher, Fast(),
            applicationWindows: new FakeApplicationWindows(WindowActivation.Activated));

        await agent.RunAsync(Request());

        var results = AllToolResults(model);
        Assert.Contains(results, r => r.Contains("Switched to ERP; its window is in front"));
        Assert.Contains(results, r => r.Contains("'cmd' is not one of the allowed applications"));
        Assert.Equal(0, launcher.Starts);
        Assert.Contains("switch_to_application", factory.Options!.ChatOptions!.Instructions);
    }

    [Fact]
    public async Task Switch_to_application_tells_the_model_to_open_an_application_that_is_not_running()
    {
        var model = Model("switch_to_application");
        var agent = new ComputerUseAgent(new FakeComputer(), new FakeAgentFactory(model), new ErpLauncher(), Fast(),
            applicationWindows: new FakeApplicationWindows(WindowActivation.NotFound));

        await agent.RunAsync(Request());

        Assert.Contains(AllToolResults(model), r => r.Contains("ERP has no open window. Start it with open_application."));
    }

    [Fact]
    public async Task Switch_to_application_is_offered_only_where_Aura_can_see_windows()
    {
        var factory = new FakeAgentFactory(Model("task_failed"));
        var agent = new ComputerUseAgent(new FakeComputer(), factory, new ErpLauncher(), Fast());

        await agent.RunAsync(Request());

        var tools = factory.Options!.ChatOptions!.Tools!.Select(t => t.Name).ToList();
        Assert.Contains("open_application", tools);
        Assert.DoesNotContain("switch_to_application", tools);
        Assert.DoesNotContain("switch_to_application", factory.Options.ChatOptions.Instructions);
    }

    [Fact]
    public async Task The_tasks_application_is_brought_to_the_front_before_the_first_screenshot()
    {
        var model = new ScriptedChatClient(ScriptedChatClient.Call("task_failed", new() { ["reason"] = "stop" }));
        var launcher = new ErpLauncher();
        var windows = new FakeApplicationWindows(WindowActivation.NotFound, WindowActivation.Activated);
        var progress = new List<TaskProgress>();
        var agent = new ComputerUseAgent(new FakeComputer(), new FakeAgentFactory(model), launcher, Fast(), applicationWindows: windows);

        await agent.RunAsync(Request(application: "ERP"), new SyncProgress<TaskProgress>(progress.Add));

        Assert.Equal(1, launcher.Starts);
        Assert.Equal(2, windows.Calls.Count);
        Assert.Contains(progress, p => p.Kind == ProgressKind.Info && p.Message.Contains("Started ERP. Its window is in front"));
    }

    [Fact]
    public async Task A_task_that_closes_the_application_can_still_be_confirmed()
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("press_keys", new() { ["keys"] = "alt+f4" }),
            ScriptedChatClient.Call("task_complete", new() { ["summary"] = "Saved the three users, logged out and closed the ERP." }));
        var checker = new ScriptedChatClient(ScriptedChatClient.Say("CONFIRMED"));
        var windows = new FakeApplicationWindows(WindowActivation.Activated);
        var factory = new FakeAgentFactory(model, checker);
        var options = Fast();
        options.VerifyCompletion = true;
        var agent = new ComputerUseAgent(new FakeComputer(), factory, new ErpLauncher(), options, applicationWindows: windows);

        // The ERP's window disappears after Alt+F4.
        var progress = new List<TaskProgress>();
        var result = await agent.RunAsync(Request(), new SyncProgress<TaskProgress>(p =>
        {
            if (p.Kind == ProgressKind.Action) windows.Open = false;
        }));

        Assert.Equal(TaskOutcome.Succeeded, result.Outcome);
        var instructions = factory.Options!.ChatOptions!.Instructions!;
        Assert.Contains("logging out, closing the application or going back to a start screen", instructions);
        Assert.Contains("which allowed applications have a window open", instructions);

        // The model is told the ERP is closed after Alt+F4; the earlier status ("open") is trimmed.
        var texts = model.Requests[^1].SelectMany(m => m.Contents.OfType<TextContent>()).Select(t => t.Text).ToList();
        Assert.Contains("Allowed applications right now: ERP closed (no window).", texts);
        Assert.Contains("[Earlier application status removed.]", texts);

        // The check is told the same, since the screenshot alone cannot show the ERP is gone.
        var checkText = string.Join("\n", checker.Requests[0].SelectMany(m => m.Contents.OfType<TextContent>()).Select(t => t.Text));
        Assert.Contains("Aura sees (from Windows, not the screenshot): Allowed applications right now: ERP closed (no window).", checkText);
    }
}

public class SavedProofTests
{
    private static ComputerUseOptions Fast() => new() { SettleDelay = TimeSpan.Zero, TypingDelay = TimeSpan.Zero };

    private static ComputerUseTaskRequest Request() => new()
    {
        TaskId = "t1",
        Instructions = "Sign in, add the customer, then log out.",
        Llm = new LlmSettings { Provider = LlmProviders.OpenAICompatible, Model = "test-model", ApiKey = "", Endpoint = "http://localhost:11434/v1" },
    };

    [Fact]
    public async Task The_check_judges_the_work_from_the_screens_noted_as_saved_before_logging_out()
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("note_saved", new() { ["what"] = "Customer Acme saved, confirmation shown" }),
            ScriptedChatClient.Call("click", new() { ["x"] = 100, ["y"] = 100 }), // log out
            ScriptedChatClient.Call("task_complete", new() { ["summary"] = "Added Acme and logged out." }));
        var checker = new ScriptedChatClient(ScriptedChatClient.Say("CONFIRMED"));
        var factory = new FakeAgentFactory(model, checker);
        var progress = new List<TaskProgress>();
        var agent = new ComputerUseAgent(new FakeComputer(), factory, new NoAppsLauncher(), Fast());

        var result = await agent.RunAsync(Request(), new SyncProgress<TaskProgress>(progress.Add));

        Assert.Equal(TaskOutcome.Succeeded, result.Outcome);
        Assert.Contains(progress, p => p.Kind == ProgressKind.Info && p.Message == "Saved: Customer Acme saved, confirmation shown");
        var sent = checker.Requests[0].SelectMany(m => m.Contents).ToList();
        Assert.Contains(sent.OfType<TextContent>(), t => t.Text == "Proof 1, noted as: Customer Acme saved, confirmation shown");
        Assert.Equal(2, sent.OfType<DataContent>().Count()); // the proof and the screen now
        Assert.Contains("note_saved", factory.Options!.ChatOptions!.Instructions);
        Assert.Contains("Do not\n  sign in again or repeat any work", factory.Options.ChatOptions.Instructions);
    }

    [Fact]
    public async Task Only_the_latest_proof_screens_are_kept_and_an_unconfirmed_check_warns_against_redoing_work()
    {
        var steps = new List<Func<ChatResponse>>();
        for (var i = 1; i <= Tools.ComputerTools.MaxProofs + 1; i++)
            steps.Add(ScriptedChatClient.Call("note_saved", new() { ["what"] = $"Row {i} saved" }));
        steps.Add(ScriptedChatClient.Call("task_complete", new() { ["summary"] = "Done." }));
        steps.Add(ScriptedChatClient.Call("task_failed", new() { ["reason"] = "stop" }));
        var model = new ScriptedChatClient([.. steps]);
        var checker = new ScriptedChatClient(ScriptedChatClient.Say("NOT CONFIRMED: the screen shows a sign-in page."));
        var agent = new ComputerUseAgent(new FakeComputer(), new FakeAgentFactory(model, checker), new NoAppsLauncher(), Fast());

        await agent.RunAsync(Request());

        var proofs = checker.Requests[0].SelectMany(m => m.Contents.OfType<TextContent>()).Where(t => t.Text.StartsWith("Proof ")).Select(t => t.Text).ToList();
        Assert.Equal(["Proof 1, noted as: Row 2 saved", "Proof 2, noted as: Row 3 saved", "Proof 3, noted as: Row 4 saved"], proofs);
        var told = model.Requests[^1].SelectMany(m => m.Contents.OfType<TextContent>()).Select(t => t.Text)
            .First(t => t.StartsWith("You called task_complete"));
        Assert.Contains("Do not redo work you already saw saved", told);
        Assert.Contains("do not sign in again to check", told);
    }

}
