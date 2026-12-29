using FlowDesk.Contracts;
using Microsoft.Extensions.AI;

namespace FlowDesk.Agent.Tests;

/// <summary>A computer's applications: some listed in FlowDesk's settings, some found installed. Records each start.</summary>
internal sealed class FakeLauncher : IApplicationLauncher
{
    public List<AllowedApplication> Listed { get; } = [];
    public List<ApplicationEntry> InstalledApps { get; } =
    [
        Installed("Excel", @"C:\Office\EXCEL.EXE"),
        Installed("Outlook (classic)", @"C:\Office\OUTLOOK.EXE"),
        Installed("Notepad", @"C:\Windows\notepad.exe"),
        // Starts through a launcher, so the program that shows its window is not known in advance.
        Installed("LegacyERP Client 7", null),
        Installed("LegacyERP Client 7 Safe Mode", null),
        Installed("Tally Prime", @"C:\Tally\tally.exe"),
        Installed("Tally ERP 9", @"C:\Tally9\tally9.exe"),
    ];
    public bool OnlyListed { get; set; }
    public List<string> Started { get; } = [];
    public Action<ApplicationEntry>? OnStart { get; set; }

    public IReadOnlyList<AllowedApplication> Applications => Listed;
    public IReadOnlyList<ApplicationEntry> Installed(bool refresh = false) => OnlyListed ? [] : InstalledApps;

    public bool TryLaunch(ApplicationEntry application, out string message, out int? processId)
    {
        Started.Add(application.Name);
        processId = null;
        message = $"Started {application.Name}.";
        OnStart?.Invoke(application);
        return true;
    }

    public static ApplicationEntry Installed(string name, string? exe) =>
        new(name, $@"C:\StartMenu\{name}.lnk", null, exe, ApplicationSource.Installed);
}

/// <summary>The desktop's windows, front first. A window added "later" appears after that many looks.</summary>
internal sealed class FakeDesktop : IApplicationWindows
{
    private readonly List<(int Due, AppWindow Window)> _later = [];
    private long _next = 100;
    public List<AppWindow> Windows { get; } = [];
    public List<AppWindow> Fronted { get; } = [];
    public bool RefuseFront { get; set; }
    public int Looks { get; private set; }

    public AppWindow Add(string exe, int processId)
    {
        var window = new AppWindow(_next++, processId, exe);
        Windows.Insert(0, window);
        return window;
    }

    public void AddLater(string exe, int processId, int afterLooks) => _later.Add((Looks + afterLooks, new AppWindow(_next++, processId, exe)));

    public void Close(string exe) => Windows.RemoveAll(w => w.ExecutablePath == exe);

    public IReadOnlyList<AppWindow> List()
    {
        Looks++;
        foreach (var due in _later.Where(l => l.Due <= Looks).ToList())
        {
            Windows.Insert(0, due.Window);
            _later.Remove(due);
        }
        return Windows.ToList();
    }

    public bool BringToFront(AppWindow window)
    {
        Fronted.Add(window);
        if (RefuseFront || !Windows.Remove(window)) return false;
        Windows.Insert(0, window);
        return true;
    }
}

/// <summary>Keeps the task's applications so tests can see what the window limit would allow.</summary>
internal sealed class ScopeGuard : IWindowGuard
{
    public TaskApplications? Scope { get; private set; }
    public IReadOnlyList<string> AllowedNames { get; } = [];
    public bool Active => false;
    public void BeginTask(TaskApplications applications) => Scope = applications;
    public string? CheckPoint(ScreenPoint point) => null;
    public string? CheckForeground() => null;
    public string? CheckProcess(int processId) => null;
}

public class ApplicationCatalogTests
{
    private static ApplicationCatalog Catalog(Dictionary<string, string>? names = null, Action<FakeLauncher>? setUp = null)
    {
        var launcher = new FakeLauncher();
        setUp?.Invoke(launcher);
        return new ApplicationCatalog(launcher, names);
    }

    [Theory]
    [InlineData("excel", "Excel")]
    [InlineData("EXCEL", "Excel")]
    [InlineData("outlook", "Outlook (classic)")]
    [InlineData("Outlook classic", "Outlook (classic)")]
    [InlineData("notepad", "Notepad")]
    [InlineData("legacyerp", "LegacyERP Client 7")]   // the shorter name wins over its "Safe Mode" variant
    [InlineData("legacy erp client", "LegacyERP Client 7")]
    public void Finds_installed_applications_by_the_name_people_use(string query, string expected)
    {
        Assert.Equal(expected, Catalog().Find(query).Match?.Name);
    }

    [Theory]
    [InlineData("notepad++", "Notepad++")]
    [InlineData("Notepad++", "Notepad++")]
    [InlineData("NOTEPAD ++", "Notepad++")]
    [InlineData("notepad", "Notepad")]
    [InlineData("c#", "C# Studio")]
    public void Plus_and_hash_signs_are_part_of_a_name(string query, string expected)
    {
        var catalog = Catalog(setUp: l =>
        {
            l.InstalledApps.Add(FakeLauncher.Installed("Notepad++", @"C:\Program Files\Notepad++\notepad++.exe"));
            l.InstalledApps.Add(FakeLauncher.Installed("C# Studio", null));
        });
        Assert.Equal(expected, catalog.Find(query).Match?.Name);
    }

    [Theory]
    [InlineData("Notepad++", "notepad++")]
    [InlineData("C# / .NET", "c# net")]
    [InlineData("Outlook (classic)", "outlook classic")]
    [InlineData("+ Add-in", "add in")]
    public void Normalize_keeps_plus_and_hash_after_a_name(string name, string expected)
    {
        Assert.Equal(expected, ApplicationCatalog.Normalize(name));
    }

    [Fact]
    public void Several_fitting_applications_are_a_question_and_unknown_names_find_nothing()
    {
        var tally = Catalog().Find("tally");
        Assert.Null(tally.Match);
        Assert.Equal(["Tally ERP 9", "Tally Prime"], tally.Candidates.Order());

        var none = Catalog().Find("photoshop");
        Assert.Null(none.Match);
        Assert.Empty(none.Candidates);
    }

    [Fact]
    public void Names_mapped_on_the_admin_page_lead_to_the_installed_application()
    {
        var catalog = Catalog(new() { ["ERP"] = "LegacyERP Client 7", ["Accounts"] = "Tally Prime", ["Ghost"] = "Not Installed" });

        Assert.Equal("LegacyERP Client 7", catalog.Find("erp").Match?.Name);
        Assert.Equal("Tally Prime", catalog.Find("accounts").Match?.Name);
        Assert.Null(catalog.Find("ghost").Match);       // a mapping can only lead to something installed or listed
        Assert.Equal([("ERP", "LegacyERP Client 7"), ("Accounts", "Tally Prime"), ("Ghost", "Not Installed")], catalog.Names);
    }

    private static readonly HashSet<string> OnThisComputer = new(StringComparer.OrdinalIgnoreCase)
    {
        @"C:\Apps\Billing\billing.exe", @"C:\Tools\cmd.exe",
    };

    [Fact]
    public void Names_can_lead_to_a_program_path_on_this_computer()
    {
        var catalog = new ApplicationCatalog(new FakeLauncher(), new Dictionary<string, string>
        {
            ["Billing"] = @"C:\Apps\Billing\billing.exe",
            ["ERP"] = "LegacyERP Client 7",
        }, OnThisComputer.Contains);

        var billing = catalog.Find("billing").Match;
        Assert.NotNull(billing);
        Assert.Equal(ApplicationSource.AdminPage, billing.Source);
        Assert.Equal(@"C:\Apps\Billing\billing.exe", billing.Target);
        Assert.Equal(@"C:\Apps\Billing\billing.exe", billing.ExecutablePath);
        Assert.Equal("LegacyERP Client 7", catalog.Find("erp").Match?.Name);
        Assert.Equal(["Billing"], catalog.Programs.Select(p => p.Name));
        Assert.Equal([("ERP", "LegacyERP Client 7")], catalog.Names);
        Assert.Empty(catalog.Problems);
        Assert.Contains("Also set up on this computer: Billing.", SystemPrompt.Build(new ScreenSize(1280, 800), catalog, false, false));
    }

    [Theory]
    [InlineData(@"C:\Apps\Missing\missing.exe", "not on this computer")]
    [InlineData(@"\\server\share\billing.exe", "network path")]
    [InlineData(@"C:\Tools\cmd.exe", "command shell or system tool")]
    [InlineData(@"C:\Windows\System32\tool.exe", "command shell or system tool")]
    [InlineData(@"C:\Apps\billing.bat", "not the full path of a program")]
    [InlineData(@"Apps\billing.exe", "not the full path of a program")]
    public void Program_paths_that_cannot_be_used_say_why_and_open_nothing_else(string path, string reason)
    {
        // "Tally" alone would match Tally Prime or Tally ERP 9: a refused path must not fall back to them.
        var catalog = new ApplicationCatalog(new FakeLauncher(), new Dictionary<string, string> { ["Tally Prime"] = path },
            p => OnThisComputer.Contains(p) || p.StartsWith(@"C:\Windows\", StringComparison.OrdinalIgnoreCase));

        var lookup = catalog.Find("tally prime");
        if (path.StartsWith(@"C:\Windows\") && !OperatingSystem.IsWindows())
            return; // the Windows folder is only known on Windows
        Assert.Null(lookup.Match);
        Assert.Contains(reason, lookup.Problem);
        Assert.Contains(reason, Assert.Single(catalog.Problems));
        Assert.Empty(catalog.Programs);
    }

    [Fact]
    public void Program_paths_are_ignored_when_only_listed_applications_may_open()
    {
        var catalog = new ApplicationCatalog(new FakeLauncher { OnlyListed = true },
            new Dictionary<string, string> { ["Billing"] = @"C:\Apps\Billing\billing.exe" }, OnThisComputer.Contains);

        var lookup = catalog.Find("billing");
        Assert.Null(lookup.Match);
        Assert.Contains("only the applications listed", lookup.Problem);
        Assert.False(catalog.CanOpen);
    }

    [Fact]
    public void Listed_applications_come_first_and_only_listed_ones_count_when_the_settings_say_so()
    {
        var catalog = Catalog(setUp: l => l.Listed.Add(new AllowedApplication("Excel", @"D:\Portable\excel.exe")));
        Assert.Equal(ApplicationSource.Listed, catalog.Find("excel").Match!.Source);
        Assert.Equal(@"D:\Portable\excel.exe", catalog.Find("excel").Match!.ExecutablePath);

        var only = Catalog(setUp: l => { l.OnlyListed = true; l.Listed.Add(new AllowedApplication("Billing", @"C:\billing.exe")); });
        Assert.Equal("Billing", only.Find("billing").Match?.Name);
        Assert.Null(only.Find("excel").Match);
        Assert.True(only.CanOpen);
    }

    [Theory]
    [InlineData("Command Prompt", @"C:\Windows\System32\cmd.exe", true)]
    [InlineData("Windows PowerShell", @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe", true)]
    [InlineData("Shell", @"C:\tools\pwsh.exe", true)]
    [InlineData("Uninstall LegacyERP", @"C:\ERP\unins000.exe", true)]
    [InlineData("Terminal", null, true)]
    [InlineData("Registry Editor", null, true)]
    [InlineData("Excel", @"C:\Office\EXCEL.EXE", false)]
    [InlineData("LegacyERP Client 7", null, false)]
    public void Command_shells_and_system_tools_are_never_opened_from_the_installed_list(string name, string? exe, bool blocked)
    {
        Assert.Equal(blocked, ApplicationCatalog.IsBlocked(name, exe, $@"C:\StartMenu\{name}.lnk"));
        Assert.True(ApplicationCatalog.IsBlocked("Terminal", null, "shell:AppsFolder\\Microsoft.WindowsTerminal_8wekyb3d8bbwe!App"));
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

    private static ComputerUseTaskRequest Request(string? application = null, Dictionary<string, string>? names = null) => new()
    {
        TaskId = "t1",
        Instructions = "Open the customer list.",
        Application = application,
        ApplicationNames = names,
        Llm = new LlmSettings { Provider = LlmProviders.OpenAICompatible, Model = "test-model", ApiKey = "", Endpoint = "http://model-server:11434/v1" },
    };

    private static List<string> AllToolResults(ScriptedChatClient model) =>
        model.Requests.SelectMany(r => r).SelectMany(m => m.Contents.OfType<FunctionResultContent>())
            .Select(r => r.Result?.ToString() ?? "").Distinct().ToList();

    private static ScriptedChatClient Model(string tool, string name) => new(
        ScriptedChatClient.Call(tool, new() { ["name"] = name }),
        ScriptedChatClient.Call("task_failed", new() { ["reason"] = "stop" }));

    [Fact]
    public async Task Opens_an_installed_application_by_name_and_brings_its_window_forward_once_it_appears()
    {
        var model = Model("open_application", "excel");
        var launcher = new FakeLauncher();
        var desktop = new FakeDesktop();
        desktop.Add(@"C:\Browser\browser.exe", 10);
        launcher.OnStart = _ => desktop.AddLater(@"C:\Office\EXCEL.EXE", 20, afterLooks: 3);
        var agent = new ComputerUseAgent(new FakeComputer(), new FakeAgentFactory(model), launcher, Fast(), applicationWindows: desktop);

        await agent.RunAsync(Request());

        Assert.Equal(["Excel"], launcher.Started);
        Assert.Equal(@"C:\Office\EXCEL.EXE", desktop.Fronted.Single().ExecutablePath);
        Assert.Contains(AllToolResults(model), r => r.Contains("Started Excel. Its window is in front"));
    }

    [Fact]
    public async Task An_application_that_starts_through_a_launcher_is_known_by_its_new_window_and_the_window_limit_follows_it()
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("open_application", new() { ["name"] = "ERP" }),
            ScriptedChatClient.Call("switch_to_application", new() { ["name"] = "ERP" }),
            ScriptedChatClient.Call("task_failed", new() { ["reason"] = "stop" }));
        var launcher = new FakeLauncher();
        var desktop = new FakeDesktop();
        desktop.Add(@"C:\Browser\browser.exe", 10);
        launcher.OnStart = _ => desktop.AddLater(@"C:\LegacyERP\bin\erpmain.exe", 30, afterLooks: 2);
        var guard = new ScopeGuard();
        var factory = new FakeAgentFactory(model);
        var agent = new ComputerUseAgent(new FakeComputer(), factory, launcher, Fast(), windowGuard: guard, applicationWindows: desktop);

        await agent.RunAsync(Request(names: new() { ["ERP"] = "LegacyERP Client 7" }));

        Assert.Equal(["LegacyERP Client 7"], launcher.Started);
        Assert.Equal("LegacyERP Client 7", guard.Scope!.Owner(@"C:\LegacyERP\bin\erpmain.exe", 30));
        Assert.Null(guard.Scope.Owner(@"C:\Browser\browser.exe", 10));
        var results = AllToolResults(model);
        Assert.Contains(results, r => r.Contains("Started LegacyERP Client 7. Its window is in front"));
        Assert.Contains(results, r => r.Contains("Switched to LegacyERP Client 7; its window is in front"));
        Assert.Contains("\"ERP\" is LegacyERP Client 7", factory.Options!.ChatOptions!.Instructions);
    }

    [Fact]
    public async Task An_application_that_is_already_open_is_brought_forward_instead_of_started_again()
    {
        var model = Model("open_application", "Notepad");
        var launcher = new FakeLauncher();
        var desktop = new FakeDesktop();
        desktop.Add(@"C:\Windows\notepad.exe", 40);
        desktop.Add(@"C:\Browser\browser.exe", 10);
        var agent = new ComputerUseAgent(new FakeComputer(), new FakeAgentFactory(model), launcher, Fast(), applicationWindows: desktop);

        await agent.RunAsync(Request());

        Assert.Empty(launcher.Started);
        Assert.Equal(@"C:\Windows\notepad.exe", desktop.Windows[0].ExecutablePath);
        Assert.Contains(AllToolResults(model), r => r.Contains("Notepad was already open; its window is now in front"));
        // What is open may be someone's work: the model is told to start a new document instead.
        Assert.Contains(AllToolResults(model), r => r.Contains("start a new document, tab or record"));
    }

    private static List<string> TextsSentToModel(ScriptedChatClient model) =>
        model.Requests.SelectMany(r => r).Where(m => m.Role == ChatRole.User).SelectMany(m => m.Contents.OfType<TextContent>())
            .Select(t => t.Text).ToList();

    [Fact]
    public async Task An_application_the_task_names_that_is_already_open_gets_a_new_document_first()
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("press_keys", new() { ["keys"] = "ctrl+n" }),
            ScriptedChatClient.Call("task_failed", new() { ["reason"] = "stop" }));
        var launcher = new FakeLauncher();
        var desktop = new FakeDesktop();
        desktop.Add(@"C:\Windows\notepad.exe", 40);
        var agent = new ComputerUseAgent(new FakeComputer(), new FakeAgentFactory(model), launcher, Fast(), applicationWindows: desktop);

        await agent.RunAsync(Request("notepad"));

        Assert.Empty(launcher.Started);
        var first = TextsSentToModel(model)[0];
        Assert.Contains("Before you started, FlowDesk opened notepad", first);
        Assert.Contains("Notepad was already open", first);
        Assert.Contains("Your first step: start a new document, tab or record", first);
        // Every screenshot repeats it, next to the application's state.
        Assert.Contains(TextsSentToModel(model), t => t.Contains("Notepad open (it was already open when the task began: do the task in a new document"));
    }

    [Fact]
    public async Task An_application_the_task_started_is_not_called_someone_elses_work()
    {
        var model = new ScriptedChatClient(ScriptedChatClient.Call("task_failed", new() { ["reason"] = "stop" }));
        var launcher = new FakeLauncher();
        var desktop = new FakeDesktop();
        launcher.OnStart = _ => desktop.AddLater(@"C:\Office\EXCEL.EXE", 20, afterLooks: 1);
        var agent = new ComputerUseAgent(new FakeComputer(), new FakeAgentFactory(model), launcher, Fast(), applicationWindows: desktop);

        await agent.RunAsync(Request("excel"));

        var first = TextsSentToModel(model)[0];
        Assert.Contains("Started Excel. Its window is in front", first);
        Assert.Contains("some applications reopen their last files", first);
        Assert.DoesNotContain("Your first step", first);
        Assert.DoesNotContain(TextsSentToModel(model), t => t.Contains("it was already open when the task began"));
    }

    [Fact]
    public async Task Unclear_unknown_and_disallowed_names_open_nothing_and_say_why()
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("open_application", new() { ["name"] = "tally" }),
            ScriptedChatClient.Call("open_application", new() { ["name"] = "photoshop" }),
            ScriptedChatClient.Call("task_failed", new() { ["reason"] = "stop" }));
        var launcher = new FakeLauncher();
        var agent = new ComputerUseAgent(new FakeComputer(), new FakeAgentFactory(model), launcher, Fast(), applicationWindows: new FakeDesktop());

        await agent.RunAsync(Request());

        Assert.Empty(launcher.Started);
        var results = AllToolResults(model);
        Assert.Contains(results, r => r.Contains("Several applications could be 'tally'") && r.Contains("\"Tally Prime\"") && r.Contains("\"Tally ERP 9\""));
        Assert.Contains(results, r => r.Contains("No application called 'photoshop' is installed"));
    }

    [Fact]
    public async Task With_only_listed_applications_nothing_else_opens()
    {
        var model = Model("open_application", "excel");
        var launcher = new FakeLauncher { OnlyListed = true };
        launcher.Listed.Add(new AllowedApplication("Billing", @"C:\billing.exe"));
        var factory = new FakeAgentFactory(model);
        var agent = new ComputerUseAgent(new FakeComputer(), factory, launcher, Fast(), applicationWindows: new FakeDesktop());

        await agent.RunAsync(Request());

        Assert.Empty(launcher.Started);
        Assert.Contains(AllToolResults(model), r => r.Contains("'excel' is not one of the applications FlowDesk may open on this computer: Billing"));
        Assert.Contains("Applications you may open with open_application: Billing.", factory.Options!.ChatOptions!.Instructions);
    }

    [Fact]
    public async Task Says_so_when_no_window_appears_or_it_cannot_come_forward()
    {
        var model = Model("open_application", "excel");
        var agent = new ComputerUseAgent(new FakeComputer(), new FakeAgentFactory(model), new FakeLauncher(), Fast(startTimeoutMs: 50),
            applicationWindows: new FakeDesktop());
        await agent.RunAsync(Request());
        Assert.Contains(AllToolResults(model), r => r.Contains("No window of it has appeared yet") && r.Contains("switch_to_application"));

        var model2 = Model("open_application", "excel");
        var launcher2 = new FakeLauncher();
        var desktop2 = new FakeDesktop { RefuseFront = true };
        launcher2.OnStart = _ => desktop2.AddLater(@"C:\Office\EXCEL.EXE", 20, afterLooks: 1);
        var agent2 = new ComputerUseAgent(new FakeComputer(), new FakeAgentFactory(model2), launcher2, Fast(startTimeoutMs: 50), applicationWindows: desktop2);
        await agent2.RunAsync(Request());
        Assert.Contains(AllToolResults(model2), r => r.Contains("Windows did not let FlowDesk bring its window to the front"));
    }

    [Fact]
    public async Task Switch_to_application_needs_an_open_window()
    {
        var model = Model("switch_to_application", "excel");
        var agent = new ComputerUseAgent(new FakeComputer(), new FakeAgentFactory(model), new FakeLauncher(), Fast(), applicationWindows: new FakeDesktop());

        await agent.RunAsync(Request());

        Assert.Contains(AllToolResults(model), r => r.Contains("No open window of Excel was found. Open it with open_application."));
    }

    [Fact]
    public async Task Switch_to_application_is_offered_only_where_FlowDesk_can_see_windows()
    {
        var factory = new FakeAgentFactory(Model("task_failed", "x"));
        var agent = new ComputerUseAgent(new FakeComputer(), factory, new FakeLauncher(), Fast());

        await agent.RunAsync(Request());

        var tools = factory.Options!.ChatOptions!.Tools!.Select(t => t.Name).ToList();
        Assert.Contains("open_application", tools);
        Assert.DoesNotContain("switch_to_application", tools);
        Assert.DoesNotContain("switch_to_application", factory.Options.ChatOptions.Instructions);
        Assert.Contains("by the name the task uses or the name in the Start menu", factory.Options.ChatOptions.Instructions);
    }

    [Fact]
    public async Task Nothing_to_open_means_no_open_application_tool()
    {
        var factory = new FakeAgentFactory(Model("task_failed", "x"));
        var agent = new ComputerUseAgent(new FakeComputer(), factory, new NoAppsLauncher(), Fast(), applicationWindows: new FakeDesktop());

        await agent.RunAsync(Request());

        Assert.DoesNotContain(factory.Options!.ChatOptions!.Tools!, t => t.Name is "open_application" or "switch_to_application");
        Assert.Contains("No applications can be opened by name here", factory.Options.ChatOptions.Instructions);
    }

    [Fact]
    public async Task The_tasks_application_is_opened_before_the_first_screenshot()
    {
        var model = new ScriptedChatClient(ScriptedChatClient.Call("task_failed", new() { ["reason"] = "stop" }));
        var launcher = new FakeLauncher();
        var desktop = new FakeDesktop();
        launcher.OnStart = _ => desktop.AddLater(@"C:\Tally\tally.exe", 50, afterLooks: 1);
        var progress = new List<TaskProgress>();
        var agent = new ComputerUseAgent(new FakeComputer(), new FakeAgentFactory(model), launcher, Fast(), applicationWindows: desktop);

        await agent.RunAsync(Request(application: "Tally Prime"), new SyncProgress<TaskProgress>(progress.Add));

        Assert.Equal(["Tally Prime"], launcher.Started);
        Assert.Contains(progress, p => p.Kind == ProgressKind.Info && p.Message.Contains("Started Tally Prime. Its window is in front"));
    }

    [Fact]
    public async Task A_task_that_closes_the_application_can_still_be_confirmed()
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("open_application", new() { ["name"] = "Notepad" }),
            ScriptedChatClient.Call("press_keys", new() { ["keys"] = "alt+f4" }),
            ScriptedChatClient.Call("task_complete", new() { ["summary"] = "Saved the file and closed Notepad." }));
        var checker = new ScriptedChatClient(ScriptedChatClient.Say("CONFIRMED"));
        var desktop = new FakeDesktop();
        desktop.Add(@"C:\Windows\notepad.exe", 40);
        var factory = new FakeAgentFactory(model, checker);
        var options = Fast();
        options.VerifyCompletion = true;
        var agent = new ComputerUseAgent(new FakeComputer(), factory, new FakeLauncher(), options, applicationWindows: desktop);

        // Notepad's window disappears after Alt+F4.
        var result = await agent.RunAsync(Request(), new SyncProgress<TaskProgress>(p =>
        {
            if (p.Kind == ProgressKind.Action && p.Message.StartsWith("Pressed")) desktop.Close(@"C:\Windows\notepad.exe");
        }));

        Assert.Equal(TaskOutcome.Succeeded, result.Outcome);
        var instructions = factory.Options!.ChatOptions!.Instructions!;
        Assert.Contains("logging out, closing the application or going back to a start screen", instructions);
        Assert.Contains("which of the applications you use have a window open", instructions);

        // The model is told Notepad is closed after Alt+F4; the earlier status ("open") is trimmed.
        var texts = model.Requests[^1].SelectMany(m => m.Contents.OfType<TextContent>()).Select(t => t.Text).ToList();
        Assert.Contains("Applications right now: Notepad closed (no window).", texts);
        Assert.Contains("[Earlier application status removed.]", texts);

        // The check is told the same, since the screenshot alone cannot show it is gone.
        var checkText = string.Join("\n", checker.Requests[0].SelectMany(m => m.Contents.OfType<TextContent>()).Select(t => t.Text));
        Assert.Contains("FlowDesk sees (from Windows, not the screenshot): Applications right now: Notepad closed (no window).", checkText);
    }
}

public class SavedProofTests
{
    private static ComputerUseOptions Fast() => new() { SettleDelay = TimeSpan.Zero, TypingDelay = TimeSpan.Zero };

    private static ComputerUseTaskRequest Request() => new()
    {
        TaskId = "t1",
        Instructions = "Sign in, add the customer, then log out.",
        Llm = new LlmSettings { Provider = LlmProviders.OpenAICompatible, Model = "test-model", ApiKey = "", Endpoint = "http://model-server:11434/v1" },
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
        Assert.Contains(sent.OfType<TextContent>(), t => t.Text == "Proof 1");
        Assert.Equal(2, sent.OfType<DataContent>().Count()); // the proof and the screen now
        // The screens come first; what the agent says about them (its notes and report) only after the last one.
        var lastImage = sent.FindLastIndex(c => c is DataContent);
        var claims = sent.FindIndex(c => c is TextContent t && t.Text.Contains("Proof 1: Customer Acme saved, confirmation shown"));
        Assert.True(claims > lastImage, "the agent's notes must follow the screens");
        Assert.Contains("The agent reports: Added Acme and logged out.", ((TextContent)sent[claims]).Text);
        Assert.DoesNotContain(sent.Take(lastImage).OfType<TextContent>(), t => t.Text.Contains("Added Acme"));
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

        var texts = checker.Requests[0].SelectMany(m => m.Contents.OfType<TextContent>()).Select(t => t.Text).ToList();
        Assert.Equal(["Proof 1", "Proof 2", "Proof 3"], texts.Where(t => t.StartsWith("Proof ")));
        Assert.Contains("Proof 1: Row 2 saved\nProof 2: Row 3 saved\nProof 3: Row 4 saved\n", texts[^1]);
        var told = model.Requests[^1].SelectMany(m => m.Contents.OfType<TextContent>()).Select(t => t.Text)
            .First(t => t.StartsWith("You called task_complete"));
        Assert.Contains("Do not redo work you already saw saved", told);
        Assert.Contains("do not sign in again to check", told);
    }

}
