using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using FlowDesk.Agent.Hosting;
using FlowDesk.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FlowDesk.Agent.Tests;

/// <summary>A minimal server speaking <see cref="AgentSocketProtocol"/>, standing in for the FlowDesk server.</summary>
internal sealed class FakeSocketServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private WebSocket? _socket;
    private TaskCompletionSource _closeRequested = new();

    public const string Token = "flowdesk_dt_test";
    public Channel<SocketMessage> Received { get; } = Channel.CreateUnbounded<SocketMessage>();
    public int Attempts;
    public int Connections;
    public string? LastMachine;
    public string Url { get; private set; } = "";

    private FakeSocketServer()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls($"http://{System.Net.IPAddress.Loopback}:0");
        builder.Logging.ClearProviders();
        _app = builder.Build();
        _app.UseWebSockets();
        _app.Map("/flowdesk/ws", async context =>
        {
            Interlocked.Increment(ref Attempts);
            if (context.Request.Headers.Authorization != "Bearer " + Token)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            if (!context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = 400; return; }

            LastMachine = context.Request.Query["machine"];
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            _socket = socket;
            Interlocked.Increment(ref Connections);
            var closeRequested = _closeRequested = new TaskCompletionSource();
            var receive = ReceiveAsync(socket);
            await Task.WhenAny(receive, closeRequested.Task);
            if (closeRequested.Task.IsCompleted && socket.State == WebSocketState.Open)
                socket.Abort();
        });
    }

    public static async Task<FakeSocketServer> StartAsync()
    {
        var server = new FakeSocketServer();
        await server._app.StartAsync();
        var address = server._app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        server.Url = address.Replace("http://", "ws://");
        return server;
    }

    private async Task ReceiveAsync(WebSocket socket)
    {
        var buffer = new byte[1 << 20];
        using var message = new MemoryStream();
        try
        {
            while (socket.State == WebSocketState.Open)
            {
                var result = await socket.ReceiveAsync(buffer, CancellationToken.None);
                if (result.MessageType == WebSocketMessageType.Close) return;
                message.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage) continue;
                Received.Writer.TryWrite(JsonSerializer.Deserialize<SocketMessage>(message.ToArray(), AgentSocketProtocol.JsonOptions)!);
                message.SetLength(0);
            }
        }
        catch (WebSocketException) { }
        catch (OperationCanceledException) { }
    }

    public Task SendAsync(SocketMessage message) =>
        _socket!.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message, AgentSocketProtocol.JsonOptions), WebSocketMessageType.Text, true, CancellationToken.None);

    /// <summary>Drops the current connection, as a network blip would.</summary>
    public void DropConnection() => _closeRequested.TrySetResult();

    public async Task<SocketMessage> NextAsync(string type, TimeSpan? timeout = null)
    {
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(10));
        while (true)
        {
            var message = await Received.Reader.ReadAsync(cts.Token);
            if (message.Type == type) return message;
        }
    }

    public async ValueTask DisposeAsync()
    {
        DropConnection();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

public class SocketAgentHostTests
{
    private static readonly ComputerUseOptions Options = new()
    {
        SettleDelay = TimeSpan.Zero,
        TypingDelay = TimeSpan.Zero,
        ReportScreenshots = true,
    };

    private static ComputerUseTaskRequest Task(string id = "task-1") => new()
    {
        TaskId = id,
        Instructions = "Enter the customer and save.",
        Data = JsonDocument.Parse("""{"name":"Ada"}""").RootElement,
        Llm = new LlmSettings { Provider = LlmProviders.Anthropic, Model = "test-model", ApiKey = "k" },
        AllowUserInput = true,
        RequireApproval = true,
    };

    private static SocketAgentHost Host(FakeSocketServer server, ScriptedChatClient model, string token = FakeSocketServer.Token) =>
        new(new SocketAgentHostOptions
        {
            ServerUrl = server.Url,
            DeviceToken = token,
            MachineName = "test-pc",
            ReconnectDelay = TimeSpan.FromMilliseconds(100),
        }, new ComputerUseAgent(new FakeComputer(1280, 800), new FakeAgentFactory(model), new NoAppsLauncher(), Options), new NoAppsLauncher());

    [Fact]
    public async Task Runs_a_task_streams_screenshots_and_relays_an_approval()
    {
        await using var server = await FakeSocketServer.StartAsync();
        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("ask_user", new() { ["question"] = "Save Ada?", ["kind"] = "approval" }, say: "Everything is filled in."),
            ScriptedChatClient.Call("press_keys", new() { ["keys"] = "ctrl+s" }),
            ScriptedChatClient.Call("task_complete", new() { ["summary"] = "Saved Ada." }));
        await using var host = Host(server, model);
        await host.StartAsync();

        var hello = await server.NextAsync(AgentSocketProtocol.MessageTypes.Hello);
        Assert.Equal("test-pc", hello.Status!.MachineName);
        Assert.Equal("test-pc", server.LastMachine);

        await server.SendAsync(new SocketMessage { Type = AgentSocketProtocol.MessageTypes.Start, Task = Task() });

        var question = await server.NextAsync(AgentSocketProtocol.MessageTypes.InputRequest);
        Assert.Equal(UserInputKind.Approval, question.Request!.Kind);
        Assert.Equal("Save Ada?", question.Request.Prompt);
        Assert.NotNull(question.Request.Screenshot);

        await server.SendAsync(new SocketMessage
        {
            Type = AgentSocketProtocol.MessageTypes.Reply,
            Reply = new UserInputReply { TaskId = "task-1", RequestId = question.Request.RequestId, Kind = UserReplyKind.Approved },
        });

        var result = await server.NextAsync(AgentSocketProtocol.MessageTypes.Result);
        Assert.Equal(TaskOutcome.Succeeded, result.Result!.Outcome);
        Assert.Equal("Saved Ada.", result.Result.Summary);
    }

    [Fact]
    public async Task A_window_handler_that_throws_does_not_stop_the_task_from_reporting_its_result()
    {
        await using var server = await FakeSocketServer.StartAsync();
        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("click", new() { ["x"] = 5, ["y"] = 5 }),
            ScriptedChatClient.Call("task_complete", new() { ["summary"] = "Done." }));
        await using var host = Host(server, model);
        host.TaskStarted += _ => throw new InvalidOperationException("window failed");
        host.ProgressReported += _ => throw new InvalidOperationException("window failed");
        host.TaskFinished += _ => throw new InvalidOperationException("window failed");
        host.ConnectionStateChanged += (_, _) => throw new InvalidOperationException("window failed");
        await host.StartAsync();
        await server.NextAsync(AgentSocketProtocol.MessageTypes.Hello);

        await server.SendAsync(new SocketMessage { Type = AgentSocketProtocol.MessageTypes.Start, Task = Task() });

        var result = await server.NextAsync(AgentSocketProtocol.MessageTypes.Result);
        Assert.Equal(TaskOutcome.Succeeded, result.Result!.Outcome);
        Assert.Null(host.CurrentTask); // not stuck as busy
    }

    [Fact]
    public async Task Progress_frames_carry_thoughts_actions_and_screenshots_in_order()
    {
        await using var server = await FakeSocketServer.StartAsync();
        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("click", new() { ["x"] = 5, ["y"] = 5 }, say: "Opening the form."),
            ScriptedChatClient.Call("task_complete", new() { ["summary"] = "ok" }));
        await using var host = Host(server, model);
        await host.StartAsync();
        await server.NextAsync(AgentSocketProtocol.MessageTypes.Hello);

        await server.SendAsync(new SocketMessage { Type = AgentSocketProtocol.MessageTypes.Start, Task = Task() });
        var kinds = new List<ProgressKind>();
        while (true)
        {
            var message = await server.Received.Reader.ReadAsync(new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token);
            if (message.Type == AgentSocketProtocol.MessageTypes.Result) break;
            if (message.Type == AgentSocketProtocol.MessageTypes.Progress) kinds.Add(message.Progress!.Kind);
        }

        // The model's text arrives after the action it led to; both carry the step number, which is
        // how the server groups them.
        Assert.Equal(
            [ProgressKind.Screenshot, ProgressKind.Action, ProgressKind.Thought, ProgressKind.Screenshot],
            kinds.Where(k => k != ProgressKind.Info).ToList());
    }

    [Fact]
    public async Task A_pending_question_is_sent_again_after_a_reconnect()
    {
        await using var server = await FakeSocketServer.StartAsync();
        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("ask_user", new() { ["question"] = "Branch code?" }),
            ScriptedChatClient.Call("task_complete", new() { ["summary"] = "ok" }));
        await using var host = Host(server, model);
        await host.StartAsync();
        await server.NextAsync(AgentSocketProtocol.MessageTypes.Hello);
        await server.SendAsync(new SocketMessage { Type = AgentSocketProtocol.MessageTypes.Start, Task = Task() });

        var first = await server.NextAsync(AgentSocketProtocol.MessageTypes.InputRequest);
        server.DropConnection();

        await server.NextAsync(AgentSocketProtocol.MessageTypes.Hello);
        var again = await server.NextAsync(AgentSocketProtocol.MessageTypes.InputRequest);
        Assert.Equal(first.Request!.RequestId, again.Request!.RequestId);
        Assert.Equal(2, server.Connections);

        await server.SendAsync(new SocketMessage
        {
            Type = AgentSocketProtocol.MessageTypes.Reply,
            Reply = new UserInputReply { TaskId = "task-1", RequestId = again.Request.RequestId, Kind = UserReplyKind.Answered, Text = "BR-7" },
        });

        var result = await server.NextAsync(AgentSocketProtocol.MessageTypes.Result);
        Assert.Equal(TaskOutcome.Succeeded, result.Result!.Outcome);
    }

    [Fact]
    public async Task A_rejected_token_stops_reconnecting_and_says_why()
    {
        await using var server = await FakeSocketServer.StartAsync();
        await using var host = Host(server, new ScriptedChatClient(), token: "wrong");
        var states = new List<(ConnectionState, string?)>();
        host.ConnectionStateChanged += (s, m) => { lock (states) states.Add((s, m)); };

        await host.StartAsync();
        await System.Threading.Tasks.Task.Delay(1000);

        Assert.Equal(1, server.Attempts);
        Assert.Equal(ConnectionState.Disconnected, host.State);
        Assert.Contains("no longer accepts", host.StateMessage);
    }

    [Fact]
    public async Task Cancel_from_the_server_stops_the_task()
    {
        await using var server = await FakeSocketServer.StartAsync();
        var model = new ScriptedChatClient(ScriptedChatClient.Call("ask_user", new() { ["question"] = "Wait here?" }));
        await using var host = Host(server, model);

        await host.StartAsync();
        await server.NextAsync(AgentSocketProtocol.MessageTypes.Hello);
        await server.SendAsync(new SocketMessage { Type = AgentSocketProtocol.MessageTypes.Start, Task = Task() });
        await server.NextAsync(AgentSocketProtocol.MessageTypes.InputRequest);

        await server.SendAsync(new SocketMessage { Type = AgentSocketProtocol.MessageTypes.Cancel, TaskId = "task-1" });

        var result = await server.NextAsync(AgentSocketProtocol.MessageTypes.Result);
        Assert.Equal(TaskOutcome.Cancelled, result.Result!.Outcome);
        Assert.Single(model.Requests);
    }

    [Theory]
    [InlineData("wss://agents.example.com", "wss://agents.example.com/flowdesk/ws?machine=pc%201")]
    [InlineData("ws://flowdesk-server:2024/", "ws://flowdesk-server:2024/flowdesk/ws?machine=pc%201")]
    [InlineData("wss://h/custom/path?x=1", "wss://h/custom/path?x=1&machine=pc%201")]
    public void Builds_the_socket_address(string server, string expected) =>
        Assert.Equal(expected, SocketAgentHost.BuildUri(server, "pc 1").AbsoluteUri);

    [Fact]
    public void Pairing_keys_can_carry_websocket_addresses()
    {
        var key = PairingKey.Create("wss://agents.example.com", "flowdesk_dt_abc");
        Assert.True(PairingKey.TryParse(key, out var url, out var token));
        Assert.Equal("wss://agents.example.com", url);
        Assert.Equal("flowdesk_dt_abc", token);
    }

    [Theory]
    [InlineData("https://agents.example.com", "wss://agents.example.com")]
    [InlineData("http://flowdesk-server:2024/", "ws://flowdesk-server:2024")]
    [InlineData("https://chat.example.com:8443/api", "wss://chat.example.com:8443/api")]
    [InlineData("wss://agents.example.com", "wss://agents.example.com")]
    public void Typed_http_addresses_are_connected_to_as_websockets(string server, string expected) =>
        Assert.Equal(expected, PairingKey.ToWebSocketUrl(server));

    [Fact]
    public void Socket_frames_use_camel_case_and_string_enums()
    {
        var json = JsonSerializer.Serialize(new SocketMessage
        {
            Type = AgentSocketProtocol.MessageTypes.Reply,
            Reply = new UserInputReply { TaskId = "t", RequestId = "r", Kind = UserReplyKind.Approved },
        }, AgentSocketProtocol.JsonOptions);
        Assert.Equal("""{"type":"task.reply","reply":{"taskId":"t","requestId":"r","kind":"approved"}}""", json);
    }
}
