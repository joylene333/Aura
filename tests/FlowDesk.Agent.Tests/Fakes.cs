using System.Runtime.CompilerServices;
using FlowDesk.Contracts;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace FlowDesk.Agent.Tests;

internal sealed class FakeComputer(int width = 2560, int height = 1600) : IComputer
{
    private int _version, _shown;

    public List<string> Actions { get; } = [];
    public ScreenPoint Cursor { get; set; } = new(10, 10);
    public int Captures { get; private set; }

    /// <summary>
    /// The screen stays as it is, whatever FlowDesk does (an application that ignores it). Otherwise, like a real
    /// screen, it looks different after each click, drag, scroll, key or typed text; moving the mouse changes nothing.
    /// </summary>
    public bool StaticScreen { get; set; }

    /// <summary>Something happened on the screen.</summary>
    public void Touch() => _version++;

    public ScreenSize GetScreenSize() => new(width, height);

    public RawScreenshot CaptureScreen()
    {
        Captures++;
        var pixels = new byte[width * height * 4];
        if (!StaticScreen) _shown = _version;
        if (_shown > 0) Array.Fill(pixels, (byte)(_shown * 53 % 200));
        return new RawScreenshot(new ScreenSize(width, height), pixels);
    }

    public ScreenPoint GetCursorPosition() => Cursor;
    public void MoveMouse(ScreenPoint point) { Cursor = point; Actions.Add($"move {point.X},{point.Y}"); }
    public void Click(ScreenPoint point, MouseButton button, int clickCount) { Cursor = point; Touch(); Actions.Add($"click {button} {point.X},{point.Y} x{clickCount}"); }
    public void Drag(ScreenPoint from, ScreenPoint to) { Cursor = to; Touch(); Actions.Add($"drag {from.X},{from.Y}->{to.X},{to.Y}"); }
    public void Scroll(ScreenPoint point, int v, int h) { Cursor = point; Touch(); Actions.Add($"scroll {v},{h}"); }
    public void PressKeys(IReadOnlyList<VirtualKey> chord) { Touch(); Actions.Add("keys " + string.Join("+", chord)); }
    public void TypeText(string text, TimeSpan delay) { Touch(); Actions.Add($"type {text}"); }
}

internal sealed class NoAppsLauncher : IApplicationLauncher
{
    public IReadOnlyList<AllowedApplication> Applications { get; } = [];
    public bool TryLaunch(ApplicationEntry application, out string message, out int? processId) { message = "no"; processId = null; return false; }
}

/// <summary>A model that replies with a fixed script, one response per call, and records what it was sent.</summary>
internal sealed class ScriptedChatClient(params Func<ChatResponse>[] script) : IChatClient
{
    private int _next;
    public List<List<ChatMessage>> Requests { get; } = [];
    public ChatOptions? LastOptions { get; private set; }

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        Requests.Add(messages.ToList());
        LastOptions = options;
        var response = _next < script.Length
            ? script[_next++]()
            : new ChatResponse(new ChatMessage(ChatRole.Assistant, "I have nothing more to do."));
        response.Usage ??= new UsageDetails { InputTokenCount = 100, OutputTokenCount = 10 };
        return Task.FromResult(response);
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await GetResponseAsync(messages, options, cancellationToken);
        foreach (var update in response.ToChatResponseUpdates()) yield return update;
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }

    public static Func<ChatResponse> Call(string name, Dictionary<string, object?> args, string? say = null) => () =>
    {
        var contents = new List<AIContent>();
        if (say is not null) contents.Add(new TextContent(say));
        contents.Add(new FunctionCallContent(Guid.NewGuid().ToString("N"), name, args));
        return new ChatResponse(new ChatMessage(ChatRole.Assistant, contents)) { FinishReason = ChatFinishReason.ToolCalls };
    };

    public static Func<ChatResponse> Say(string text) => () => new ChatResponse(new ChatMessage(ChatRole.Assistant, text));
}

/// <summary>
/// Gives the agent the scripted model. The completion check (an agent created without tools) gets
/// <paramref name="checker"/>, which confirms by default, so tests that don't care about it are unaffected.
/// </summary>
internal sealed class FakeAgentFactory(IChatClient client, IChatClient? checker = null) : IAgentFactory
{
    public ChatClientAgentOptions? Options { get; private set; }
    /// <summary>The options the completion check was created with.</summary>
    public ChatClientAgentOptions? CheckerOptions { get; private set; }
    public LlmSettings? Llm { get; private set; }
    public IChatClient Checker { get; } = checker ?? new ScriptedChatClient(ScriptedChatClient.Say("CONFIRMED"), ScriptedChatClient.Say("CONFIRMED"),
        ScriptedChatClient.Say("CONFIRMED"), ScriptedChatClient.Say("CONFIRMED"));

    /// <summary>Answers the data check FlowDesk runs at the start of tasks that may ask questions; by default, nothing to ask.</summary>
    public IChatClient DataChecker { get; init; } = new RepeatingChatClient("OK");

    /// <summary>The options the data check was created with, if it ran.</summary>
    public ChatClientAgentOptions? DataCheckOptions { get; private set; }

    /// <summary>Answers the vision model's looks (look_closer, read_grid); by default, it cannot read anything.</summary>
    public IChatClient Vision { get; init; } = new RepeatingChatClient("I cannot tell.");

    /// <summary>The model settings the vision model was created with, if it was.</summary>
    public LlmSettings? VisionLlm { get; private set; }

    public AIAgent Create(LlmSettings llm, ChatClientAgentOptions options)
    {
        if (options.Name == "FlowDeskVision")
        {
            VisionLlm = llm;
            return new ChatClientAgent(Vision, options);
        }
        Llm = llm;
        if (options.Name == "FlowDeskDataCheck")
        {
            DataCheckOptions = options;
            return new ChatClientAgent(DataChecker, options);
        }
        if (options.ChatOptions?.Tools is null or { Count: 0 })
        {
            CheckerOptions = options;
            return new ChatClientAgent(Checker, options);
        }
        Options = options;
        return new ChatClientAgent(client, options);
    }
}

/// <summary>Gives the same reply every time, and counts the calls.</summary>
internal sealed class RepeatingChatClient(string reply, TimeSpan? delay = null) : IChatClient
{
    public int Calls;

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref Calls);
        if (delay is { } wait) await Task.Delay(wait, cancellationToken);
        return new ChatResponse(new ChatMessage(ChatRole.Assistant, reply));
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await GetResponseAsync(messages, options, cancellationToken);
        foreach (var update in response.ToChatResponseUpdates()) yield return update;
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}

internal sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
{
    public void Report(T value) => handler(value);
}
