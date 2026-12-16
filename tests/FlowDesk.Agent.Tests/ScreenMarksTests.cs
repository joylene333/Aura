using FlowDesk.Contracts;
using Microsoft.Extensions.AI;
using SkiaSharp;

namespace FlowDesk.Agent.Tests;

/// <summary>
/// Marks on the model's copy of the screenshot: a numbered box on each listed control by default, a coordinate grid
/// where there is no control list in grid mode. People's screenshots are never marked.
/// </summary>
public class ScreenMarksTests
{
    public static TheoryData<DesktopPlatform> Platforms => [DesktopPlatform.Windows, DesktopPlatform.MacOS, DesktopPlatform.Linux];

    // A black 2560x1600 screen, which the model sees at 1280x800.
    private static readonly ScreenScaler Scaler = new(new ScreenSize(2560, 1600), 1280, 800);
    private static RawScreenshot Black() => new(new ScreenSize(2560, 1600), new byte[2560 * 1600 * 4]);

    private static UiSnapshot Snapshot(params UiControl[] controls) => new("Form", 42, controls, Truncated: false);

    private static UiControl Field(int id, ScreenRect bounds) =>
        FakeUiAutomation.Control(id, "Edit", $"Field {id}", bounds, UiControlAbilities.SetValue, value: "");

    private static bool IsMarked(SKBitmap image, int x, int y)
    {
        var pixel = image.GetPixel(x, y);
        return pixel.Red + pixel.Green + pixel.Blue > 60;
    }

    private static SKBitmap Decode(DataContent image) => SKBitmap.Decode(image.Data.ToArray());

    [Fact]
    public void Each_listed_control_gets_a_numbered_box_by_default()
    {
        // Control 1 is at (100, 50), 200x20 in screenshot pixels.
        var (image, note) = ComputerUseAgent.ModelImage(Black(), Scaler, ScreenMarkModes.Controls, Snapshot(Field(1, new ScreenRect(200, 100, 400, 40))));

        using var bitmap = Decode(image);
        Assert.True(IsMarked(bitmap, 100, 62));   // its left edge
        Assert.True(IsMarked(bitmap, 299, 62));   // its right edge
        Assert.True(IsMarked(bitmap, 102, 44));   // the number's tag just above its top-left corner
        Assert.False(IsMarked(bitmap, 102, 55));  // which leaves the control's own corner visible
        Assert.False(IsMarked(bitmap, 250, 62));  // inside: the control itself stays visible
        Assert.False(IsMarked(bitmap, 100, 300)); // no grid
        Assert.Equal(ScreenMarks.BoxesNote, note);
    }

    [Fact]
    public void Nothing_is_drawn_when_marks_are_off_or_there_is_nothing_to_mark()
    {
        var controls = Snapshot(Field(1, new ScreenRect(200, 100, 400, 40)));
        foreach (var (marks, snapshot) in new[] { (ScreenMarkModes.Off, controls), (ScreenMarkModes.Controls, null), (ScreenMarkModes.Off, null) })
        {
            var (image, note) = ComputerUseAgent.ModelImage(Black(), Scaler, marks, snapshot);
            using var bitmap = Decode(image);
            Assert.False(IsMarked(bitmap, 100, 62));
            Assert.False(IsMarked(bitmap, 100, 300));
            Assert.Null(note);
        }
    }

    [Fact]
    public void Grid_mode_draws_a_labelled_grid_where_there_is_no_control_list()
    {
        var (image, note) = ComputerUseAgent.ModelImage(Black(), Scaler, ScreenMarkModes.Grid, null);

        // Each line is a dark line with a light one beside it, so it shows on dark and light screens alike.
        using var bitmap = Decode(image);
        Assert.True(IsMarked(bitmap, 101, 300));  // the line at x = 100, on a dark screen
        Assert.True(IsMarked(bitmap, 640, 401));  // the line at y = 400
        Assert.False(IsMarked(bitmap, 150, 350)); // between lines
        Assert.True(IsMarked(bitmap, 103, 3));    // the "100" label along the top edge
        Assert.Equal(ScreenMarks.GridNote, note);

        var white = new RawScreenshot(new ScreenSize(2560, 1600), Enumerable.Repeat((byte)255, 2560 * 1600 * 4).ToArray());
        var (onWhite, _) = ComputerUseAgent.ModelImage(white, Scaler, ScreenMarkModes.Grid, null);
        using var whiteBitmap = Decode(onWhite);
        Assert.True(whiteBitmap.GetPixel(100, 300).Red < 230); // the dark line, on a light screen
        Assert.Equal(255, whiteBitmap.GetPixel(150, 350).Red);

        // With a control list, the boxes are enough.
        var (boxed, boxedNote) = ComputerUseAgent.ModelImage(Black(), Scaler, ScreenMarkModes.Grid, Snapshot(Field(1, new ScreenRect(200, 100, 400, 40))));
        using var boxedBitmap = Decode(boxed);
        Assert.False(IsMarked(boxedBitmap, 100, 300));
        Assert.Equal(ScreenMarks.BoxesNote, boxedNote);
    }

    [Fact]
    public void Off_screen_tiny_and_huge_controls_get_no_box_and_at_most_sixty_do()
    {
        var boxes = ScreenMarks.Boxes(Snapshot(
            Field(1, new ScreenRect(200, 100, 400, 40)),
            Field(2, new ScreenRect(5000, 100, 400, 40)),   // off the screen
            Field(3, new ScreenRect(300, 300, 4, 4)),       // 2x2 screenshot pixels
            Field(4, new ScreenRect(0, 0, 2560, 1500)),     // the whole window's pane
            Field(5, new ScreenRect(2400, 1500, 400, 400))), // partly off the screen: clipped
            Scaler);
        Assert.Equal([1, 5], boxes.Select(b => b.Id));
        Assert.Equal(new ScreenRect(100, 50, 200, 20), boxes[0].Box);
        Assert.Equal(new ScreenRect(1200, 750, 80, 50), boxes[1].Box);

        var many = ScreenMarks.Boxes(Snapshot([.. Enumerable.Range(1, 80).Select(i => Field(i, new ScreenRect(20 * i, 20, 16, 16)))]), Scaler);
        Assert.Equal(ScreenMarks.MaxBoxes, many.Count);
    }

    /// <summary>Runs a zoom, then ends the task, with the given marks; returns the model's requests and the screenshots people saw.</summary>
    private static async Task<(ScriptedChatClient Model, List<string> Reported)> Run(DesktopPlatform platform, string? marks, params Func<ChatResponse>[] calls)
    {
        var model = new ScriptedChatClient([.. calls, ScriptedChatClient.Call("task_failed", new() { ["reason"] = "stop" })]);
        var options = new ComputerUseOptions { Platform = platform, SettleDelay = TimeSpan.Zero, ReportScreenshots = true };
        var agent = new ComputerUseAgent(new FakeComputer { StaticScreen = true }, new FakeAgentFactory(model), new NoAppsLauncher(), options,
            uiAutomation: new FakeUiAutomation());
        var reported = new List<string>();
        await agent.RunAsync(new ComputerUseTaskRequest
        {
            TaskId = "marks",
            Instructions = "Fill in the form.",
            Llm = new LlmSettings { Provider = LlmProviders.OpenAICompatible, Model = "test-model", ApiKey = "", ScreenMarks = marks },
        }, new SyncProgress(p => { if (p.Screenshot is { } s) reported.Add(s); }));
        return (model, reported);
    }

    private sealed class SyncProgress(Action<TaskProgress> report) : IProgress<TaskProgress>
    {
        public void Report(TaskProgress value) => report(value);
    }

    [Theory]
    [MemberData(nameof(Platforms))]
    public async Task The_model_sees_the_marks_and_people_see_the_plain_screen(DesktopPlatform platform)
    {
        var (model, reported) = await Run(platform, null);

        // FakeUiAutomation's "Customer name" field is control 1, at (100, 50) to (300, 70) in screenshot pixels.
        var first = model.Requests[0].SelectMany(m => m.Contents).ToList();
        using (var seen = Decode(first.OfType<DataContent>().First()))
            Assert.True(IsMarked(seen, 100, 62));
        Assert.Contains(first.OfType<TextContent>(), t => t.Text == ScreenMarks.BoxesNote);

        Assert.NotEmpty(reported);
        foreach (var jpeg in reported)
        {
            using var shown = SKBitmap.Decode(Convert.FromBase64String(jpeg));
            var x = 100 * shown.Width / 1280;
            Assert.False(IsMarked(shown, x, 62 * shown.Height / 800));
        }
    }

    private static (string Caption, SKBitmap Image) CloseUp(ScriptedChatClient model)
    {
        var contents = model.Requests[1].SelectMany(m => m.Contents).ToList();
        var caption = contents.OfType<TextContent>().First(t => t.Text.StartsWith("Close-up", StringComparison.Ordinal));
        var image = (DataContent)contents[contents.IndexOf(caption) + 1];
        return (caption.Text, Decode(image));
    }

    private static Func<ChatResponse> Zoom() =>
        ScriptedChatClient.Call("zoom", new() { ["x"] = 100, ["y"] = 100, ["width"] = 100, ["height"] = 60 });

    [Theory]
    [MemberData(nameof(Platforms))]
    public async Task In_grid_mode_close_ups_are_gridded_in_screenshot_coordinates(DesktopPlatform platform)
    {
        // The area (100, 100) to (200, 160) is shown 8 times larger, so lines every 10 screenshot pixels are 80 apart.
        var (gridded, _) = await Run(platform, ScreenMarkModes.Grid, Zoom());
        var (caption, image) = CloseUp(gridded);
        using (image)
        {
            Assert.Contains("FlowDesk drew lines every 10 screenshot pixels on it, labelled with their screenshot coordinates", caption);
            Assert.True(IsMarked(image, 80, 240));  // x = 110
            Assert.True(IsMarked(image, 400, 160)); // y = 120
            Assert.False(IsMarked(image, 40, 200));
        }

        var (plain, _) = await Run(platform, ScreenMarkModes.Controls, Zoom());
        var (plainCaption, plainImage) = CloseUp(plain);
        using (plainImage)
        {
            Assert.Contains("Positions in the close-up are not screenshot coordinates", plainCaption);
            Assert.False(IsMarked(plainImage, 80, 240));
        }
    }

    [Fact]
    public void Unknown_settings_mean_the_default()
    {
        Assert.Equal(ScreenMarkModes.Controls, ScreenMarkModes.Normalize(null));
        Assert.Equal(ScreenMarkModes.Controls, ScreenMarkModes.Normalize("sparkles"));
        Assert.Equal(ScreenMarkModes.Grid, ScreenMarkModes.Normalize(" GRID "));
        Assert.Equal(ScreenMarkModes.Off, ScreenMarkModes.Normalize("off"));
    }
}
