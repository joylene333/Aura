using Microsoft.Extensions.AI;
using System.Text.Json;
using FlowDesk.Agent.Hosting;
using FlowDesk.Agent.Routines;
using FlowDesk.Agent.Search;
using FlowDesk.Contracts;

namespace FlowDesk.Agent.Tests;

/// <summary>
/// Runs the real WebSocket host against a running FlowDesk server (`flowdesk-server`, see integrations/server).
/// Skipped unless FLOWDESK_LIVE_URL (ws://host:port) and FLOWDESK_LIVE_TOKEN are set.
/// The screen and the model are fakes; everything between them is real.
/// </summary>
public class LiveServerTests
{
    [LiveFact]
    public async Task Completes_a_task_from_a_live_server()
    {
        var url = Environment.GetEnvironmentVariable("FLOWDESK_LIVE_URL")!;
        var token = Environment.GetEnvironmentVariable("FLOWDESK_LIVE_TOKEN")!;

        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("click", new() { ["x"] = 200, ["y"] = 120 }, say: "Opening Customers > New."),
            ScriptedChatClient.Call("type_text", new() { ["text"] = "Ada Lovelace", ["x"] = 400, ["y"] = 220 }, say: "Filling in the name."),
            ScriptedChatClient.Call("ask_user", new() { ["question"] = "Save customer Ada Lovelace (ada@example.com)?", ["kind"] = "approval" }, say: "Everything is filled in."),
            ScriptedChatClient.Call("press_keys", new() { ["keys"] = "ctrl+s" }, say: "Saving."),
            ScriptedChatClient.Call("task_complete", new() { ["summary"] = "Saved customer Ada Lovelace (ada@example.com)." }));

        // Slow enough to watch in the chat.
        var options = new ComputerUseOptions { SettleDelay = TimeSpan.FromSeconds(2), ReportScreenshots = true };
        var computer = new DrawnErpComputer();
        await using var host = new SocketAgentHost(new SocketAgentHostOptions
        {
            ServerUrl = url,
            DeviceToken = token,
            MachineName = "LIVE-TEST",
        }, new ComputerUseAgent(computer, new FakeAgentFactory(model), new NoAppsLauncher(), options), new NoAppsLauncher());

        var finished = new TaskCompletionSource<TaskResult>();
        host.TaskFinished += r => finished.TrySetResult(r);
        await host.StartAsync();

        var result = await finished.Task.WaitAsync(TimeSpan.FromSeconds(180));
        Assert.Equal(TaskOutcome.Succeeded, result.Outcome);
        Assert.True(computer.Saved);
        await Task.Delay(1000); // let the result reach the server
    }
}

/// <summary>
/// Keeps a real FlowDesk host connected to a live FlowDesk server for FLOWDESK_LIVE_SECONDS, doing every task it is sent
/// with a fresh scripted model and a fresh screen, and writes each result as a JSON line to FLOWDESK_LIVE_RESULTS. A client on
/// the other side (Langflow's playground, an A2A client, or a script) can then try approvals, answers and stop against it.
/// </summary>
public class LiveServerHarness
{
    [LiveFact]
    public async Task Serves_tasks_from_a_live_server()
    {
        var seconds = int.TryParse(Environment.GetEnvironmentVariable("FLOWDESK_LIVE_SECONDS"), out var s) ? s : 0;
        if (seconds <= 0) return; // only when asked for
        var results = Environment.GetEnvironmentVariable("FLOWDESK_LIVE_RESULTS") ?? Path.Combine(Path.GetTempPath(), "flowdesk-live-results.jsonl");

        var options = new ComputerUseOptions { SettleDelay = TimeSpan.FromSeconds(1.5), ReportScreenshots = true };
        var computer = new DrawnErpComputer();
        var factory = new PerTaskAgentFactory(() => { computer.Reset(); return new ScriptedChatClient(
            ScriptedChatClient.Call("click", new() { ["x"] = 200, ["y"] = 120 }, say: "Opening Customers > New."),
            ScriptedChatClient.Call("click", new() { ["x"] = 400, ["y"] = 220 }),
            ScriptedChatClient.Call("type_text", new() { ["text"] = "Ada Lovelace", ["x"] = 400, ["y"] = 220 }, say: "Filling in the name."),
            ScriptedChatClient.Call("click", new() { ["x"] = 400, ["y"] = 300 }),
            ScriptedChatClient.Call("type_text", new() { ["text"] = "ada@example.com", ["x"] = 400, ["y"] = 300 }),
            ScriptedChatClient.Call("ask_user", new() { ["question"] = "Save customer Ada Lovelace?", ["kind"] = "approval" }, say: "Everything is filled in."),
            ScriptedChatClient.Call("click", new() { ["x"] = 600, ["y"] = 500 }),
            ScriptedChatClient.Call("press_keys", new() { ["keys"] = "ctrl+s" }, say: "Saving."),
            ScriptedChatClient.Call("click", new() { ["x"] = 600, ["y"] = 520 }),
            ScriptedChatClient.Call("task_complete", new() { ["summary"] = "Saved customer Ada Lovelace." })); });
        await using var host = new SocketAgentHost(new SocketAgentHostOptions
        {
            ServerUrl = Environment.GetEnvironmentVariable("FLOWDESK_LIVE_URL")!,
            DeviceToken = Environment.GetEnvironmentVariable("FLOWDESK_LIVE_TOKEN")!,
            MachineName = "LIVE-TEST",
        }, new ComputerUseAgent(computer, factory, new NoAppsLauncher(), options), new NoAppsLauncher());

        host.ProgressReported += p => { if (p.Kind != ProgressKind.Screenshot) Console.WriteLine($"[flowdesk] {p.Kind} {p.Message}"); };
        host.TaskFinished += r =>
        {
            Console.WriteLine($"[flowdesk] finished {r.TaskId}: {r.Outcome} {r.Summary}");
            File.AppendAllText(results, JsonSerializer.Serialize(new { r.TaskId, Outcome = r.Outcome.ToString(), r.Summary, At = DateTimeOffset.UtcNow }) + "\n");
        };
        await host.StartAsync();
        await Task.Delay(TimeSpan.FromSeconds(seconds));
    }

    private sealed class PerTaskAgentFactory(Func<IChatClient> newModel) : IAgentFactory
    {
        private readonly FakeAgentFactory _checker = new(new ScriptedChatClient());

        public Microsoft.Agents.AI.AIAgent Create(LlmSettings llm, Microsoft.Agents.AI.ChatClientAgentOptions options) =>
            options.ChatOptions?.Tools is null or { Count: 0 }
                ? _checker.Create(llm, options)
                : new Microsoft.Agents.AI.ChatClientAgent(newModel(), options);
    }
}

public sealed class LiveFactAttribute : FactAttribute
{
    public LiveFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FLOWDESK_LIVE_URL")) ||
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FLOWDESK_LIVE_TOKEN")))
            Skip = "Set FLOWDESK_LIVE_URL and FLOWDESK_LIVE_TOKEN to run against a live FlowDesk server.";
    }
}

/// <summary>A fake screen that draws a small "legacy ERP" form and reacts to typing and Ctrl+S.</summary>
internal sealed class DrawnErpComputer : IComputer
{
    private const int W = 1280, H = 800;
    private string _name = "", _email = "";
    private bool _formOpen;
    private int _field;
    public bool Saved { get; private set; }

    /// <summary>Back to the main menu with an empty form, for the next task.</summary>
    public void Reset() { _name = _email = ""; _formOpen = false; _field = 0; Saved = false; }
    private ScreenPoint _cursor = new(10, 10);

    public ScreenSize GetScreenSize() => new(W, H);
    public ScreenPoint GetCursorPosition() => _cursor;
    public void MoveMouse(ScreenPoint p) => _cursor = p;
    public void Click(ScreenPoint p, MouseButton b, int n) { _cursor = p; _formOpen = true; _field = p.Y > 260 ? 1 : 0; }
    public void Drag(ScreenPoint a, ScreenPoint b) => _cursor = b;
    public void Scroll(ScreenPoint p, int v, int h) => _cursor = p;
    public void PressKeys(IReadOnlyList<VirtualKey> chord) { if (chord.Contains(VirtualKey.S)) Saved = true; }
    public void TypeText(string text, TimeSpan delay)
    {
        if (_field == 0) { _name = text; _email = "ada@example.com"; } else _email = text;
    }

    public RawScreenshot CaptureScreen()
    {
        using var bitmap = new SkiaSharp.SKBitmap(new SkiaSharp.SKImageInfo(W, H, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Opaque));
        using var canvas = new SkiaSharp.SKCanvas(bitmap);
        using var font = new SkiaSharp.SKFont(SkiaSharp.SKTypeface.Default, 22);
        using var small = new SkiaSharp.SKFont(SkiaSharp.SKTypeface.Default, 18);
        using var paint = new SkiaSharp.SKPaint { IsAntialias = true };

        canvas.Clear(new SkiaSharp.SKColor(0x2b, 0x57, 0x8a));                        // desktop
        paint.Color = new SkiaSharp.SKColor(0xec, 0xe9, 0xd8);
        canvas.DrawRect(140, 80, 1000, 620, paint);                                    // window
        paint.Color = new SkiaSharp.SKColor(0x0a, 0x24, 0x6a);
        canvas.DrawRect(140, 80, 1000, 34, paint);                                     // title bar
        paint.Color = SkiaSharp.SKColors.White;
        canvas.DrawText("ACME ERP 4.2  -  " + (_formOpen ? "Customers > New customer" : "Main menu"), 152, 104, font, paint);

        paint.Color = SkiaSharp.SKColors.Black;
        if (!_formOpen)
        {
            canvas.DrawText("[ Customers ]   [ Orders ]   [ Inventory ]   [ Reports ]", 180, 170, font, paint);
        }
        else
        {
            void Field(string label, string value, float y)
            {
                paint.Color = SkiaSharp.SKColors.Black;
                canvas.DrawText(label, 200, y + 24, font, paint);
                paint.Color = SkiaSharp.SKColors.White;
                canvas.DrawRect(360, y, 520, 36, paint);
                paint.Color = SkiaSharp.SKColors.Black;
                canvas.DrawText(value, 370, y + 25, font, paint);
            }
            Field("Name", _name, 200);
            Field("Email", _email, 260);
            Field("Branch", "BR-01", 320);
            paint.Color = new SkiaSharp.SKColor(0xd4, 0xd0, 0xc8);
            canvas.DrawRect(360, 400, 140, 40, paint);
            paint.Color = SkiaSharp.SKColors.Black;
            canvas.DrawText("Save (Ctrl+S)", 372, 427, small, paint);
            if (Saved)
            {
                paint.Color = new SkiaSharp.SKColor(0x16, 0x65, 0x34);
                canvas.DrawText("Customer saved: CUST-10482", 200, 500, font, paint);
            }
        }

        return new RawScreenshot(new ScreenSize(W, H), bitmap.Bytes);
    }
}

/// <summary>
/// Keeps a real FlowDesk host with real web search (Edge, Chrome, or FLOWDESK_BROWSER_PATH) connected to a live FlowDesk
/// server for FLOWDESK_LIVE_SECONDS, so an A2A client can search through /flowdesk/a2a/search. The search engines are
/// local pages built like theirs (FakeSearchSite); the answer is written by a scripted model.
/// </summary>
public class LiveSearchHarness
{
    [LiveFact]
    public async Task Answers_searches_from_a_live_server()
    {
        var seconds = int.TryParse(Environment.GetEnvironmentVariable("FLOWDESK_LIVE_SECONDS"), out var s) ? s : 0;
        if (seconds <= 0 || Environment.GetEnvironmentVariable("FLOWDESK_BROWSER_TESTS") != "1") return; // only when asked for

        await using var site = new FakeSearchSite();
        await site.StartAsync();
        var profile = Path.Combine(Path.GetTempPath(), $"flowdesk-browser-{Guid.NewGuid():N}");
        await using var browser = RealBrowserSearchTests.Browser(profile);
        var writer = new EachTimeAgentFactory(() => new ScriptedChatClient(
            ScriptedChatClient.Say("The Eiffel Tower was built from 1887 to 1889 [1] and is 330 metres tall [2].")));
        var searcher = new WebSearcher(browser, writer, RealBrowserSearchTests.Options(site.Captcha with { Name = "Bing" }, site.DuckDuckGo));

        await using var host = new SocketAgentHost(new SocketAgentHostOptions
        {
            ServerUrl = Environment.GetEnvironmentVariable("FLOWDESK_LIVE_URL")!,
            DeviceToken = Environment.GetEnvironmentVariable("FLOWDESK_LIVE_TOKEN")!,
            MachineName = "LIVE-TEST",
        }, new ComputerUseAgent(new FakeComputer(), new FakeAgentFactory(new ScriptedChatClient()), new NoAppsLauncher()),
            new NoAppsLauncher(), searcher: searcher);
        await host.StartAsync();
        await Task.Delay(TimeSpan.FromSeconds(seconds));
        try { Directory.Delete(profile, recursive: true); } catch (IOException) { }
    }

    private sealed class EachTimeAgentFactory(Func<IChatClient> newModel) : IAgentFactory
    {
        public Microsoft.Agents.AI.AIAgent Create(LlmSettings llm, Microsoft.Agents.AI.ChatClientAgentOptions options) =>
            new Microsoft.Agents.AI.ChatClientAgent(newModel(), options);
    }
}

/// <summary>
/// Keeps a real FlowDesk host with real web routines (Edge, Chrome, or FLOWDESK_BROWSER_PATH) connected to a live FlowDesk
/// server for FLOWDESK_LIVE_SECONDS, so an A2A client can run routines through /flowdesk/a2a/routines. It serves a local
/// legislation page (FakeLegislationSite) and writes its address to FLOWDESK_LIVE_SITE_FILE, for routines to open; local
/// pages are allowed here only. Files go to FLOWDESK_LIVE_DOWNLOADS (or a temporary folder). A learning run uses a
/// scripted model that learns the legislation page's routine.
/// </summary>
public class LiveRoutineHarness
{
    [LiveFact]
    public async Task Runs_web_routines_from_a_live_server()
    {
        var seconds = int.TryParse(Environment.GetEnvironmentVariable("FLOWDESK_LIVE_SECONDS"), out var s) ? s : 0;
        if (seconds <= 0 || Environment.GetEnvironmentVariable("FLOWDESK_BROWSER_TESTS") != "1") return; // only when asked for

        await using var site = new FakeLegislationSite();
        await site.StartAsync();
        if (Environment.GetEnvironmentVariable("FLOWDESK_LIVE_SITE_FILE") is { Length: > 0 } siteFile)
            await File.WriteAllTextAsync(siteFile, site.Page);
        var root = Path.Combine(Path.GetTempPath(), $"flowdesk-routines-{Guid.NewGuid():N}");
        var downloads = Environment.GetEnvironmentVariable("FLOWDESK_LIVE_DOWNLOADS") is { Length: > 0 } d ? d : Path.Combine(root, "downloads");
        await using var browser = RealBrowserSearchTests.Browser(Path.Combine(root, "profile"));
        var learner = new EachTimeAgentFactory(() => new ScriptedChatClient(
            ScriptedChatClient.Call("open", new() { ["address"] = site.Page }),
            ScriptedChatClient.Call("choose", new() { ["field"] = 1, ["option"] = "Excise Tax" }),
            ScriptedChatClient.Call("click", new() { ["field"] = 3 }),
            ScriptedChatClient.Call("collect", new() { ["list"] = "L1", ["only_rows_with"] = "Excise Tax", ["file_types"] = "pdf" }),
            ScriptedChatClient.Call("download", new()),
            ScriptedChatClient.Call("finish", new() { ["summary"] = "Downloads the PDFs of one category." })));
        var routines = new WebRoutineRunner(browser, learner, new WebRoutineOptions { DownloadFolder = downloads, AllowLocalPages = true });

        await using var host = new SocketAgentHost(new SocketAgentHostOptions
        {
            ServerUrl = Environment.GetEnvironmentVariable("FLOWDESK_LIVE_URL")!,
            DeviceToken = Environment.GetEnvironmentVariable("FLOWDESK_LIVE_TOKEN")!,
            MachineName = "LIVE-TEST",
        }, new ComputerUseAgent(new FakeComputer(), new FakeAgentFactory(new ScriptedChatClient()), new NoAppsLauncher()),
            new NoAppsLauncher(), routines: routines);
        await host.StartAsync();
        await Task.Delay(TimeSpan.FromSeconds(seconds));
        try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class EachTimeAgentFactory(Func<IChatClient> newModel) : IAgentFactory
    {
        public Microsoft.Agents.AI.AIAgent Create(LlmSettings llm, Microsoft.Agents.AI.ChatClientAgentOptions options) =>
            new Microsoft.Agents.AI.ChatClientAgent(newModel(), options);
    }
}

/// <summary>
/// One real FlowDesk host that can do all three things the demo page (/flowdesk/demo/) offers, connected to a live
/// FlowDesk server for FLOWDESK_LIVE_SECONDS: desktop tasks on a drawn ERP screen with a scripted model (it asks for
/// approval before saving), web searches against local search pages, and web routines against a local legislation page
/// (its address is written to FLOWDESK_LIVE_SITE_FILE). Needs FLOWDESK_BROWSER_TESTS=1 for the browser.
/// </summary>
public class LiveDemoHarness
{
    [LiveFact]
    public async Task Serves_the_demo_page_from_a_live_server()
    {
        var seconds = int.TryParse(Environment.GetEnvironmentVariable("FLOWDESK_LIVE_SECONDS"), out var s) ? s : 0;
        if (seconds <= 0 || Environment.GetEnvironmentVariable("FLOWDESK_DEMO_HARNESS") != "1"
            || Environment.GetEnvironmentVariable("FLOWDESK_BROWSER_TESTS") != "1") return; // only when asked for

        await using var searchSite = new FakeSearchSite();
        await searchSite.StartAsync();
        await using var legislation = new FakeLegislationSite();
        await legislation.StartAsync();
        if (Environment.GetEnvironmentVariable("FLOWDESK_LIVE_SITE_FILE") is { Length: > 0 } siteFile)
            await File.WriteAllTextAsync(siteFile, legislation.Page);
        var root = Path.Combine(Path.GetTempPath(), $"flowdesk-demo-{Guid.NewGuid():N}");
        await using var browser = RealBrowserSearchTests.Browser(Path.Combine(root, "profile"));

        var computer = new DrawnErpComputer();
        var desktop = new EachTime(() => { computer.Reset(); return new ScriptedChatClient(
            ScriptedChatClient.Call("click", new() { ["x"] = 200, ["y"] = 120 }, say: "Opening Customers > New."),
            ScriptedChatClient.Call("click", new() { ["x"] = 400, ["y"] = 220 }),
            ScriptedChatClient.Call("type_text", new() { ["text"] = "Ada Lovelace", ["x"] = 400, ["y"] = 220 }, say: "Filling in the name."),
            ScriptedChatClient.Call("click", new() { ["x"] = 400, ["y"] = 300 }),
            ScriptedChatClient.Call("type_text", new() { ["text"] = "ada@example.com", ["x"] = 400, ["y"] = 300 }, say: "Filling in the email."),
            ScriptedChatClient.Call("ask_user", new() { ["question"] = "Save customer Ada Lovelace (ada@example.com)?", ["kind"] = "approval" }, say: "Everything is filled in."),
            ScriptedChatClient.Call("press_keys", new() { ["keys"] = "ctrl+s" }, say: "Saving."),
            ScriptedChatClient.Call("task_complete", new() { ["summary"] = "Saved customer Ada Lovelace (ada@example.com)." })); }, checker: true);
        var writer = new EachTime(() => new ScriptedChatClient(
            ScriptedChatClient.Say("The Eiffel Tower was built from 1887 to 1889 [1] and is 330 metres tall [2].")));
        var learner = new EachTime(() => new ScriptedChatClient(ScriptedChatClient.Say("unused")));
        var searcher = new WebSearcher(browser, writer, RealBrowserSearchTests.Options(searchSite.DuckDuckGo));
        var routines = new WebRoutineRunner(browser, learner,
            new WebRoutineOptions { DownloadFolder = Path.Combine(root, "downloads"), AllowLocalPages = true });

        await using var host = new SocketAgentHost(new SocketAgentHostOptions
        {
            ServerUrl = Environment.GetEnvironmentVariable("FLOWDESK_LIVE_URL")!,
            DeviceToken = Environment.GetEnvironmentVariable("FLOWDESK_LIVE_TOKEN")!,
            MachineName = "DEMO-PC",
        }, new ComputerUseAgent(computer, desktop, new NoAppsLauncher(),
                new ComputerUseOptions { SettleDelay = TimeSpan.FromSeconds(1.5), ReportScreenshots = true }),
            new NoAppsLauncher(), searcher: searcher, routines: routines);
        await host.StartAsync();
        await Task.Delay(TimeSpan.FromSeconds(seconds));
        try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class EachTime(Func<IChatClient> newModel, bool checker = false) : IAgentFactory
    {
        private readonly FakeAgentFactory _checker = new(new ScriptedChatClient());

        public Microsoft.Agents.AI.AIAgent Create(LlmSettings llm, Microsoft.Agents.AI.ChatClientAgentOptions options) =>
            checker && options.ChatOptions?.Tools is null or { Count: 0 }
                ? _checker.Create(llm, options)
                : new Microsoft.Agents.AI.ChatClientAgent(newModel(), options);
    }
}
