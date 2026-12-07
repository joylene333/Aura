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
            builder.UseSetting("Aura:DeviceStorePath", Path.Combine(Path.GetTempPath(), $"aura-devices-{Guid.NewGuid():N}.json"));
            builder.UseSetting("Aura:Devices:0:DeviceId", "pc-1");
            builder.UseSetting("Aura:Devices:0:Token", Token);
            builder.UseSetting("Aura:Devices:0:Owner", CurrentUser.DemoUser);
            builder.UseSetting("Aura:Devices:1:DeviceId", "someone-elses-pc");
            builder.UseSetting("Aura:Devices:1:Token", "other-token");
            builder.UseSetting("Aura:Devices:1:Owner", "someone-else@example.com");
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
    public async Task A_model_entered_on_the_page_is_used_for_the_users_tasks_and_never_sent_back()
    {
        var model = new ScriptedChatClient(ScriptedChatClient.Call("task_complete", new() { ["summary"] = "ok" }));
        var factory = new FakeAgentFactory(model);
        await using var host = CreateHost(factory);
        var http = _app.CreateClient();
        await host.StartAsync();
        await WaitUntil(async () => (await http.GetFromJsonAsync<List<DeviceInfo>>("/api/devices", Json))!.Any(d => d.DeviceId == "pc-1"));

        try
        {
            var bad = await http.PutAsJsonAsync("/api/llm", new { provider = "openai-compatible", endpoint = "http://api.example.com/v1", model = "m", apiKey = "k" });
            Assert.Equal(System.Net.HttpStatusCode.BadRequest, bad.StatusCode);

            var put = await http.PutAsJsonAsync("/api/llm", new
            {
                provider = "openai-compatible",
                endpoint = "https://llm.example.com/v1/",
                model = "vision-model",
                apiKey = "page-entered-key-123",
            });
            put.EnsureSuccessStatusCode();
            Assert.DoesNotContain("page-entered-key-123", await put.Content.ReadAsStringAsync());

            var shown = await http.GetStringAsync("/api/llm");
            Assert.DoesNotContain("page-entered-key-123", shown);
            Assert.DoesNotContain("server-side-key", shown);
            var parsed = JsonDocument.Parse(shown).RootElement;
            Assert.Equal("vision-model", parsed.GetProperty("custom").GetProperty("model").GetString());
            Assert.True(parsed.GetProperty("custom").GetProperty("hasKey").GetBoolean());

            var start = await http.PostAsJsonAsync("/api/computer-use/tasks", new { deviceId = "pc-1", instructions = "Do it." });
            Assert.Equal(System.Net.HttpStatusCode.Accepted, start.StatusCode);
            await WaitUntil(() => Task.FromResult(factory.Llm is not null));

            Assert.Equal(LlmProviders.OpenAICompatible, factory.Llm!.Provider);
            Assert.Equal("https://llm.example.com/v1", factory.Llm.Endpoint);
            Assert.Equal("vision-model", factory.Llm.Model);
            Assert.Equal("page-entered-key-123", factory.Llm.ApiKey);
        }
        finally
        {
            (await http.DeleteAsync("/api/llm")).EnsureSuccessStatusCode();
        }

        var after = JsonDocument.Parse(await http.GetStringAsync("/api/llm")).RootElement;
        Assert.Equal(JsonValueKind.Null, after.GetProperty("custom").ValueKind);
        Assert.Equal("openai", after.GetProperty("server").GetProperty("provider").GetString());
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
    public async Task Pairing_page_flow_pairs_connects_and_revokes_a_computer()
    {
        var http = _app.CreateClient();

        // 1. The user creates a pairing key on the web page.
        var pair = await http.PostAsJsonAsync("/api/pairing/devices", new { name = "Front office PC" });
        pair.EnsureSuccessStatusCode();
        var issued = await pair.Content.ReadFromJsonAsync<JsonElement>();
        var deviceId = issued.GetProperty("deviceId").GetString()!;
        var key = issued.GetProperty("pairingKey").GetString()!;

        // 2. They paste it into Aura, which reads the address and token out of it and connects.
        Assert.True(PairingKey.TryParse(key, out var serverUrl, out var token));
        Assert.Equal(_app.Server.BaseAddress.ToString().TrimEnd('/'), serverUrl);
        await using var host = CreateHost(new FakeAgentFactory(new ScriptedChatClient()), token: token);
        await host.StartAsync();

        await WaitUntil(async () => (await ListPaired(http)).Any(d => d.GetProperty("deviceId").GetString() == deviceId && d.GetProperty("online").GetBoolean()));
        var listed = (await ListPaired(http)).Single(d => d.GetProperty("deviceId").GetString() == deviceId);
        Assert.Equal("Front office PC", listed.GetProperty("name").GetString());
        Assert.False(listed.TryGetProperty("tokenHash", out _));

        // 3. Removing the computer disconnects it at once, and its key stops working.
        var revoke = await http.DeleteAsync($"/api/pairing/devices/{deviceId}");
        Assert.Equal(System.Net.HttpStatusCode.NoContent, revoke.StatusCode);

        await WaitUntil(() => Task.FromResult(host.StateMessage?.Contains("no longer accepts") == true));
        Assert.NotEqual(ConnectionState.Connected, host.State);
        Assert.DoesNotContain(await ListPaired(http), d => d.GetProperty("deviceId").GetString() == deviceId);
    }

    [Fact]
    public async Task Users_cannot_send_tasks_to_someone_elses_computer()
    {
        var http = _app.CreateClient();
        var start = await http.PostAsJsonAsync("/api/computer-use/tasks", new { deviceId = "someone-elses-pc", instructions = "anything" });
        Assert.Equal(System.Net.HttpStatusCode.NotFound, start.StatusCode);
        Assert.DoesNotContain(await ListPaired(http), d => d.GetProperty("deviceId").GetString() == "someone-elses-pc");
    }

    [Fact]
    public async Task Pairing_requires_a_name()
    {
        var response = await _app.CreateClient().PostAsJsonAsync("/api/pairing/devices", new { name = " " });
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, response.StatusCode);
    }

    private static async Task<List<JsonElement>> ListPaired(HttpClient http) =>
        (await http.GetFromJsonAsync<List<JsonElement>>("/api/pairing/devices"))!;

    [Fact]
    public async Task A_wrong_pairing_token_is_refused()
    {
        await using var host = CreateHost(new FakeAgentFactory(new ScriptedChatClient()), token: "wrong");
        await host.StartAsync();

        await WaitUntil(() => Task.FromResult(host.StateMessage?.Contains("no longer accepts") == true));
        Assert.Equal(ConnectionState.Disconnected, host.State);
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
