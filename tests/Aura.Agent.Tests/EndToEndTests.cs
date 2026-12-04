using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Aura.Agent.Hosting;
using Aura.Contracts;
using Aura.SampleWebApp;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Aura.Agent.Tests;

/// <summary>
/// Runs the sample web app in memory and connects a real <see cref="AuraAgentHost"/> to it over
/// SignalR, with a scripted model and a fake screen, to prove the whole round trip.
/// </summary>
public class EndToEndTests : IClassFixture<EndToEndTests.App>
{
    private const string Token = "test-token-123";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerOptions.Web) { Converters = { new JsonStringEnumConverter() } };
    private readonly App _app;

    public EndToEndTests(App app) => _app = app;

    public sealed class App : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
        {
            builder.UseSetting("Aura:Devices:0:DeviceId", "pc-1");
            builder.UseSetting("Aura:Devices:0:Token", Token);
            builder.UseSetting("Aura:Devices:0:Owner", "tester");
            builder.UseSetting("Aura:Llm:Provider", "openai");
            builder.UseSetting("Aura:Llm:Model", "test-model");
            builder.UseSetting("Aura:Llm:ApiKey", "server-side-key");
        }
    }

    private AuraAgentHost CreateHost(IAgentFactory factory, string token = Token, FakeComputer? computer = null)
    {
        var server = _app.Server;
        var agent = new ComputerUseAgent(computer ?? new FakeComputer(1280, 800), factory, new NoAppsLauncher(),
            new ComputerUseOptions { SettleDelay = TimeSpan.Zero, TypingDelay = TimeSpan.Zero });
        return new AuraAgentHost(new AgentHostOptions
        {
            ServerUrl = server.BaseAddress.ToString(),
            DeviceToken = token,
            MachineName = "TEST-PC",
            ConfigureHttpConnection = http =>
            {
                http.HttpMessageHandlerFactory = _ => server.CreateHandler();
                http.Transports = HttpTransportType.LongPolling;
            },
        }, agent, new NoAppsLauncher());
    }

    [Fact]
    public async Task Web_app_dispatches_a_task_and_receives_progress_and_the_result()
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("type_text", new() { ["text"] = "Ada Lovelace", ["x"] = 100, ["y"] = 100 }),
            ScriptedChatClient.Call("task_complete", new() { ["summary"] = "Entered Ada." }));
        var factory = new FakeAgentFactory(model);
        var computer = new FakeComputer(1280, 800);
        await using var host = CreateHost(factory, computer: computer);
        var http = _app.CreateClient();

        await host.StartAsync();
        await WaitUntil(async () => (await http.GetFromJsonAsync<List<DeviceInfo>>("/api/devices", Json))!.Any(d => d.DeviceId == "pc-1" && d.MachineName == "TEST-PC"));

        var start = await http.PostAsJsonAsync("/api/computer-use/tasks", new
        {
            deviceId = "pc-1",
            instructions = "Type the name.",
            data = new { name = "Ada Lovelace" },
        });
        Assert.Equal(System.Net.HttpStatusCode.Accepted, start.StatusCode);
        var taskId = (await start.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("taskId").GetString()!;

        TaskRecord? record = null;
        await WaitUntil(async () => (record = await http.GetFromJsonAsync<TaskRecord>($"/api/computer-use/tasks/{taskId}", Json))?.Result is not null);

        Assert.Equal(TaskOutcome.Succeeded, record!.Result!.Outcome);
        Assert.Equal("Entered Ada.", record.Result.Summary);
        Assert.Contains(record.Progress, p => p.Kind == ProgressKind.Action && p.Message.Contains("Ada Lovelace"));
        Assert.Contains("type Ada Lovelace", computer.Actions);

        // The LLM settings came from the server's configuration, through the hub, to the agent.
        Assert.Equal("openai", factory.Llm!.Provider);
        Assert.Equal("server-side-key", factory.Llm.ApiKey);

        // The server never stores the key with the task.
        var raw = await http.GetStringAsync($"/api/computer-use/tasks/{taskId}");
        Assert.DoesNotContain("server-side-key", raw);
    }

    [Fact]
    public async Task Web_app_can_cancel_a_running_task()
    {
        var model = new ScriptedChatClient(Enumerable.Range(0, 50)
            .Select(_ => ScriptedChatClient.Call("wait", new() { ["seconds"] = 1 })).ToArray());
        await using var host = CreateHost(new FakeAgentFactory(model));
        var http = _app.CreateClient();
        await host.StartAsync();
        await WaitUntil(async () => (await http.GetFromJsonAsync<List<DeviceInfo>>("/api/devices", Json))!.Any(d => d.DeviceId == "pc-1"));

        var start = await http.PostAsJsonAsync("/api/computer-use/tasks", new { deviceId = "pc-1", instructions = "wait forever" });
        var taskId = (await start.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("taskId").GetString()!;
        await WaitUntil(async () => (await http.GetFromJsonAsync<TaskRecord>($"/api/computer-use/tasks/{taskId}", Json))!.Progress.Count > 0);

        await http.PostAsync($"/api/computer-use/tasks/{taskId}/cancel", null);

        TaskRecord? record = null;
        await WaitUntil(async () => (record = await http.GetFromJsonAsync<TaskRecord>($"/api/computer-use/tasks/{taskId}", Json))?.Result is not null);
        Assert.Equal(TaskOutcome.Cancelled, record!.Result!.Outcome);
    }

    [Fact]
    public async Task A_wrong_pairing_token_is_refused()
    {
        await using var host = CreateHost(new FakeAgentFactory(new ScriptedChatClient()), token: "wrong");
        await host.StartAsync();

        await WaitUntil(() => Task.FromResult(host.StateMessage?.Contains("Retrying") == true));
        Assert.NotEqual(ConnectionState.Connected, host.State);
    }

    private static async Task WaitUntil(Func<Task<bool>> condition, int timeoutSeconds = 15)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition()) return;
            await Task.Delay(100);
        }
        Assert.Fail("Condition was not met in time.");
    }
}
