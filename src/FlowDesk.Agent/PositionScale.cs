using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using FlowDesk.Contracts;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace FlowDesk.Agent;

/// <summary>
/// How a model gives positions. Most answer in the screenshot's pixels, as they are told. Several answer on a scale from
/// 0 to 1000 whatever they are told, because they were trained that way: read as pixels, every click would land in the
/// wrong place. So each model is shown one small picture with a button in a known place and asked to click it; where it
/// says the button is tells the scale. The answer is kept for as long as FlowDesk runs.
/// </summary>
internal sealed class PositionScale
{
    public const string PixelUnit = "screenshot pixels";
    public const string ThousandUnit = "steps of the 0 to 1000 scale";

    /// <summary>The picture's size, like a screenshot's: a model may treat a small one differently.</summary>
    internal static readonly ScreenSize Picture = new(1280, 720);

    /// <summary>Where the button's centre is, in turn: places where the two scales are far apart.</summary>
    internal static readonly ScreenPoint[] Places = [new(1100, 560), new(960, 610)];

    private static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(2);

    private const string Instructions = """
        You operate a computer. You receive a screenshot of its screen, 1280x720 pixels. All coordinates you send are in
        that pixel space, with (0, 0) at the top-left. Act through the tools.
        """;

    private readonly ConcurrentDictionary<string, bool> _known = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether the model gives positions from 0 to 1000. A model that cannot be asked, or whose answer fits neither, is
    /// taken to answer in pixels, as it is told; a check that failed is made again with the next task.
    /// </summary>
    public async Task<(bool Thousand, UsageDetails? Usage)> OfAsync(IAgentFactory agents, LlmSettings llm, ILogger logger, CancellationToken ct)
    {
        var key = $"{llm.Provider}\n{llm.Endpoint}\n{llm.Model}";
        if (_known.TryGetValue(key, out var known)) return (known, null);

        var timer = Stopwatch.StartNew();
        var usage = new UsageDetails();
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(MaxWait);
            foreach (var place in Places)
            {
                var said = await AskAsync(agents, llm, place, usage, limit.Token);
                logger.LogDebug("Position check: the button is at ({X}, {Y}), the model said {Said}", place.X, place.Y, said);
                if (Read(said, place) is not { } thousand) continue;
                _known[key] = thousand;
                logger.LogInformation("The model gives positions {Scale} (found in {Seconds:0.0}s)",
                    thousand ? "on a scale from 0 to 1000" : "in screenshot pixels", timer.Elapsed.TotalSeconds);
                return (thousand, usage);
            }
            _known[key] = false;
            logger.LogWarning("The model's positions fit no known scale: it may click in the wrong places. Taking them as screenshot pixels");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Could not find out how the model gives positions ({Reason}); taking them as screenshot pixels", ex.Message);
        }
        return (false, usage);
    }

    /// <summary>True for the 0 to 1000 scale, false for pixels, null when the answer is near neither.</summary>
    internal static bool? Read(ScreenPoint? said, ScreenPoint place)
    {
        if (said is not { } p) return null;
        bool Near(double x, double y) =>
            Math.Abs(p.X * x - place.X) <= Picture.Width * 0.06 && Math.Abs(p.Y * y - place.Y) <= Picture.Height * 0.08;
        var pixels = Near(1, 1);
        var thousand = Near(Picture.Width / 1000.0, Picture.Height / 1000.0);
        return pixels == thousand ? null : thousand;
    }

    private static async Task<ScreenPoint?> AskAsync(IAgentFactory agents, LlmSettings llm, ScreenPoint place, UsageDetails usage, CancellationToken ct)
    {
        var button = new Button();
        var agent = agents.Create(llm, new ChatClientAgentOptions
        {
            Name = "FlowDeskPositions",
            ChatOptions = new ChatOptions
            {
                Instructions = Instructions,
                Tools = [AIFunctionFactory.Create(button.Click, "click", "Clicks at a position on the screen.")],
                AllowMultipleToolCalls = false,
                ToolMode = ChatToolMode.Auto,
                MaxOutputTokens = 1_000,
            },
        });
        using var labelled = ModelCallLabel.Use("position check");
        var response = await agent.RunAsync([new ChatMessage(ChatRole.User,
            [new TextContent("Click the button \"Continue\"."), new DataContent(Draw(place), "image/png")])], session: null, options: null, ct);
        if (response.Usage is { } used) usage.Add(used);
        return button.Said;
    }

    /// <summary>The tool the model is given. Its parameter names reach the model, so they are kept.</summary>
    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    internal sealed class Button
    {
        public ScreenPoint? Said { get; private set; }

        public string Click([Description("X coordinate in screenshot pixels.")] int x, [Description("Y coordinate in screenshot pixels.")] int y)
        {
            Said ??= new ScreenPoint(x, y);
            if (FunctionInvokingChatClient.CurrentContext is { } context) context.Terminate = true;
            return "Clicked.";
        }
    }

    /// <summary>A plain window with one button, centred at the place.</summary>
    internal static byte[] Draw(ScreenPoint place)
    {
        using var surface = SKSurface.Create(new SKImageInfo(Picture.Width, Picture.Height));
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.White);
        using var font = new SKFont(SKTypeface.Default, 18) { Edging = SKFontEdging.Antialias };
        using var dark = new SKPaint { Color = new SKColor(0x22, 0x22, 0x22), IsAntialias = true };
        using var blue = new SKPaint { Color = new SKColor(0x1A, 0x56, 0xD6), IsAntialias = true };
        using var white = new SKPaint { Color = SKColors.White, IsAntialias = true };
        canvas.DrawText("Welcome", 60, 80, font, dark);
        canvas.DrawText("Press the button to go on.", 60, 120, font, dark);
        canvas.DrawRoundRect(place.X - 70, place.Y - 22, 140, 44, 6, 6, blue);
        canvas.DrawText("Continue", place.X - font.MeasureText("Continue") / 2, place.Y + 6, font, white);
        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }
}
