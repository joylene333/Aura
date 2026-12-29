using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using FlowDesk.Contracts;

namespace FlowDesk.Agent.Tests;

/// <summary>A model server on this machine that is busy or slow, as a local model often is.</summary>
internal sealed class TroubledModelServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Func<int, HttpListenerContext, CancellationToken, Task> _answer;
    private int _requests;

    public TroubledModelServer(Func<int, HttpListenerContext, CancellationToken, Task> answer)
    {
        _answer = answer;
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        Endpoint = $"http://{IPAddress.Loopback}:{port}/v1";
        _listener.Prefixes.Add($"http://{IPAddress.Loopback}:{port}/");
        _listener.Start();
        _ = Task.Run(ServeAsync);
    }

    public string Endpoint { get; }
    public int Requests => Volatile.Read(ref _requests);

    private async Task ServeAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync(); }
            catch { return; }
            var n = Interlocked.Increment(ref _requests);
            _ = Task.Run(async () =>
            {
                try { await _answer(n, context, _stop.Token); }
                catch { /* the client went away */ }
                finally { try { context.Response.Close(); } catch { } }
            });
        }
    }

    public static async Task Busy(HttpListenerContext context)
    {
        context.Response.StatusCode = 503;
        context.Response.ContentType = "application/json";
        var body = Encoding.UTF8.GetBytes("""{"error":{"message":"The model is busy.","type":"server_error"}}""");
        await context.Response.OutputStream.WriteAsync(body);
    }

    /// <summary>A model server's answer to a request with an image, from a model that takes only text.</summary>
    public static async Task NoImages(HttpListenerContext context, int status, string message)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        var body = Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(new { error = new { message, type = "invalid_request_error" } }));
        await context.Response.OutputStream.WriteAsync(body);
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Close();
    }
}

[CollectionDefinition(nameof(ModelCallTimeoutChanges), DisableParallelization = true)]
public class ModelCallTimeoutChanges;

/// <summary>
/// Each model call goes out once, and FlowDesk alone decides when to send it again. The OpenAI client used to resend
/// a call by itself (up to 3 times, after 100 seconds of waiting each), so a slow local model got up to 16 copies of a
/// call, each one computed in full, and a stop meanwhile was reported as a failure.
/// </summary>
[Collection(nameof(ModelCallTimeoutChanges))]
public class ModelServerTests
{
    private static ComputerUseTaskRequest Task(string endpoint) => new()
    {
        TaskId = "model-server", Instructions = "Type hello.",
        Llm = new LlmSettings { Provider = LlmProviders.OpenAICompatible, Model = "test-model", Endpoint = endpoint, ApiKey = "" },
    };

    private static ComputerUseAgent Agent(int retries = 2) => new(new FakeComputer(), new AgentFactory(), new NoAppsLauncher(),
        new ComputerUseOptions
        {
            SettleDelay = TimeSpan.Zero, VerifyCompletion = false, CheckDataFirst = false,
            ModelRetries = retries, ModelRetryDelay = TimeSpan.FromMilliseconds(50),
        });

    [Fact]
    public async Task A_busy_model_gets_each_call_once_per_try()
    {
        using var server = new TroubledModelServer((_, context, _) => TroubledModelServer.Busy(context));
        var result = await Agent(retries: 2).RunAsync(Task(server.Endpoint));

        Assert.Equal(TaskOutcome.Failed, result.Outcome);
        Assert.Equal(3, server.Requests); // the first try and FlowDesk's 2 retries; nothing resent behind its back
    }

    [Theory]
    [InlineData(400, "Invalid content type. image_url is only supported by certain models.")]
    [InlineData(500, "test-model is not a multimodal model")]
    public async Task A_model_that_does_not_take_images_is_named_as_the_cause_and_not_asked_again(int status, string message)
    {
        using var server = new TroubledModelServer((_, context, _) => TroubledModelServer.NoImages(context, status, message));
        var result = await Agent(retries: 2).RunAsync(Task(server.Endpoint));

        Assert.Equal(TaskOutcome.Failed, result.Outcome);
        Assert.Equal("The model \"test-model\" does not accept images. Desktop tasks need a model that can see the screen (a vision " +
                     "model): set one in FLOWDESK_LLM_MODEL on the FlowDesk server. Web search and web routines work with this model.",
            result.Summary);
        Assert.Equal(1, server.Requests); // asking again would get the same answer
    }

    [Theory]
    [InlineData("Invalid content type. image_url is only supported by certain models.", true)]
    [InlineData("Model does not support images. Please use a model that does.", true)]
    [InlineData("image input is not supported - hint: if this is unexpected, you may need to provide the mmproj", true)]
    [InlineData("At most 0 image(s) may be provided in one request.", true)]
    [InlineData("this model is missing data required for image input", true)]
    [InlineData("Vision is not enabled for this model", true)]
    [InlineData("The model `x` does not exist or you do not have access to it.", false)]
    [InlineData("Incorrect API key provided.", false)]
    [InlineData("This model's maximum context length is 8192 tokens.", false)]
    [InlineData("The image is too large: the limit is 20 MB.", false)]
    public void A_refusal_of_images_is_told_from_other_model_errors(string message, bool refusesImages)
    {
        Assert.Equal(refusesImages, ModelErrors.RefusesImages(new InvalidOperationException("Service request failed.", new Exception(message))));
    }

    [Fact]
    public async Task A_model_that_does_not_answer_in_time_is_asked_once_and_named_as_the_cause()
    {
        var before = AgentFactory.ModelCallTimeout;
        AgentFactory.ModelCallTimeout = TimeSpan.FromSeconds(2);
        try
        {
            using var server = new TroubledModelServer((_, _, stop) => System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(30), stop));
            var timer = Stopwatch.StartNew();
            var result = await Agent().RunAsync(Task(server.Endpoint));

            Assert.Equal(TaskOutcome.Failed, result.Outcome);
            Assert.StartsWith("The model did not answer within 2 seconds.", result.Summary);
            Assert.Equal(1, server.Requests); // a model still working on a call is not handed a second copy
            Assert.True(timer.Elapsed < TimeSpan.FromSeconds(10), $"It took {timer.Elapsed.TotalSeconds:0.0}s.");
        }
        finally
        {
            AgentFactory.ModelCallTimeout = before;
        }
    }

    [Fact]
    public async Task A_stop_while_the_model_is_slow_ends_the_task_at_once_as_cancelled()
    {
        using var server = new TroubledModelServer((_, _, stop) => System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(60), stop));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var timer = Stopwatch.StartNew();
        var result = await Agent().RunAsync(Task(server.Endpoint), cancellationToken: cts.Token);

        Assert.Equal(TaskOutcome.Cancelled, result.Outcome);
        Assert.Equal("Cancelled.", result.Summary);
        Assert.Equal(1, server.Requests);
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(3), $"It stopped after {timer.Elapsed.TotalSeconds:0.0}s.");
    }
}
