using System.Collections.Concurrent;
using System.Text.Json;
using FlowDesk.Agent.Hosting;
using FlowDesk.Agent.Logging;
using FlowDesk.Agent.Routines;
using FlowDesk.Agent.Search;
using FlowDesk.Contracts;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace FlowDesk.Agent.Tests;

/// <summary>
/// Web searches and web routines show in FlowDesk's window, can be stopped there, write clear lines to the log and are
/// recorded (when recording is on) like desktop tasks.
/// </summary>
public class WebRunActivityTests : IDisposable
{
    private readonly string _recordings = Path.Combine(Path.GetTempPath(), "flowdesk-web-recordings", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_recordings, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class NoBrowser : IRoutineBrowser
    {
        public Task<Microsoft.Playwright.IPage> OpenTabAsync(CancellationToken cancellationToken) =>
            throw new InvalidOperationException("No browser in this test.");
        public Task CloseTabAsync(Microsoft.Playwright.IPage page) => Task.CompletedTask;
    }

    /// <summary>A model that answers only when stopped.</summary>
    private sealed class HangingChatClient : IChatClient
    {
        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("unreachable");
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    /// <summary>What the window is told, in order.</summary>
    private sealed class Window
    {
        public ConcurrentQueue<string> Seen { get; } = new();
        public TaskCompletionSource<WebRunFinished> Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<WebRunProgress> FirstLine { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Watch(SocketAgentHost host)
        {
            host.WebRunStarted += r => Seen.Enqueue($"started {r.Kind} {r.ShortId}: {r.Request}");
            host.WebRunProgressed += p =>
            {
                Seen.Enqueue($"line {p.Kind} {p.ShortId}: {p.Text}");
                FirstLine.TrySetResult(p);
            };
            host.WebRunFinished += r =>
            {
                Seen.Enqueue($"finished {r.Kind} {r.ShortId}: {r.Outcome}");
                Finished.TrySetResult(r);
            };
        }
    }

    private static readonly LlmSettings Model = new() { Provider = "openai", Model = "test-model", ApiKey = "test-key-" + "web-runs" };

    private static SocketAgentHost Host(FakeSocketServer server, WebRoutineRunner? routines = null, WebSearcher? searcher = null,
        IWebRunRecorder? recorder = null, ILoggerFactory? logs = null) =>
        new(new SocketAgentHostOptions { ServerUrl = server.Url, DeviceToken = FakeSocketServer.Token },
            new ComputerUseAgent(new FakeComputer(), new FakeAgentFactory(new ScriptedChatClient()), new NoAppsLauncher()), new NoAppsLauncher(),
            logs?.CreateLogger<SocketAgentHost>(), searcher, routines, recorder);

    private static SocketMessage LearnFromPrompt(string runId) => new()
    {
        Type = AgentSocketProtocol.MessageTypes.RoutineStart,
        Routine = new WebRoutineRequest { RunId = runId, Prompt = "Open https://example.com/ and download the PDF files", Llm = Model },
    };

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(25);
        Assert.True(condition());
    }

    [Fact]
    public async Task A_web_routine_shows_in_the_window_and_Stop_in_FlowDesk_ends_it()
    {
        await using var server = await FakeSocketServer.StartAsync();
        var model = new HangingChatClient();
        var runner = new WebRoutineRunner(new NoBrowser(), new FakeAgentFactory(model, checker: model));
        await using var host = Host(server, runner);
        var window = new Window();
        window.Watch(host);
        await host.StartAsync();
        await server.NextAsync(AgentSocketProtocol.MessageTypes.Hello);

        // An old server's request: the model is asked to pick a saved routine, and does not answer until stopped.
        await server.SendAsync(new SocketMessage
        {
            Type = AgentSocketProtocol.MessageTypes.RoutineStart,
            Routine = new WebRoutineRequest
            {
                RunId = "run-window-1", Prompt = "Open https://example.com/ and download the PDF files", Llm = Model,
                Candidates = [new WebRoutine { Name = "R", Steps = [new() { Action = WebRoutineActions.Open, Url = "https://example.com/" }] }],
            },
        });
        var line = await window.FirstLine.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.StartsWith("Checking whether FlowDesk has done this before", line.Text);
        Assert.Equal(1, host.ActiveWebRuns);
        // The server still gets every line, as before.
        Assert.StartsWith("Checking whether FlowDesk has done this before", (await server.NextAsync(AgentSocketProtocol.MessageTypes.RoutineProgress)).RoutineProgress!.Text);

        Assert.Equal(1, host.StopWebRuns());
        var result = (await server.NextAsync(AgentSocketProtocol.MessageTypes.RoutineResult)).RoutineResult!;
        Assert.Equal(WebRoutineOutcome.Cancelled, result.Outcome);
        Assert.StartsWith("Stopped with Stop in FlowDesk on the computer.", result.Message);

        var finished = await window.Finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(("Cancelled", WebRunKind.Routine, "run-wind"), (finished.Outcome, finished.Kind, finished.ShortId));
        Assert.StartsWith("Cancelled in ", finished.Summary);
        Assert.Equal(0, host.ActiveWebRuns);
        Assert.Equal(
            ["started Routine run-wind: Open https://example.com/ and download the PDF files", "line Routine run-wind: Checking whether FlowDesk has done this before, in other words (1 model call)…"],
            window.Seen.Take(2));
        Assert.Equal("finished Routine run-wind: Cancelled", window.Seen.Last());
        Assert.Equal(0, host.StopWebRuns()); // nothing left to stop
    }

    [Fact]
    public async Task A_web_routine_is_written_to_the_log_with_its_run_on_every_line()
    {
        using var log = new TempLog();
        await using var server = await FakeSocketServer.StartAsync();
        var runner = new WebRoutineRunner(new NoBrowser(), new FakeAgentFactory(new ScriptedChatClient()), logger: log.Factory.CreateLogger<WebRoutineRunner>());
        await using var host = Host(server, runner, logs: log.Factory);
        await host.StartAsync();
        await server.NextAsync(AgentSocketProtocol.MessageTypes.Hello);

        await server.SendAsync(LearnFromPrompt("abcdef0123-log"));
        var result = (await server.NextAsync(AgentSocketProtocol.MessageTypes.RoutineResult)).RoutineResult!;
        Assert.Equal(WebRoutineOutcome.Failed, result.Outcome); // there is no browser here
        await WaitUntil(() => host.ActiveWebRuns == 0);

        var text = log.Read();
        var lines = text.Split(Environment.NewLine).Where(l => l.Contains("(web routine abcdef01)", StringComparison.Ordinal)).ToList();
        Assert.Contains(lines, l => l.Contains("SocketAgentHost (web routine abcdef01): Web routine started (first time: done with the model, and the steps are kept)", StringComparison.Ordinal));
        // Each line of what the run did is in the log, not only sent to the server.
        Assert.Contains(lines, l => l.Contains("FlowDesk has not done this request before", StringComparison.Ordinal));
        // The runner's own lines carry the run too.
        Assert.Contains(lines, l => l.Contains("WebRoutineRunner (web routine abcdef01): Doing a web request", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("Web routine ended: Failed in ", StringComparison.Ordinal) && l.Contains("0 model call(s), 0 file(s)", StringComparison.Ordinal));
        Assert.DoesNotContain(Model.ApiKey!, text);
    }

    [Fact]
    public async Task A_web_routine_is_recorded_beside_the_desktop_tasks_when_recording_is_on()
    {
        await using var server = await FakeSocketServer.StartAsync();
        var runner = new WebRoutineRunner(new NoBrowser(), new FakeAgentFactory(new ScriptedChatClient()));
        await using var host = Host(server, runner, recorder: new FileWebRunRecorder(_recordings));
        var window = new Window();
        window.Watch(host);
        await host.StartAsync();
        await server.NextAsync(AgentSocketProtocol.MessageTypes.Hello);

        await server.SendAsync(LearnFromPrompt("rec-run-1"));
        await server.NextAsync(AgentSocketProtocol.MessageTypes.RoutineResult);
        await window.Finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await WaitUntil(() => host.ActiveWebRuns == 0);

        var folder = Assert.Single(Directory.GetDirectories(_recordings));
        Assert.EndsWith("-web-routine-rec-run-", Path.GetFileName(folder));
        var request = File.ReadAllText(Path.Combine(folder, "request.json"));
        Assert.Contains("download the PDF files", request);
        Assert.Contains("test-model", request);
        Assert.DoesNotContain(Model.ApiKey!, request); // never the key
        var steps = File.ReadAllLines(Path.Combine(folder, "steps.jsonl")).Select(l => JsonDocument.Parse(l).RootElement).ToList();
        Assert.Contains(steps, s => s.GetProperty("kind").GetString() == "line" &&
                                    s.GetProperty("message").GetString()!.StartsWith("FlowDesk has not done this request before", StringComparison.Ordinal));
        Assert.Equal("result", steps[^1].GetProperty("kind").GetString());
        Assert.StartsWith("Failed: Failed in ", steps[^1].GetProperty("message").GetString());
        Assert.Contains("\"outcome\": \"failed\"", File.ReadAllText(Path.Combine(folder, "result.json")));
    }

    [Fact]
    public async Task A_web_search_shows_its_steps_in_the_window_and_is_recorded()
    {
        await using var server = await FakeSocketServer.StartAsync();
        var browser = new FakeBrowser();
        browser.Engines["https://www.bing.com/search"] = new Queue<object>([FakeBrowser.Results(
            ("Opening hours", "https://example.org/hours", "Open from 9 to 5."))]);
        browser.PagesByUrl["https://example.org/hours"] = FakeBrowser.Page("The office is open from 9 to 5 on weekdays.");
        var searcher = new WebSearcher(browser, new FakeAgentFactory(new ScriptedChatClient()),
            new WebSearchOptions { EngineSpacing = TimeSpan.Zero, ReadingTime = TimeSpan.FromSeconds(5) });
        await using var host = Host(server, searcher: searcher, recorder: new FileWebRunRecorder(_recordings));
        var window = new Window();
        window.Watch(host);
        await host.StartAsync();
        await server.NextAsync(AgentSocketProtocol.MessageTypes.Hello);

        await server.SendAsync(new SocketMessage
        {
            Type = AgentSocketProtocol.MessageTypes.SearchStart,
            Search = new WebSearchRequest { SearchId = "search-1", Query = "When is the office open" },
        });
        Assert.Equal(WebSearchOutcome.Succeeded, (await server.NextAsync(AgentSocketProtocol.MessageTypes.SearchResult)).SearchResult!.Outcome);
        var finished = await window.Finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(("Succeeded", WebRunKind.Search), (finished.Outcome, finished.Kind));
        Assert.Contains("searched with Bing, 1 page(s) read", finished.Summary);

        var seen = window.Seen.ToList();
        Assert.Equal("started Search search-1: When is the office open", seen[0]);
        Assert.Contains("line Search search-1: Searching with Bing…", seen);
        Assert.Contains("line Search search-1: Bing found 1 results: reading the top 1 page(s)…", seen);
        Assert.Contains("line Search search-1: Read 1 of 1 page(s). Listing the results (no model is set).", seen);
        Assert.Equal("finished Search search-1: Succeeded", seen[^1]);

        var folder = Assert.Single(Directory.GetDirectories(_recordings));
        Assert.Contains("-web-search-search-1", Path.GetFileName(folder));
        Assert.Contains("When is the office open", File.ReadAllText(Path.Combine(folder, "request.json")));
        Assert.True(File.Exists(Path.Combine(folder, "result.json")));
    }

    [Fact]
    public async Task Stop_in_FlowDesk_ends_a_web_search_too()
    {
        await using var server = await FakeSocketServer.StartAsync();
        var browser = new FakeBrowser { PageDelay = TimeSpan.FromMinutes(5) };
        browser.Engines["https://www.bing.com/search"] = new Queue<object>([FakeBrowser.Results(("A", "https://example.org/a", "a"))]);
        var searcher = new WebSearcher(browser, new FakeAgentFactory(new ScriptedChatClient()), new WebSearchOptions { EngineSpacing = TimeSpan.Zero });
        await using var host = Host(server, searcher: searcher);
        var window = new Window();
        window.Watch(host);
        await host.StartAsync();
        await server.NextAsync(AgentSocketProtocol.MessageTypes.Hello);

        await server.SendAsync(new SocketMessage
        {
            Type = AgentSocketProtocol.MessageTypes.SearchStart,
            Search = new WebSearchRequest { SearchId = "search-stop", Query = "Anything" },
        });
        await WaitUntil(() => window.Seen.Any(s => s.Contains("Searching with", StringComparison.Ordinal)));
        Assert.Equal(1, host.StopWebRuns());
        var result = (await server.NextAsync(AgentSocketProtocol.MessageTypes.SearchResult)).SearchResult!;
        Assert.Equal((WebSearchOutcome.Failed, "The search was stopped on the computer."), (result.Outcome, result.Answer));
        Assert.Equal("Failed", (await window.Finished.Task.WaitAsync(TimeSpan.FromSeconds(10))).Outcome);
    }

    [Fact]
    public async Task The_recording_keeps_a_picture_of_the_page_after_each_step_once()
    {
        var recorder = new FileWebRunRecorder(_recordings);
        var recording = recorder.Start(WebRunKind.Routine, "pics", new { Prompt = "p" });
        var pictures = 0;
        var same = new byte[] { 1, 2, 3 };
        await using (recording.Watch(_ =>
                     {
                         Interlocked.Increment(ref pictures);
                         return Task.FromResult(Volatile.Read(ref pictures) <= 2 ? same : new byte[] { 4, 5, 6 });
                     }))
        {
            recording.Line("Opened https://example.com/");
            await WaitUntil(() => Volatile.Read(ref pictures) >= 1);
            await Task.Delay(100);
            recording.Line("Chose a value"); // the page did not change: the same picture is not kept twice
            await WaitUntil(() => Volatile.Read(ref pictures) >= 2);
            await Task.Delay(100);
        } // a last picture when the page closes
        recording.Finish("Succeeded", "Succeeded in 1.0s", new { Outcome = "succeeded" });
        recording.Dispose();

        var folder = Assert.Single(Directory.GetDirectories(_recordings));
        Assert.Equal(["0001.jpg", "0002.jpg"], Directory.GetFiles(folder, "*.jpg").Select(Path.GetFileName).Order());
        Assert.Equal(new byte[] { 4, 5, 6 }, File.ReadAllBytes(Path.Combine(folder, "0002.jpg")));
        var kinds = File.ReadAllLines(Path.Combine(folder, "steps.jsonl")).Select(l => JsonDocument.Parse(l).RootElement.GetProperty("kind").GetString());
        Assert.Equal(["line", "picture", "line", "picture", "result"], kinds);
    }

    [Fact]
    public async Task A_picture_that_fails_or_hangs_never_holds_up_the_run()
    {
        var recorder = new FileWebRunRecorder(_recordings) { PictureTimeout = TimeSpan.FromMilliseconds(200) };
        using var recording = recorder.Start(WebRunKind.Routine, "slow", new { });
        await using (recording.Watch(async token => { await Task.Delay(Timeout.Infinite, token); return []; }))
        {
            recording.Line("one");
            recording.Line("two"); // the first picture is still being taken: this step goes without
        }
        await using (recording.Watch(_ => throw new InvalidOperationException("The page was closed.")))
            recording.Line("three");
        var folder = Assert.Single(Directory.GetDirectories(_recordings));
        Assert.Empty(Directory.GetFiles(folder, "*.jpg"));
    }

    [Fact]
    public void Old_recordings_are_deleted_when_a_web_run_starts()
    {
        Directory.CreateDirectory(_recordings);
        var old = Directory.CreateDirectory(Path.Combine(_recordings, "20200101-000000-task")).FullName;
        Directory.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-30));
        using var recording = new FileWebRunRecorder(_recordings).Start(WebRunKind.Search, "new", new { });
        Assert.False(Directory.Exists(old));
        Assert.Single(Directory.GetDirectories(_recordings));
    }

    [Fact]
    public void The_summary_says_how_the_routine_was_done()
    {
        WebRoutineResult Result(string? used = null, bool replaces = false, int calls = 0, bool learned = false) => new()
        {
            RunId = "r", Outcome = WebRoutineOutcome.Succeeded, Message = "Saved 2 files.", Used = used, Replaces = replaces, ModelCalls = calls,
            Learned = learned ? new WebRoutine { Name = "R", Steps = [] } : null, Folder = "/downloads/R",
            Files = [new WebRoutineFile { Name = "a.pdf", Url = "https://example.com/a.pdf", Status = WebRoutineFileStatus.Saved },
                new WebRoutineFile { Name = "b.pdf", Url = "https://example.com/b.pdf", Status = WebRoutineFileStatus.Saved }],
        };
        Assert.Equal("Succeeded in 1m 35s; the learned steps ran without the model; 0 model call(s); 2 file(s) in /downloads/R. Saved 2 files.",
            WebRunSummary.Routine(Result(used: "R"), TimeSpan.FromSeconds(95)));
        var one = Result(used: "R");
        Assert.Contains("; 1 of 3 file(s) in /downloads/R.", WebRunSummary.Routine(new WebRoutineResult
        {
            RunId = "r", Outcome = WebRoutineOutcome.Failed, Message = "Two were not saved.", Folder = one.Folder,
            Files = [one.Files[0], .. new[] { "c", "d" }.Select(n => new WebRoutineFile { Name = n, Url = "https://example.com/" + n, Status = WebRoutineFileStatus.Failed })],
        }, TimeSpan.FromSeconds(8)));
        Assert.Contains("done with the model; the steps are kept", WebRunSummary.Routine(Result(calls: 5, learned: true), TimeSpan.FromSeconds(8)));
        Assert.Contains("repaired without the model", WebRunSummary.Routine(Result(used: "R", replaces: true, learned: true), TimeSpan.FromSeconds(8)));
        Assert.Contains("did not work, so it was done again with the model", WebRunSummary.Routine(Result(used: "R", replaces: true, calls: 3, learned: true), TimeSpan.FromSeconds(8)));
        Assert.StartsWith("Succeeded in 8.2s;", WebRunSummary.Routine(Result(used: "R"), TimeSpan.FromSeconds(8.2)));
    }

    [Theory]
    [InlineData("Saved Annual_Report_2024_Final_Version_v2.pdf to the folder")]
    [InlineData("Saved monthly-statistics-summary-2024-03-revised.xlsx")]
    [InlineData("Saved PUBLIC_NOTICE_NO_15_OF_2024_ON_OPENING_HOURS.pdf")]
    [InlineData("Recording this web routine to /home/u/.local/share/FlowDesk/recordings/20261221-091158-web-routine-05973ca5")]
    public void Long_file_names_made_of_words_stay_readable_in_the_log(string text) =>
        Assert.Equal(text, LogRedactor.RedactSecrets(text));

    [Theory]
    // Fake keys, written in pieces so that secret scanners do not take them for real ones.
    [InlineData("key AB12-CD34-EF56-GH78-" + "IJ90-KL12-MN34")]
    [InlineData("token ghx_" + "aB3dE5gH7jK9" + "mN1pQ3sT5vW7" + "yZ9bC1dE3fG5")]
    [InlineData("key xoxq-1234567890-" + "AbCdEfGhIjKlMnOpQrStUvWx")]
    [InlineData("key my_service_" + "Zm9vYmFyYmF6" + "cXV4MTIzNDU2" + "Nzg5MGFi")]
    public void Keys_stay_masked(string text) => Assert.Contains(LogRedactor.SecretMask, LogRedactor.RedactSecrets(text));
}
