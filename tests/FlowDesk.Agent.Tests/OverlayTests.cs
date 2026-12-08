using System.Text.Json;
using FlowDesk.Contracts;
using SkiaSharp;

namespace FlowDesk.Agent.Tests;

/// <summary>Records what the agent asks of the overlay, in order, alongside screen captures.</summary>
internal sealed class RecordingOverlay(List<string> log) : IScreenOverlay
{
    public bool Visible { get; private set; }
    public List<OverlayState> Shown { get; } = [];

    public void Show(OverlayState state)
    {
        Visible = true;
        Shown.Add(state);
        log.Add($"show {state.Mode}");
    }

    public void Hide()
    {
        Visible = false;
        log.Add("hide");
    }

    public IDisposable ConcealForCapture()
    {
        log.Add("conceal");
        return new Callback(() => log.Add("restore"));
    }

    private sealed class Callback(Action action) : IDisposable
    {
        public void Dispose() => action();
    }
}

/// <summary>Logs captures into the same list as <see cref="RecordingOverlay"/>.</summary>
internal sealed class LoggingComputer(IComputer inner, List<string> log) : IComputer
{
    public ScreenSize GetScreenSize() => inner.GetScreenSize();
    public RawScreenshot CaptureScreen() { log.Add("capture"); return inner.CaptureScreen(); }
    public ScreenPoint GetCursorPosition() => inner.GetCursorPosition();
    public void MoveMouse(ScreenPoint point) => inner.MoveMouse(point);
    public void Click(ScreenPoint point, MouseButton button, int clickCount) { log.Add("click"); inner.Click(point, button, clickCount); }
    public void Drag(ScreenPoint from, ScreenPoint to) => inner.Drag(from, to);
    public void Scroll(ScreenPoint point, int v, int h) => inner.Scroll(point, v, h);
    public void PressKeys(IReadOnlyList<VirtualKey> chord) => inner.PressKeys(chord);
    public void TypeText(string text, TimeSpan delay) => inner.TypeText(text, delay);
}

public class OverlayTests
{
    private static readonly ComputerUseOptions FastOptions = new() { SettleDelay = TimeSpan.Zero, TypingDelay = TimeSpan.Zero };

    private static ComputerUseTaskRequest Request(bool allowInput = false) => new()
    {
        TaskId = "t1",
        Instructions = "Enter the customer and save.",
        Data = JsonDocument.Parse("""{"name":"Ada"}""").RootElement,
        Llm = new LlmSettings { Provider = LlmProviders.Anthropic, Model = "claude-opus-5-5", ApiKey = "k" },
        AllowUserInput = allowInput,
    };

    private static (ComputerUseAgent Agent, RecordingOverlay Overlay, List<string> Log) Create(ScriptedChatClient model)
    {
        var log = new List<string>();
        var overlay = new RecordingOverlay(log);
        var computer = new LoggingComputer(new FakeComputer(1280, 800), log);
        return (new ComputerUseAgent(computer, new FakeAgentFactory(model), new NoAppsLauncher(), FastOptions, overlay: overlay), overlay, log);
    }

    [Fact]
    public async Task The_frame_is_shown_while_working_kept_out_of_screenshots_and_hidden_at_the_end()
    {
        var (agent, overlay, log) = Create(new ScriptedChatClient(
            ScriptedChatClient.Call("click", new() { ["x"] = 100, ["y"] = 100 }),
            ScriptedChatClient.Call("task_complete", new() { ["summary"] = "Saved." })));

        var result = await agent.RunAsync(Request());

        Assert.Equal(TaskOutcome.Succeeded, result.Outcome);
        Assert.Equal("show Working", log[0]);
        Assert.Equal("hide", log[^1]);
        Assert.False(overlay.Visible);

        // Every capture happens with the frame concealed (a no-op where Windows excludes it already).
        for (var i = 0; i < log.Count; i++)
        {
            if (log[i] != "capture") continue;
            Assert.Equal("conceal", log[i - 1]);
            Assert.Equal("restore", log[i + 1]);
        }
        Assert.Contains("capture", log);

        // The tab names the action in progress.
        Assert.Contains(overlay.Shown, s => s.Mode == OverlayMode.Working && s.Detail?.Contains("Click", StringComparison.OrdinalIgnoreCase) == true);
    }

    [Fact]
    public async Task While_waiting_for_the_chat_the_frame_says_so_then_returns_to_working()
    {
        var (agent, overlay, log) = Create(new ScriptedChatClient(
            ScriptedChatClient.Call("ask_user", new() { ["question"] = "Which branch code?" }),
            ScriptedChatClient.Call("task_complete", new() { ["summary"] = "Saved." })));
        var interaction = new FakeInteraction(r => new UserInputReply
            { TaskId = r.TaskId, RequestId = r.RequestId, Kind = UserReplyKind.Answered, Text = "BR-07" });

        var result = await agent.RunAsync(Request(allowInput: true), interaction: interaction);

        Assert.Equal(TaskOutcome.Succeeded, result.Outcome);
        var waiting = Assert.Single(overlay.Shown, s => s.Mode == OverlayMode.WaitingForUser);
        Assert.Equal("Which branch code?", waiting.Detail);
        var waitingAt = log.IndexOf("show WaitingForUser");
        Assert.Equal("show Working", log[waitingAt + 1]);
        Assert.Equal("hide", log[^1]);
    }

    [Fact]
    public async Task The_frame_is_hidden_when_the_task_fails_or_is_cancelled()
    {
        var (failing, failingOverlay, _) = Create(new ScriptedChatClient(() => throw new InvalidOperationException("model down")));
        var failed = await failing.RunAsync(Request());
        Assert.Equal(TaskOutcome.Failed, failed.Outcome);
        Assert.False(failingOverlay.Visible);

        var (cancelled, cancelledOverlay, _) = Create(new ScriptedChatClient(
            ScriptedChatClient.Call("click", new() { ["x"] = 1, ["y"] = 1 })));
        var result = await cancelled.RunAsync(Request(), cancellationToken: new CancellationToken(canceled: true));
        Assert.Equal(TaskOutcome.Cancelled, result.Outcome);
        Assert.False(cancelledOverlay.Visible);
    }

    [Theory]
    [InlineData(OverlayMode.Working, OverlayColor.Green)]
    [InlineData(OverlayMode.Working, OverlayColor.Blue)]
    [InlineData(OverlayMode.WaitingForUser, OverlayColor.Green)]
    public void The_renderer_draws_an_opaque_frame_and_tab_and_leaves_the_middle_clear(OverlayMode mode, OverlayColor color)
    {
        const int width = 1600, height = 900;
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bitmap))
        {
            var state = mode == OverlayMode.Working ? OverlayState.Working("Typing the customer name") : OverlayState.WaitingForUser("Save?");
            OverlayRenderer.Render(canvas, width, height, 1f, state, color);
        }

        var border = OverlayRenderer.BorderColor(mode, color);
        foreach (var (x, y) in new[] { (1, height / 2), (width - 2, height / 2), (width / 4, height - 2), (width / 4, 1) })
        {
            var pixel = bitmap.GetPixel(x, y);
            Assert.Equal(255, pixel.Alpha);
            Assert.Equal(border.Red, pixel.Red);
            Assert.Equal(border.Green, pixel.Green);
            Assert.Equal(border.Blue, pixel.Blue);
        }

        Assert.Equal(255, bitmap.GetPixel(width / 2, 20).Alpha); // the tab at the top centre
        Assert.Equal(0, bitmap.GetPixel(width / 2, height / 2).Alpha); // the application stays visible
        Assert.Equal(0, bitmap.GetPixel(width / 2, 120).Alpha); // below the tab
    }

    [Fact]
    public void The_tab_text_is_shortened_to_fit()
    {
        using var font = new SKFont(SKTypeface.Default, 14);
        var shortened = OverlayRenderer.Ellipsize(new string('x', 500), font, 200);
        Assert.EndsWith("…", shortened);
        Assert.True(font.MeasureText(shortened) <= 200);
        Assert.Equal("short", OverlayRenderer.Ellipsize("short", font, 200));
    }
}
