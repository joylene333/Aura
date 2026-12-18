using System.Diagnostics;
using System.Runtime.CompilerServices;
using FlowDesk.Contracts;
using Microsoft.Extensions.AI;

namespace FlowDesk.Agent.Tests;

/// <summary>A model that takes its time, as a local model reading a long prompt does; it stops when the task is stopped.</summary>
internal sealed class SlowChatClient(TimeSpan delay, IChatClient inner) : IChatClient
{
    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        await Task.Delay(delay, cancellationToken);
        return await inner.GetResponseAsync(messages, options, cancellationToken);
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await GetResponseAsync(messages, options, cancellationToken);
        foreach (var update in response.ToChatResponseUpdates()) yield return update;
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}

/// <summary>Types as a real keyboard does: one character at a time, with the pause between keys.</summary>
internal sealed class SlowKeyboard : IComputer
{
    private readonly FakeComputer _inner = new(1280, 800);
    public int Typed { get; private set; }
    public ScreenSize GetScreenSize() => _inner.GetScreenSize();
    public RawScreenshot CaptureScreen() => _inner.CaptureScreen();
    public ScreenPoint GetCursorPosition() => _inner.GetCursorPosition();
    public void MoveMouse(ScreenPoint point) => _inner.MoveMouse(point);
    public void Click(ScreenPoint point, MouseButton button, int clickCount) => _inner.Click(point, button, clickCount);
    public void Drag(ScreenPoint from, ScreenPoint to) => _inner.Drag(from, to);
    public void Scroll(ScreenPoint point, int vertical, int horizontal) => _inner.Scroll(point, vertical, horizontal);
    public void PressKeys(IReadOnlyList<VirtualKey> chord) => _inner.PressKeys(chord);
    public void TypeText(string text, TimeSpan delay)
    {
        foreach (var _ in text)
        {
            Typed++;
            Thread.Sleep(Math.Max(1, (int)delay.TotalMilliseconds));
        }
        _inner.TypeText(text, TimeSpan.Zero);
    }
}

/// <summary>A person who never answers.</summary>
internal sealed class SilentPerson : IUserInteraction
{
    public async Task<UserInputReply> AskAsync(UserInputRequest request, CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        throw new InvalidOperationException();
    }
}

/// <summary>
/// Stopping a task from the chat (Langflow, Robility Flow, the tray) takes effect at once, whatever FlowDesk is doing:
/// waiting for the model, waiting on the screen, typing a long text, filling a form, or waiting for a person's answer.
/// </summary>
public class StopTests
{
    private static readonly TimeSpan StopAt = TimeSpan.FromMilliseconds(600);

    /// <summary>A stop must end the task within this long of being asked.</summary>
    private static readonly TimeSpan Promptly = TimeSpan.FromSeconds(1.5);

    private static LlmSettings Llm => new() { Provider = LlmProviders.OpenAICompatible, Model = "test-model", ApiKey = "" };

    private static async Task<(TaskResult Result, TimeSpan Late)> StopDuring(IChatClient model, IComputer? computer = null,
        Action<ComputerUseOptions>? configure = null, IUserInteraction? person = null, ScreenTextReader? text = null, bool canAsk = false)
    {
        var options = new ComputerUseOptions { SettleDelay = TimeSpan.Zero, CheckDataFirst = false };
        configure?.Invoke(options);
        var factory = new FakeAgentFactory(model) { DataChecker = new SlowChatClient(TimeSpan.FromMinutes(5), new RepeatingChatClient("OK")) };
        var agent = new ComputerUseAgent(computer ?? new FakeComputer(), factory, new NoAppsLauncher(), options, screenText: text);
        using var stop = new CancellationTokenSource(StopAt);
        var timer = Stopwatch.StartNew();
        var result = await agent.RunAsync(new ComputerUseTaskRequest
        {
            TaskId = "stop", Instructions = "Do the work.", Llm = Llm, AllowUserInput = canAsk,
        }, cancellationToken: stop.Token, interaction: person);
        return (result, timer.Elapsed - StopAt);
    }

    private static void StoppedPromptly((TaskResult Result, TimeSpan Late) run)
    {
        Assert.True(run.Result.Outcome == TaskOutcome.Cancelled, $"{run.Result.Outcome}: {run.Result.Summary}");
        Assert.Equal("Cancelled.", run.Result.Summary);
        Assert.True(run.Late < Promptly, $"It stopped {run.Late.TotalSeconds:0.0}s after it was asked to.");
    }

    [Fact]
    public async Task While_the_model_is_thinking() =>
        StoppedPromptly(await StopDuring(new SlowChatClient(TimeSpan.FromMinutes(5), new ScriptedChatClient())));

    [Fact]
    public async Task While_the_data_is_checked_before_starting() =>
        StoppedPromptly(await StopDuring(new SlowChatClient(TimeSpan.FromMinutes(5), new ScriptedChatClient()),
            configure: o => o.CheckDataFirst = true, person: new SilentPerson(), canAsk: true));

    [Fact]
    public async Task While_waiting() =>
        StoppedPromptly(await StopDuring(new ScriptedChatClient(ScriptedChatClient.Call("wait", new() { ["seconds"] = 30 }))));

    [Fact]
    public async Task While_waiting_for_the_screen_to_change() =>
        StoppedPromptly(await StopDuring(new ScriptedChatClient(ScriptedChatClient.Call("wait_until", new() { ["condition"] = "changes", ["seconds"] = 60 }))));

    [Fact]
    public async Task While_waiting_for_a_text_to_appear()
    {
        var engine = new FakeTextEngine((_, _, _) => [FakeTextEngine.Line("Loading", 10, 10, 100, 20)]);
        StoppedPromptly(await StopDuring(
            new ScriptedChatClient(ScriptedChatClient.Call("wait_until", new() { ["condition"] = "text_appears", ["text"] = "Done", ["seconds"] = 60 })),
            text: new ScreenTextReader(engine), configure: o => o.ReadScreenText = false));
    }

    [Fact]
    public async Task While_typing_a_long_text()
    {
        var keyboard = new SlowKeyboard();
        var run = await StopDuring(new ScriptedChatClient(ScriptedChatClient.Call("type_text", new() { ["text"] = new string('a', 2000) })),
            keyboard, o => o.TypingDelay = TimeSpan.FromMilliseconds(5));
        StoppedPromptly(run);
        Assert.True(keyboard.Typed < 2000, "It typed the whole text after being stopped.");
    }

    [Fact]
    public async Task While_filling_a_form()
    {
        var keyboard = new SlowKeyboard();
        var fields = Enumerable.Range(0, 10).Select(i => new Dictionary<string, object?> { ["x"] = 200, ["y"] = 50 + i * 60, ["value"] = new string('b', 100) }).ToArray();
        var run = await StopDuring(new ScriptedChatClient(ScriptedChatClient.Call("fill_form", new() { ["fields"] = fields })),
            keyboard, o => o.TypingDelay = TimeSpan.FromMilliseconds(5));
        StoppedPromptly(run);
        Assert.True(keyboard.Typed < 1000, "It filled every field after being stopped.");
    }

    [Fact]
    public async Task While_waiting_for_a_persons_answer() =>
        StoppedPromptly(await StopDuring(
            new ScriptedChatClient(ScriptedChatClient.Call("ask_user", new() { ["question"] = "Which customer?" })),
            person: new SilentPerson(), canAsk: true));

    [Fact]
    public async Task While_the_finished_work_is_checked()
    {
        var model = new ScriptedChatClient(ScriptedChatClient.Call("task_complete", new() { ["summary"] = "Done." }));
        var options = new ComputerUseOptions { SettleDelay = TimeSpan.Zero, CheckDataFirst = false };
        var factory = new FakeAgentFactory(model, new SlowChatClient(TimeSpan.FromMinutes(5), new RepeatingChatClient("CONFIRMED")));
        var agent = new ComputerUseAgent(new FakeComputer(), factory, new NoAppsLauncher(), options);
        using var stop = new CancellationTokenSource(StopAt);
        var timer = Stopwatch.StartNew();
        var result = await agent.RunAsync(new ComputerUseTaskRequest { TaskId = "stop", Instructions = "Do the work.", Llm = Llm }, cancellationToken: stop.Token);
        StoppedPromptly((result, timer.Elapsed - StopAt));
    }

    [Theory]
    [InlineData("abcdefghij", 3, new[] { "abc", "def", "ghi", "j" })]
    [InlineData("ab\r\ncd", 3, new[] { "ab\r\n", "cd" })]
    [InlineData("a\ud83d\ude00bc", 2, new[] { "a\ud83d\ude00", "bc" })]
    public void Long_typing_is_cut_into_pieces_without_breaking_a_line_break_or_an_emoji(string text, int keysPerPiece, string[] pieces) =>
        Assert.Equal(pieces, Typing.Pieces(text, Typing.Piece / keysPerPiece));

    [Fact]
    public void Typing_without_a_pause_between_keys_still_comes_in_pieces() =>
        Assert.Equal(3, Typing.Pieces(new string('x', 450), TimeSpan.Zero).Count());
}
