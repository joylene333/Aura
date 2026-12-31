using FlowDesk.Agent.Tools;
using FlowDesk.Contracts;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using SkiaSharp;

namespace FlowDesk.Agent.Tests;

/// <summary>Some models give positions from 0 to 1000 whatever they are told: FlowDesk finds out, and then clicks in the right place.</summary>
public class PositionScaleTests
{
    private static ComputerUseTaskRequest Request => new()
    {
        TaskId = "scale-1", Instructions = "Press Save.",
        Llm = new LlmSettings { Provider = LlmProviders.OpenAICompatible, Model = "test-model", ApiKey = "", Endpoint = "http://model-server:11434/v1" },
    };

    private static ComputerUseOptions Options => new()
    {
        SettleDelay = TimeSpan.Zero, TypingDelay = TimeSpan.Zero, CheckPositionScale = true, VerifyCompletion = false,
        ModelRetryDelay = TimeSpan.Zero,
    };

    /// <summary>Gives each agent FlowDesk makes the next of the scripted models.</summary>
    private sealed class InTurn(params ScriptedChatClient[] models) : IAgentFactory
    {
        private int _next;
        public AIAgent Create(LlmSettings settings, ChatClientAgentOptions options) => models[_next++].AsAIAgent(options);
    }

    private static Func<ChatResponse> Click(int x, int y) => ScriptedChatClient.Call("click", new() { ["x"] = x, ["y"] = y });
    private static Func<ChatResponse> Done => ScriptedChatClient.Call("task_failed", new() { ["reason"] = "enough" });

    [Theory]
    [InlineData(1100, 560, false)] // exactly the button, in pixels
    [InlineData(1080, 575, false)]
    [InlineData(859, 778, true)]   // the same place from 0 to 1000
    [InlineData(850, 750, true)]
    [InlineData(500, 500, null)]
    [InlineData(0, 0, null)]
    public void The_answer_tells_the_scale(int x, int y, bool? thousand) =>
        Assert.Equal(thousand, PositionScale.Read(new ScreenPoint(x, y), PositionScale.Places[0]));

    [Fact]
    public void The_two_scales_are_told_apart_at_every_place()
    {
        foreach (var place in PositionScale.Places)
        {
            Assert.False(PositionScale.Read(place, place));
            Assert.True(PositionScale.Read(new ScreenPoint(place.X * 1000 / 1280, place.Y * 1000 / 720), place));
            using var picture = SKBitmap.Decode(PositionScale.Draw(place));
            Assert.Equal((1280, 720), (picture.Width, picture.Height));
            Assert.True(picture.GetPixel(place.X - 60, place.Y).Blue > 150); // the button is there
            Assert.True(picture.GetPixel(place.X - 60, place.Y).Red < 100);
        }
        Assert.Null(PositionScale.Read(null, PositionScale.Places[0]));
    }

    [Fact]
    public async Task A_model_on_the_0_to_1000_scale_clicks_in_the_right_place_and_is_asked_once()
    {
        var check = new ScriptedChatClient(Click(858, 777));
        var first = new ScriptedChatClient(Click(500, 250), Click(1000, 1000), Click(1001, 5), Done);
        var second = new ScriptedChatClient(Click(250, 500), Done);
        var computer = new FakeComputer(2560, 1600);
        var agent = new ComputerUseAgent(computer, new InTurn(check, first, second), new FakeLauncher(), Options);

        await agent.RunAsync(Request);
        await agent.RunAsync(Request);

        Assert.Equal(["click Left 1280,400 x1", "click Left 2559,1599 x1", "click Left 640,800 x1"], computer.Actions.Where(a => a.StartsWith("click")));
        Assert.Single(check.Requests);
        var results = first.Requests.SelectMany(r => r).SelectMany(m => m.Contents.OfType<FunctionResultContent>()).Select(r => $"{r.Result}");
        Assert.Contains(results, r => r.Contains("(1001, 5) is outside the screenshot (0 to 1000)"));
    }

    [Fact]
    public async Task A_model_that_answers_in_pixels_works_as_before()
    {
        var model = new ScriptedChatClient(Click(500, 250), Done);
        var computer = new FakeComputer(2560, 1600);
        await new ComputerUseAgent(computer, new InTurn(new ScriptedChatClient(Click(1098, 561)), model), new FakeLauncher(), Options).RunAsync(Request);
        Assert.Equal(["click Left 1000,500 x1"], computer.Actions.Where(a => a.StartsWith("click")));
    }

    [Fact]
    public async Task A_check_that_fails_holds_nothing_up_and_is_made_again()
    {
        var model = new ScriptedChatClient(Click(500, 250), Done);
        var next = new ScriptedChatClient(Click(500, 250), Done);
        var computer = new FakeComputer(2560, 1600);
        var agent = new ComputerUseAgent(computer, new InTurn(
            new ScriptedChatClient(() => throw new InvalidOperationException("no pictures")), model, new ScriptedChatClient(Click(858, 777)), next),
            new FakeLauncher(), Options);
        await agent.RunAsync(Request);
        await agent.RunAsync(Request);
        Assert.Equal(["click Left 1000,500 x1", "click Left 1280,400 x1"], computer.Actions.Where(a => a.StartsWith("click")));
    }

    [Fact]
    public async Task An_unclear_answer_is_asked_again_with_the_button_elsewhere()
    {
        var check = new ScriptedChatClient(Click(20, 20));
        var again = new ScriptedChatClient(Click(750, 847));
        var model = new ScriptedChatClient(Click(500, 250), Done);
        var computer = new FakeComputer(2560, 1600);
        await new ComputerUseAgent(computer, new InTurn(check, again, model), new FakeLauncher(), Options).RunAsync(Request);
        Assert.Equal(["click Left 1280,400 x1"], computer.Actions.Where(a => a.StartsWith("click")));
    }

    [Theory]
    [InlineData(false), InlineData(true)]
    public void Every_text_the_model_reads_speaks_of_its_own_scale(bool thousand)
    {
        var scaler = new ScreenScaler(new ScreenSize(2560, 1600), 1280, 800, thousand: thousand);
        var tools = new ComputerTools(new FakeComputer(), scaler, new FakeLauncher(), new ComputerUseOptions(), (_, _) => { }, ui: new FakeUiAutomation());
        var texts = string.Join("\n", tools.Create().OfType<AIFunction>().Select(t => t.Description + t.JsonSchema.GetRawText()));
        var control = FakeUiAutomation.Control(1, "Edit", "Name", new ScreenRect(1280, 800, 40, 20), UiControlAbilities.SetValue, value: "");
        texts += UiControlList.Format(new UiSnapshot("Form", 1, [control], false), scaler);
        texts += scaler.Wording(ScreenMarks.GridNote);
        Assert.Equal(thousand, !texts.Contains("screenshot pixels"));
        Assert.Equal(thousand, texts.Contains(PositionScale.ThousandUnit));
        Assert.Contains(thousand ? "at (508, 506)" : "at (650, 405)", texts);
    }

    [Fact]
    public void Boxes_and_lines_are_drawn_where_the_controls_are()
    {
        var scaler = new ScreenScaler(new ScreenSize(2560, 1600), 1280, 800, thousand: true);
        var black = new RawScreenshot(new ScreenSize(2560, 1600), new byte[2560 * 1600 * 4]);
        var control = FakeUiAutomation.Control(1, "Edit", "Name", new ScreenRect(200, 100, 400, 40), UiControlAbilities.SetValue, value: "");
        static bool Marked(SKBitmap b, int x, int y) => b.GetPixel(x, y) is var p && p.Red + p.Green + p.Blue > 60;

        using var boxed = SKBitmap.Decode(ComputerUseAgent.ModelImage(black, scaler, ScreenMarkModes.Controls, new UiSnapshot("Form", 1, [control], false)).Image.Data.ToArray());
        Assert.Equal((1280, 800), (boxed.Width, boxed.Height));
        Assert.True(Marked(boxed, 100, 62));
        Assert.True(Marked(boxed, 299, 62));

        using var grid = SKBitmap.Decode(ComputerUseAgent.ModelImage(black, scaler, ScreenMarkModes.Grid, null).Image.Data.ToArray());
        Assert.True(Marked(grid, 129, 300)); // 100 of 1000 across
        Assert.True(Marked(grid, 300, 81));  // 100 of 1000 down
        Assert.False(Marked(grid, 101, 300));
    }
}
