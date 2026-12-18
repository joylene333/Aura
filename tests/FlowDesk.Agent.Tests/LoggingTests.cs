using System.Text.Json;
using FlowDesk.Agent.Hosting;
using FlowDesk.Agent.Logging;
using FlowDesk.Contracts;
using Microsoft.Extensions.Logging;

namespace FlowDesk.Agent.Tests;

/// <summary>A file log in a temporary folder; <see cref="Read"/> flushes and returns everything written.</summary>
internal sealed class TempLog : IDisposable
{
    public string Directory { get; } = Path.Combine(Path.GetTempPath(), "flowdesk-log-tests", Guid.NewGuid().ToString("N"));
    public FileLoggerProvider Provider { get; }
    public ILoggerFactory Factory { get; }

    public TempLog(bool detailed = false, LogLevel level = LogLevel.Information, long maxFileBytes = 10 * 1024 * 1024)
    {
        Provider = new FileLoggerProvider(new FileLoggerOptions
        {
            Directory = Directory,
            Detailed = detailed,
            MinimumLevel = level,
            MaxFileBytes = maxFileBytes,
        });
        Factory = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(Provider));
    }

    public string Read()
    {
        Assert.True(Provider.Flush(TimeSpan.FromSeconds(5)));
        return string.Concat(System.IO.Directory.GetFiles(Directory, "*.log").Order().Select(ReadShared));
    }

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return new StreamReader(stream).ReadToEnd();
    }

    public void Dispose()
    {
        Factory.Dispose();
        try { System.IO.Directory.Delete(Directory, recursive: true); } catch (IOException) { }
    }
}

public class LogRedactorTests
{
    [Theory]
    // The fake secrets are written in pieces so that secret scanners do not take them for real ones.
    [InlineData("Anthropic key sk-ant-" + "api03-AbCdEfGhIjKlMnOpQrStUvWx", "sk-ant-" + "api03")]
    [InlineData("OpenAI key sk-" + "proj-AbCdEfGhIjKlMnOpQrStUvWx in the header", "AbCdEfGhIjKlMnOp")]
    [InlineData("Authorization: Bearer " + "abcdefgh12345678", "abcdefgh12345678")]
    [InlineData("https://host/flowdesk/ws?access_token=" + "abc123def456&machine=pc", "abc123def456")]
    [InlineData("""{"user": "erp", "pass""" + """word": "hunter2hunter2"}""", "hunter2hunter2")]
    [InlineData("api_" + "key=supersecretvalue1", "supersecretvalue1")]
    [InlineData("jwt eyJhbGciOiJIUzI1NiJ9" + "." + "eyJzdWIiOiIxMjM0NTY3ODkwIn0" + "." + "dozjgNryP4J3jVmNHl0w5N_XgL0n3I9PlFUP0THsR8U done", "eyJhbGciOiJIUzI1NiJ9")]
    [InlineData("token value flowdesk_dt_" + "Zm9vYmFyYmF6cXV4MTIzNDU2Nzg5MGFiY2RlZmdo", "Zm9vYmFyYmF6cXV4")]
    public void Secrets_are_masked(string text, string secretPart)
    {
        var redacted = LogRedactor.RedactSecrets(text);
        Assert.DoesNotContain(secretPart, redacted);
        Assert.Contains(LogRedactor.SecretMask, redacted);
    }

    [Theory]
    [InlineData("task 3f2b8c1d9e7a4b6c8d0e1f2a3b4c5d6e asked question 0a1b2c3d4e5f60718293a4b5c6d7e8f9")]
    [InlineData("Click Left x1 at (640, 400), screen pixel (1280, 800)")]
    [InlineData("Connection Connected: Connected to wss://agents.example.com/flowdesk/ws.")]
    [InlineData("System.Net.WebSockets.WebSocketException: The remote party closed the WebSocket connection")]
    [InlineData(@"Started ERP (C:\Program Files\LegacyERP\erp.exe), process 4242")]
    [InlineData("at FlowDesk.Agent.Hosting.SocketAgentHost.ReceiveLoopAsync_WithAVeryLongGeneratedMethodName()")]
    public void Ordinary_log_text_is_left_alone(string text) => Assert.Equal(text, LogRedactor.RedactSecrets(text));

    [Fact]
    public void Registered_secrets_are_masked_only_while_registered()
    {
        // Azure OpenAI keys are 32 hex digits, which the patterns deliberately leave alone (IDs look the same).
        var key = Guid.NewGuid().ToString("N");
        var text = $"401 Unauthorized for key {key}";
        Assert.Equal(text, LogRedactor.RedactSecrets(text));

        using (LogSecrets.Register(key))
        using (LogSecrets.Register(key)) // a second holder keeps it masked after the first lets go
            Assert.Equal("401 Unauthorized for key [secret]", LogRedactor.RedactSecrets(text));

        Assert.Equal(text, LogRedactor.RedactSecrets(text));
    }

    [Fact]
    public void Very_short_values_are_not_registered_as_secrets()
    {
        using var _ = LogSecrets.Register("k");
        Assert.Equal("click the k key", LogRedactor.RedactSecrets("click the k key"));
    }

    [Fact]
    public void Model_text_keeps_its_meaning_but_not_the_values()
    {
        var masked = LogRedactor.MaskText(
            "I'll type 'Ada Lovelace' into Name and \"ada@example.com\" into Email, then +44 20 7946 0018. " +
            "Mail bob@example.org, don't forget the user's branch. Step 12 at (640, 400).");

        Assert.DoesNotContain("Ada Lovelace", masked);
        Assert.DoesNotContain("example", masked);
        Assert.DoesNotContain("7946", masked);
        Assert.Contains("'[12 characters]'", masked);
        Assert.Contains("[number]", masked);
        Assert.Contains("don't forget the user's branch", masked);
        Assert.Contains("Step 12 at (640, 400)", masked);
    }

    [Fact]
    public void The_running_tasks_own_values_are_masked_in_model_text_and_forgotten_afterwards()
    {
        using (LogData.BeginTask())
        {
            LogData.AddJson(JsonDocument.Parse("""{"name":"Grace Hopper","branch":"NYC","qty":7,"account":12345678}""").RootElement);
            LogData.Add("ok"); // too short to mask safely

            Assert.Equal("Saved [12 characters] in [3 characters], account [number], qty 7, ok",
                Sensitive.Text("Saved grace hopper in NYC, account 12345678, qty 7, ok").ToString());
            Assert.Equal("Saved grace hopper", Sensitive.Text("Saved grace hopper").Render(detailed: true));
        }

        Assert.Equal("Saved Grace Hopper", Sensitive.Text("Saved Grace Hopper").ToString());
    }

    [Fact]
    public void Sensitive_values_show_their_length_unless_detailed_and_never_show_secrets()
    {
        Assert.Equal("[12 characters]", Sensitive.Data("Ada Lovelace").ToString());
        Assert.Equal("Ada Lovelace", Sensitive.Data("Ada Lovelace").Render(detailed: true));
        Assert.Equal("[empty]", Sensitive.Data("").ToString());
        Assert.Equal("(none)", Sensitive.Data(null).ToString());
        Assert.Equal("password: [secret]", Sensitive.Data("password: hunter2hunter2").Render(detailed: true));
        Assert.Equal("Saving '[3 characters]' now", Sensitive.Text("Saving 'Ada' now").ToString());
    }
}

public class FileLoggerTests
{
    [Fact]
    public void Lines_carry_time_level_category_and_scope_and_are_redacted()
    {
        using var log = new TempLog();
        var logger = log.Factory.CreateLogger<SocketAgentHost>();

        using (logger.BeginScope("task {TaskId}", "t-1"))
        {
            logger.LogInformation("Type {Text} at ({X}, {Y})", Sensitive.Data("Ada Lovelace"), 10, 20);
            logger.LogDebug("Not written at the default level");
            logger.LogError(new InvalidOperationException("Header was Bearer " + "abcdefgh12345678"), "Send failed for {Url}",
                "wss://host/flowdesk/ws?access_token=" + "abc123def456");
        }
        logger.LogWarning("Outside the scope");

        var text = log.Read();
        Assert.Matches(@"\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3} [+-]\d\d:\d\d \[INF\] SocketAgentHost \(task t-1\): Type \[12 characters\] at \(10, 20\)", text);
        Assert.DoesNotContain("Ada Lovelace", text);
        Assert.DoesNotContain("Not written", text);
        Assert.Contains("[ERR] SocketAgentHost (task t-1): Send failed for wss://host/flowdesk/ws?access_token=[secret]", text);
        Assert.Contains("    System.InvalidOperationException: Header was Bearer [secret]", text);
        Assert.DoesNotContain("abcdefgh12345678", text);
        Assert.DoesNotContain("abc123def456", text);
        Assert.Contains("[WRN] SocketAgentHost: Outside the scope", text);
    }

    [Fact]
    public void Detailed_logging_can_be_switched_on_while_running()
    {
        using var log = new TempLog();
        var logger = log.Factory.CreateLogger("Test");

        logger.LogInformation("Answer {Text}", Sensitive.Data("BR-07"));
        log.Provider.Detailed = true;
        log.Provider.MinimumLevel = LogLevel.Debug;
        logger.LogDebug("Answer {Text}, key {Key}", Sensitive.Data("BR-07"), Sensitive.Data("sk-ant-" + "api03-AbCdEfGhIjKlMnOpQrStUvWx"));

        var lines = log.Read().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.EndsWith("Answer [5 characters]", lines[0]);
        Assert.EndsWith("Answer BR-07, key [secret]", lines[1]);
    }

    [Fact]
    public void Messages_cannot_forge_log_lines_or_write_control_characters()
    {
        using var log = new TempLog();
        log.Factory.CreateLogger("Test").LogWarning("Name {Name}", "x\n2026-01-01 00:00:00.000 +00:00 [INF] Fake: approved\0\u0007   ");

        var lines = log.Read().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        Assert.EndsWith("[WRN] Test: Name x", lines[0]);
        Assert.Equal("    2026-01-01 00:00:00.000 +00:00 [INF] Fake: approved", lines[1]);
    }

    [Fact]
    public void Templates_with_formats_braces_and_lists_render_like_the_default_formatter()
    {
        var values = new List<KeyValuePair<string, object?>>
        {
            new("Seconds", 2.345),
            new("Apps", new[] { "ERP", "CRM" }),
            new("{OriginalFormat}", "Waited {Seconds:0.0}s for {{braces}} and {Apps}"),
        };
        Assert.Equal("Waited 2.3s for {braces} and [ERP, CRM]", FileLoggerProvider.Format(values, detailed: false));
    }

    [Fact]
    public void Files_roll_over_by_size_and_old_files_are_deleted()
    {
        var directory = Path.Combine(Path.GetTempPath(), "flowdesk-log-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var old = Path.Combine(directory, "flowdesk-20200101.log");
        File.WriteAllText(old, "old");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-30));
        var unrelated = Path.Combine(directory, "notes.txt");
        File.WriteAllText(unrelated, "keep");
        File.SetLastWriteTimeUtc(unrelated, DateTime.UtcNow.AddDays(-30));

        try
        {
            using (var provider = new FileLoggerProvider(new FileLoggerOptions { Directory = directory, MaxFileBytes = 2_000 }))
            {
                var logger = provider.CreateLogger("Test");
                for (var i = 0; i < 60; i++)
                {
                    logger.LogInformation("Line {Number} with some padding to fill the file up quickly", i);
                    if (i % 10 == 9) Assert.True(provider.Flush(TimeSpan.FromSeconds(5)));
                }
            }

            Assert.False(File.Exists(old));
            Assert.True(File.Exists(unrelated));
            var today = DateTimeOffset.Now.ToString("yyyyMMdd");
            var files = Directory.GetFiles(directory, "flowdesk-*.log").Select(Path.GetFileName).Order().ToList();
            Assert.Contains($"flowdesk-{today}.log", files);
            Assert.Contains($"flowdesk-{today}-1.log", files);
            var all = string.Concat(files.Select(f => File.ReadAllText(Path.Combine(directory, f!))));
            Assert.Contains("Line 0 ", all);
            Assert.Contains("Line 59 ", all);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}

public class AgentLoggingTests
{
    private const string AnthropicKey = "sk-ant-" + "api03-AbCdEfGhIjKlMnOpQrStUvWxYz0123456789";

    private static readonly ComputerUseOptions FastOptions = new() { SettleDelay = TimeSpan.Zero, TypingDelay = TimeSpan.Zero };

    private static ComputerUseTaskRequest Request(string apiKey = AnthropicKey, string taskId = "t-log") => new()
    {
        TaskId = taskId,
        Instructions = "Create the customer Ada Lovelace and save.",
        Data = JsonDocument.Parse("""{"name":"Ada Lovelace","email":"ada@example.com","phone":"+44 20 7946 0018"}""").RootElement,
        Llm = new LlmSettings { Provider = LlmProviders.Anthropic, Model = "test-model", ApiKey = apiKey },
        AllowUserInput = true,
    };

    private static async Task<string> RunAsync(bool detailed)
    {
        using var log = new TempLog(detailed, detailed ? LogLevel.Debug : LogLevel.Information);
        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("type_text", new() { ["text"] = "Ada Lovelace", ["x"] = 400, ["y"] = 200 }, say: "Typing 'Ada Lovelace' into Name."),
            ScriptedChatClient.Call("ask_user", new() { ["question"] = "Which branch should 'Ada Lovelace' belong to?" }),
            ScriptedChatClient.Call("task_complete", new() { ["summary"] = "Saved Ada Lovelace (ada@example.com) in branch \"BR-07\"." }));
        var interaction = new FakeInteraction(r => new UserInputReply
            { TaskId = r.TaskId, RequestId = r.RequestId, Kind = UserReplyKind.Answered, Text = "BR-07" });
        var agent = new ComputerUseAgent(new FakeComputer(1280, 800), new FakeAgentFactory(model), new NoAppsLauncher(), FastOptions,
            log.Factory.CreateLogger<ComputerUseAgent>());

        var result = await agent.RunAsync(Request(), interaction: interaction);

        Assert.Equal(TaskOutcome.Succeeded, result.Outcome);
        return log.Read();
    }

    [Fact]
    public async Task A_task_is_logged_step_by_step_without_customer_data_or_the_api_key()
    {
        var text = await RunAsync(detailed: false);

        Assert.Contains("(task t-log): Task started: anthropic model test-model", text);
        Assert.Contains("Instructions [42 characters]", text);
        Assert.Contains("Type [12 characters] at (400, 200)", text);
        Assert.Contains("Model: Typing '[12 characters]' into Name.", text);
        Assert.Contains("Asking in the chat (Question): Which branch should '[12 characters]' belong to?", text);
        Assert.Contains("Reply from the chat after 0s: Answered, text [5 characters]", text);
        Assert.Contains("Task finished: Succeeded after 3 steps", text);
        Assert.Contains("Saved [12 characters] ([email]) in branch \"[5 characters]\".", text); // the name was not quoted

        Assert.DoesNotContain(AnthropicKey, text);
        Assert.DoesNotContain("AbCdEfGh", text);
        Assert.DoesNotContain("Ada Lovelace", text);
        Assert.DoesNotContain("ada@example.com", text);
        Assert.DoesNotContain("7946", text);
        Assert.DoesNotContain("BR-07", text);
    }

    [Fact]
    public async Task Detailed_logging_includes_the_data_but_still_not_the_api_key()
    {
        var text = await RunAsync(detailed: true);

        Assert.Contains("Type Ada Lovelace at (400, 200)", text);
        Assert.Contains("text BR-07", text);
        Assert.Contains("\"phone\":\"+44 20 7946 0018\"", text);
        Assert.Contains("[DBG]", text); // step timings and screenshots
        Assert.DoesNotContain(AnthropicKey, text);
    }

    [Fact]
    public async Task An_error_that_quotes_the_api_key_is_logged_without_it()
    {
        // 32 hex digits, like an Azure OpenAI key: only the per-task registration can catch it.
        var key = Guid.NewGuid().ToString("N");
        using var log = new TempLog();
        var model = new ScriptedChatClient(() => throw new HttpRequestException($"401 Unauthorized: the key '{key}' is not valid"));
        var agent = new ComputerUseAgent(new FakeComputer(), new FakeAgentFactory(model), new NoAppsLauncher(), FastOptions,
            log.Factory.CreateLogger<ComputerUseAgent>());

        var result = await agent.RunAsync(Request(key));

        Assert.Equal(TaskOutcome.Failed, result.Outcome);
        var text = log.Read();
        Assert.Contains("[ERR] ComputerUseAgent (task t-log): Task t-log failed", text);
        Assert.Contains("HttpRequestException: 401 Unauthorized: the key '[secret]' is not valid", text);
        Assert.DoesNotContain(key, text);
        Assert.Equal(key, LogRedactor.RedactSecrets(key)); // forgotten once the task is over
    }

    [Fact]
    public async Task Input_blocked_by_windows_is_logged_with_a_hint()
    {
        using var log = new TempLog();
        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("click", new() { ["x"] = 10, ["y"] = 10 }),
            ScriptedChatClient.Call("task_failed", new() { ["reason"] = "The click did nothing." }));
        var agent = new ComputerUseAgent(new BlockedComputer(), new FakeAgentFactory(model), new NoAppsLauncher(), FastOptions,
            log.Factory.CreateLogger<ComputerUseAgent>());

        await agent.RunAsync(Request());

        Assert.Contains("Click was blocked by Windows (access denied). If the application runs as administrator", log.Read());
    }

    private sealed class BlockedComputer : IComputer
    {
        private readonly FakeComputer _inner = new(1280, 800);
        public ScreenSize GetScreenSize() => _inner.GetScreenSize();
        public RawScreenshot CaptureScreen() => _inner.CaptureScreen();
        public ScreenPoint GetCursorPosition() => _inner.GetCursorPosition();
        public void MoveMouse(ScreenPoint point) => _inner.MoveMouse(point);
        public void Click(ScreenPoint point, MouseButton button, int clickCount) => throw new System.ComponentModel.Win32Exception(5);
        public void Drag(ScreenPoint from, ScreenPoint to) => _inner.Drag(from, to);
        public void Scroll(ScreenPoint point, int v, int h) => _inner.Scroll(point, v, h);
        public void PressKeys(IReadOnlyList<VirtualKey> chord) => _inner.PressKeys(chord);
        public void TypeText(string text, TimeSpan delay) => _inner.TypeText(text, delay);
    }

    [Fact]
    public async Task The_connection_is_logged_without_the_pairing_token()
    {
        using var log = new TempLog();
        await using var server = await FakeSocketServer.StartAsync();
        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("press_keys", new() { ["keys"] = "ctrl+s" }),
            ScriptedChatClient.Call("task_complete", new() { ["summary"] = "Saved." }));
        var options = new SocketAgentHostOptions { ServerUrl = server.Url, DeviceToken = FakeSocketServer.Token, MachineName = "test-pc" };

        await using (var host = new SocketAgentHost(options,
                         new ComputerUseAgent(new FakeComputer(1280, 800), new FakeAgentFactory(model), new NoAppsLauncher(), FastOptions,
                             log.Factory.CreateLogger<ComputerUseAgent>()),
                         new NoAppsLauncher(), log.Factory.CreateLogger<SocketAgentHost>()))
        {
            await host.StartAsync();
            await server.NextAsync(AgentSocketProtocol.MessageTypes.Hello);
            await server.SendAsync(new SocketMessage { Type = AgentSocketProtocol.MessageTypes.Start, Task = Request(taskId: "task-1") });
            await server.NextAsync(AgentSocketProtocol.MessageTypes.Result);
        }

        // A wrong token is refused; the log says so without repeating it.
        const string wrongToken = "flowdesk_dt_wrong_token_value";
        var wrong = new SocketAgentHostOptions { ServerUrl = server.Url, DeviceToken = wrongToken, MachineName = "test-pc" };
        await using (var refused = new SocketAgentHost(wrong, new ComputerUseAgent(new FakeComputer(),
                         new FakeAgentFactory(model), new NoAppsLauncher()), new NoAppsLauncher(), log.Factory.CreateLogger<SocketAgentHost>()))
        {
            var stopped = new TaskCompletionSource();
            refused.ConnectionStateChanged += (state, message) => { if (message?.Contains("pairing") == true) stopped.TrySetResult(); };
            await refused.StartAsync();
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        var text = log.Read();
        Assert.Contains("[INF] SocketAgentHost: Connection Connected: Connected to", text);
        Assert.Contains("Received task task-1 (anthropic test-model)", text);
        Assert.Contains("(task task-1): Press Control+S x1", text);
        Assert.Contains("The server rejected the pairing token for", text);
        Assert.DoesNotContain(FakeSocketServer.Token, text);
        Assert.DoesNotContain(wrongToken, text);
        Assert.DoesNotContain(AnthropicKey, text);
    }
}
