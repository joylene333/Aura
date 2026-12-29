using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using FlowDesk.Contracts;

namespace FlowDesk.Agent.Tests;

/// <summary>
/// A run whose model is the caller's model gateway: its key is a token for that run, each call says what it is for, and
/// the gateway's refusals end the run with a plain message, never with another model.
/// </summary>
[Collection(nameof(ModelCallTimeoutChanges))]
public class ModelGatewayTests
{
    private static readonly string RunToken = string.Join("-", "run", "token", "for", "test");

    private static LlmSettings Gateway(string endpoint, string agent = "desktopTask") => new()
    {
        Provider = LlmProviders.OpenAICompatible, Model = "test-model", Endpoint = endpoint, ApiKey = RunToken,
        ModelGateway = true, AgentKind = agent,
    };

    private static ComputerUseTaskRequest Task(LlmSettings llm) => new() { TaskId = "gateway", Instructions = "Type hello.", Llm = llm };

    private static ComputerUseAgent Agent() => new(new FakeComputer(), new AgentFactory(), new NoAppsLauncher(),
        new ComputerUseOptions
        {
            SettleDelay = TimeSpan.Zero, VerifyCompletion = false, CheckDataFirst = false,
            ModelRetries = 1, ModelRetryDelay = TimeSpan.FromMilliseconds(20),
        });

    /// <summary>A gateway that refuses every call, and keeps the headers each call came with.</summary>
    private static TroubledModelServer Refusing(int status, ConcurrentQueue<Dictionary<string, string?>> seen) => new((_, context, _) =>
    {
        seen.Enqueue(new Dictionary<string, string?>
        {
            ["authorization"] = context.Request.Headers["Authorization"],
            ["agent"] = context.Request.Headers[ModelGateway.AgentHeader],
            ["step"] = context.Request.Headers[ModelGateway.StepHeader],
        });
        return TroubledModelServer.NoImages(context, status, "The token has expired.");
    });

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    public async System.Threading.Tasks.Task A_refused_token_ends_the_run_plainly_and_is_not_tried_again(int status)
    {
        var seen = new ConcurrentQueue<Dictionary<string, string?>>();
        using var gateway = Refusing(status, seen);

        var result = await Agent().RunAsync(Task(Gateway(gateway.Endpoint)));

        Assert.Equal(TaskOutcome.Failed, result.Outcome);
        Assert.Equal($"Model access for this run has ended, or the model gateway refused it (HTTP {status}). Start the work again " +
                     "from the flow to get new access.", result.Summary);
        var call = Assert.Single(seen);
        Assert.Equal($"Bearer {RunToken}", call["authorization"]);
        Assert.Equal("desktopTask", call["agent"]);
        Assert.Equal("step 1", call["step"]);
        Assert.DoesNotContain(RunToken, result.Summary);
    }

    [Fact]
    public async System.Threading.Tasks.Task A_model_that_is_not_a_gateway_gets_no_FlowDesk_headers_and_keeps_its_own_errors()
    {
        var seen = new ConcurrentQueue<Dictionary<string, string?>>();
        using var server = Refusing(401, seen);
        var own = new LlmSettings { Provider = LlmProviders.OpenAICompatible, Model = "test-model", Endpoint = server.Endpoint, ApiKey = RunToken };

        var result = await Agent().RunAsync(Task(own));

        Assert.Equal(TaskOutcome.Failed, result.Outcome);
        Assert.StartsWith("Error: ", result.Summary);
        var call = Assert.Single(seen);
        Assert.Null(call["agent"]);
        Assert.Null(call["step"]);
    }

    [Fact]
    public async System.Threading.Tasks.Task A_gateway_that_cannot_be_reached_is_named()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop(); // nothing listens there now

        var result = await Agent().RunAsync(Task(Gateway($"http://{IPAddress.Loopback}:{port}/v1")));

        Assert.Equal(TaskOutcome.Failed, result.Outcome);
        Assert.Equal($"The model gateway at http://{IPAddress.Loopback}:{port} cannot be reached. Check FLOWDESK_MODEL_GATEWAY_URL on the " +
                     "FlowDesk server, and that the gateway is running and reachable from this computer.", result.Summary);
    }

    [Fact]
    public void The_server_s_gateway_fields_are_read_and_the_token_is_never_shown()
    {
        var json = $$"""
            {"provider":"openai-compatible","model":"default","apiKey":"{{RunToken}}","endpoint":"http://192.168.1.20:9/v1",
             "modelGateway":true,"agentKind":"webSearch","screenMarks":"controls"}
            """;
        var llm = JsonSerializer.Deserialize<LlmSettings>(json, AgentSocketProtocol.JsonOptions)!;

        Assert.True(llm.ModelGateway);
        Assert.Equal("webSearch", llm.AgentKind);
        Assert.True(ModelGateway.Uses(llm));
        Assert.DoesNotContain(RunToken, llm.ToString());
        Assert.False(ModelGateway.Uses(new LlmSettings { Provider = "openai-compatible", Model = "m", ApiKey = "" }));
    }

    [Theory]
    [InlineData("step 12", "step 12")]
    [InlineData("  ", "call")]
    [InlineData(null, "call")]
    [InlineData("learning step 3\r\nX-Other: 1", "learning step 3X-Other: 1")]
    [InlineData("é step", "step")]
    public void Header_values_are_plain_short_text(string? label, string expected)
    {
        Assert.Equal(expected, ModelGateway.Clean(label, "call"));
        Assert.Equal(64, ModelGateway.Clean(new string('a', 100), "call").Length);
    }

    [Fact]
    public async System.Threading.Tasks.Task The_label_holds_for_its_call_only()
    {
        Assert.Null(ModelCallLabel.Current);
        string? inside, beside = "unset";
        using (ModelCallLabel.Use("final check"))
        {
            await System.Threading.Tasks.Task.Yield();
            inside = ModelCallLabel.Current;
            await System.Threading.Tasks.Task.Run(async () =>
            {
                using var other = ModelCallLabel.Use("data check");
                await System.Threading.Tasks.Task.Yield();
            });
            beside = ModelCallLabel.Current;
        }
        Assert.Equal("final check", inside);
        Assert.Equal("final check", beside); // a call alongside does not change this one's label
        Assert.Null(ModelCallLabel.Current);
    }
}
