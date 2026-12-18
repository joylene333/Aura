using FlowDesk.Contracts;
using Microsoft.Extensions.AI;
using SkiaSharp;

namespace FlowDesk.Agent.Tests;

/// <summary>A focus reader that reports what the test sets, as UI Automation, the Accessibility API or AT-SPI would.</summary>
internal sealed class FakeFocusReader : IFocusReader
{
    public Func<FocusedControl?> Next { get; set; } = () => null;
    public int Reads { get; private set; }

    public FocusedControl? Read(TimeSpan timeout)
    {
        Reads++;
        return Next();
    }
}

/// <summary>
/// The keyboard focus read back after each step, and the zoom tool: the same on Windows, a Mac and Linux, in each
/// one's wording.
/// </summary>
public class FocusAndZoomTests
{
    public static TheoryData<DesktopPlatform> Platforms => [DesktopPlatform.Windows, DesktopPlatform.MacOS, DesktopPlatform.Linux];

    private const int OtherProcess = 4242;
    private static readonly ScreenScaler Scaler = new(new ScreenSize(2560, 1600), 1280, 800);

    private static LlmSettings Llm => new() { Provider = LlmProviders.OpenAICompatible, Model = "test-model", ApiKey = "" };

    private static FocusedControl Cell(string value = "00123") =>
        new(OtherProcess, "item", "B3", value, Row: 2, Column: 1, Bounds: new ScreenRect(200, 300, 160, 40));

    // ---- the focus line ---------------------------------------------------------------------------

    [Theory]
    [InlineData(DesktopPlatform.Windows, "Keyboard focus (from Windows, not the screenshot): ")]
    [InlineData(DesktopPlatform.MacOS, "Keyboard focus (from macOS, not the screenshot): ")]
    [InlineData(DesktopPlatform.Linux, "Keyboard focus (from the desktop, not the screenshot): ")]
    public void A_cell_is_described_with_its_address_row_column_value_and_place(DesktopPlatform platform, string heading)
    {
        var line = FocusDescription.Format(Cell(), Scaler, platform);
        Assert.Equal(heading + "item \"B3\" (row 3, column 2, B in a spreadsheet), value \"00123\", at (140, 160)", line);
        Assert.StartsWith(FocusDescription.Prefix, line);
    }

    [Fact]
    public void A_password_field_never_shows_its_value()
    {
        var line = FocusDescription.Format(new FocusedControl(OtherProcess, "edit", "Password", "secret!", IsPassword: true), Scaler, DesktopPlatform.Windows);
        Assert.DoesNotContain("secret", line);
        Assert.Contains("edit \"Password\", a password field (its value is not read)", line);
    }

    [Fact]
    public void Values_are_shown_on_one_line_and_cut_short()
    {
        var line = FocusDescription.Format(new FocusedControl(OtherProcess, "document", "", "first\nsecond\u0007" + new string('x', 500)), Scaler, DesktopPlatform.Windows);
        Assert.DoesNotContain("\n", line);
        Assert.False(line.Contains('\u0007'), "A control character was left in.");
        Assert.Contains("value \"first ⏎ second ", line);
        Assert.EndsWith("…\"", line);
        Assert.True(line.Length < 300, line);
    }

    [Fact]
    public void Empty_and_unread_values_and_far_columns_are_described_plainly()
    {
        Assert.EndsWith("text \"Name\", empty", FocusDescription.Format(new FocusedControl(1, "text", "Name", ""), Scaler, DesktopPlatform.Linux));
        Assert.EndsWith("button \"Save\"", FocusDescription.Format(new FocusedControl(1, "button", "Save", null), Scaler, DesktopPlatform.Linux));
        Assert.EndsWith("control", FocusDescription.Format(new FocusedControl(1, "", "", null), Scaler, DesktopPlatform.Linux));
        Assert.Contains("(row 1, column 28, AB in a spreadsheet)",
            FocusDescription.Format(new FocusedControl(1, "cell", "", null, Row: 0, Column: 27), Scaler, DesktopPlatform.Linux));
        Assert.Contains("(row 1, column 16384, XFD in a spreadsheet)",
            FocusDescription.Format(new FocusedControl(1, "cell", "", null, Row: 0, Column: 16383), Scaler, DesktopPlatform.Linux));
        // Off the primary monitor: no position.
        Assert.DoesNotContain(" at (", FocusDescription.Format(Cell() with { Bounds = new ScreenRect(3000, 10, 50, 20) }, Scaler, DesktopPlatform.Linux));
    }

    [Theory]
    [MemberData(nameof(Platforms))]
    public async Task Each_screenshot_comes_with_the_focus_and_older_ones_are_removed(DesktopPlatform platform)
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("type_text", new() { ["text"] = "00123" }),
            ScriptedChatClient.Call("press_keys", new() { ["keys"] = "enter" }),
            ScriptedChatClient.Call("task_failed", new() { ["reason"] = "stop" }));
        var focus = new FakeFocusReader { Next = () => Cell() };
        var factory = new FakeAgentFactory(model);
        var agent = new ComputerUseAgent(new FakeComputer(), factory, new NoAppsLauncher(), Options(platform), focusReader: focus);

        await agent.RunAsync(new ComputerUseTaskRequest { TaskId = "focus", Instructions = "Put 00123 in B3.", Llm = Llm });

        var texts = model.Requests[^1].SelectMany(m => m.Contents.OfType<TextContent>()).Select(t => t.Text).ToList();
        var lines = texts.Where(t => t.StartsWith(FocusDescription.Prefix)).ToList();
        Assert.Single(lines); // only the newest
        Assert.Contains("item \"B3\" (row 3, column 2, B in a spreadsheet), value \"00123\"", lines[0]);
        Assert.Equal(2, texts.Count(t => t == "[Earlier keyboard focus removed.]"));

        // The model is told what the line is and how to use it, in this platform's words.
        var prompt = factory.Options!.ChatOptions!.Instructions!;
        Assert.Contains("FlowDesk also reports the control that has the keyboard focus", prompt);
        Assert.Contains(PlatformText.For(platform, "(from Windows, not the screenshot)"), prompt);
        Assert.Contains(platform switch { DesktopPlatform.MacOS => "(from macOS,", DesktopPlatform.Linux => "(from the desktop,", _ => "(from Windows," }, prompt);
        Assert.Contains("The keyboard focus line names the current cell", prompt);
    }

    [Fact]
    public async Task Nothing_is_said_about_the_focus_without_a_reader_or_when_it_is_in_FlowDesk_or_unreadable()
    {
        foreach (var next in new Func<FocusedControl?>[]
                 {
                     () => null,
                     () => Cell() with { ProcessId = Environment.ProcessId },
                     () => throw new InvalidOperationException("the application did not answer"),
                 })
        {
            var model = new ScriptedChatClient(ScriptedChatClient.Call("task_failed", new() { ["reason"] = "stop" }));
            var focus = new FakeFocusReader { Next = next };
            var agent = new ComputerUseAgent(new FakeComputer(), new FakeAgentFactory(model), new NoAppsLauncher(), Options(DesktopPlatform.Windows),
                focusReader: focus);
            var result = await agent.RunAsync(new ComputerUseTaskRequest { TaskId = "none", Instructions = "x", Llm = Llm });

            Assert.Equal(TaskOutcome.Failed, result.Outcome);
            Assert.Equal(1, focus.Reads);
            Assert.DoesNotContain(model.Requests[0].SelectMany(m => m.Contents.OfType<TextContent>()), t => t.Text.StartsWith(FocusDescription.Prefix));
        }

        // Without a reader, or with read-back turned off, the prompt does not mention it.
        var plain = new FakeAgentFactory(new ScriptedChatClient(ScriptedChatClient.Call("task_failed", new() { ["reason"] = "stop" })));
        await new ComputerUseAgent(new FakeComputer(), plain, new NoAppsLauncher(), Options(DesktopPlatform.Windows))
            .RunAsync(new ComputerUseTaskRequest { TaskId = "plain", Instructions = "x", Llm = Llm });
        Assert.DoesNotContain("keyboard focus", plain.Options!.ChatOptions!.Instructions!);

        var off = new FakeFocusReader { Next = () => Cell() };
        var offOptions = Options(DesktopPlatform.Windows);
        offOptions.ReadFocus = false;
        var offFactory = new FakeAgentFactory(new ScriptedChatClient(ScriptedChatClient.Call("task_failed", new() { ["reason"] = "stop" })));
        await new ComputerUseAgent(new FakeComputer(), offFactory, new NoAppsLauncher(), offOptions, focusReader: off)
            .RunAsync(new ComputerUseTaskRequest { TaskId = "off", Instructions = "x", Llm = Llm });
        Assert.Equal(0, off.Reads);
        Assert.DoesNotContain("keyboard focus", offFactory.Options!.ChatOptions!.Instructions!);
    }

    [Theory]
    [MemberData(nameof(Platforms))]
    public async Task The_completion_check_reads_the_focus_too(DesktopPlatform platform)
    {
        var model = new ScriptedChatClient(ScriptedChatClient.Call("task_complete", new() { ["summary"] = "Typed 00123 into B3." }));
        var checker = new ScriptedChatClient(ScriptedChatClient.Say("CONFIRMED"));
        var factory = new FakeAgentFactory(model, checker);
        var focus = new FakeFocusReader { Next = () => Cell() };
        var agent = new ComputerUseAgent(new FakeComputer(), factory, new NoAppsLauncher(), Options(platform, verify: true), focusReader: focus);

        var result = await agent.RunAsync(new ComputerUseTaskRequest { TaskId = "check", Instructions = "Put 00123 in B3.", Llm = Llm });

        Assert.Equal(TaskOutcome.Succeeded, result.Outcome);
        var instructions = factory.CheckerOptions!.ChatOptions!.Instructions!;
        Assert.Contains("FlowDesk may also say which control has the keyboard focus now", instructions);
        Assert.Contains(PlatformText.For(platform, "(from Windows, not the screenshot)"), instructions);
        if (platform != DesktopPlatform.Windows) Assert.DoesNotContain("from Windows", instructions);
        var sent = checker.Requests[0].SelectMany(m => m.Contents).ToList();
        var focusText = sent.FindIndex(c => c is TextContent t && t.Text.Contains(FocusDescription.Prefix) && t.Text.Contains("value \"00123\""));
        var report = sent.FindIndex(c => c is TextContent t && t.Text.Contains("The agent reports:"));
        Assert.True(focusText >= 0 && focusText < report, "The focus is given with what FlowDesk sees, before the agent's own account.");
    }

    // ---- zoom -------------------------------------------------------------------------------------

    [Fact]
    public void Crop_takes_the_exact_pixels_and_clips_to_the_screen()
    {
        // A 4x3 screen where each pixel's blue value is its index.
        var pixels = new byte[4 * 3 * 4];
        for (var i = 0; i < 12; i++) pixels[i * 4] = (byte)i;
        var shot = new RawScreenshot(new ScreenSize(4, 3), pixels);

        var part = ImageEncoder.Crop(shot, new ScreenRect(1, 1, 2, 2));
        Assert.Equal(new ScreenSize(2, 2), part.Size);
        Assert.Equal([5, 6, 9, 10], Enumerable.Range(0, 4).Select(i => (int)part.Bgra[i * 4]));

        Assert.Equal(new ScreenSize(1, 1), ImageEncoder.Crop(shot, new ScreenRect(3, 2, 10, 10)).Size); // clipped
        Assert.Equal(new ScreenSize(1, 1), ImageEncoder.Crop(shot, new ScreenRect(9, 9, 2, 2)).Size);   // outside
    }

    [Fact]
    public void Screenshot_areas_map_to_physical_pixels_within_the_screen()
    {
        Assert.Equal(new ScreenRect(200, 100, 100, 60), Scaler.ToPhysical(100, 50, 50, 30));
        Assert.Equal(new ScreenRect(2500, 1500, 60, 100), Scaler.ToPhysical(1250, 750, 100, 100)); // clipped
        Assert.Null(Scaler.ToPhysical(1300, 10, 20, 20));
    }

    [Theory]
    [MemberData(nameof(Platforms))]
    public async Task Zoom_shows_a_sharp_close_up_with_the_next_screenshot_without_acting(DesktopPlatform platform)
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("zoom", new() { ["x"] = 100, ["y"] = 50, ["width"] = 80, ["height"] = 20 }),
            ScriptedChatClient.Call("task_failed", new() { ["reason"] = "stop" }));
        var computer = new FakeComputer();
        var agent = new ComputerUseAgent(computer, new FakeAgentFactory(model), new NoAppsLauncher(), Options(platform));

        var result = await agent.RunAsync(new ComputerUseTaskRequest { TaskId = "zoom", Instructions = "Read the small number.", Llm = Llm });

        Assert.Equal(TaskOutcome.Failed, result.Outcome);
        Assert.Empty(computer.Actions);

        var after = model.Requests[1][^1].Contents;
        var caption = after.OfType<TextContent>().Single(t => t.Text.StartsWith("Close-up of"));
        Assert.Equal("Close-up of the area at (100, 50), 80x20 screenshot pixels, enlarged about 8 times. Positions in the close-up " +
                     "are not screenshot coordinates: aim clicks with the screenshot.", caption.Text);
        var images = after.OfType<DataContent>().ToList();
        Assert.Equal(2, images.Count); // the screenshot, then the close-up
        using var closeUp = SKBitmap.Decode(images[1].Data.ToArray());
        // 160x40 physical pixels, enlarged four times: four times the detail of the screenshot, twice over.
        Assert.Equal(640, closeUp.Width);
        Assert.Equal(160, closeUp.Height);
        Assert.True(after.ToList().IndexOf(caption) < after.ToList().IndexOf(images[1]), "The caption comes before the close-up.");

        // The close-up goes with one screenshot only.
        Assert.DoesNotContain(model.Requests.Skip(2).SelectMany(r => r[^1].Contents.OfType<TextContent>()), t => t.Text.StartsWith("Close-up of"));
    }

    [Theory]
    [InlineData(10, 10, 4, 40, "too small")]
    [InlineData(10, 10, 40, 4, "too small")]
    [InlineData(1300, 10, 40, 40, "outside the screenshot")]
    [InlineData(-5, 10, 40, 40, "outside the screenshot")]
    public async Task Zoom_refuses_areas_too_small_or_off_the_screen(int x, int y, int width, int height, string reason)
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("zoom", new() { ["x"] = x, ["y"] = y, ["width"] = width, ["height"] = height }),
            ScriptedChatClient.Call("task_failed", new() { ["reason"] = "stop" }));
        var agent = new ComputerUseAgent(new FakeComputer(), new FakeAgentFactory(model), new NoAppsLauncher(), Options(DesktopPlatform.Windows));

        await agent.RunAsync(new ComputerUseTaskRequest { TaskId = "zoom", Instructions = "x", Llm = Llm });

        var answer = model.Requests[1].SelectMany(m => m.Contents.OfType<FunctionResultContent>()).Single();
        Assert.Contains(reason, answer.Result?.ToString());
        Assert.Contains("Nothing was shown", answer.Result?.ToString());
    }

    [Theory]
    [MemberData(nameof(Platforms))]
    public void The_model_is_told_to_zoom_rather_than_guess_on_every_platform(DesktopPlatform platform)
    {
        var prompt = SystemPrompt.Build(new ScreenSize(1280, 800), new ApplicationCatalog(new FakeLauncher()), platform: platform);
        Assert.Contains("use zoom on that area\n  for a close-up. Never guess at a value you cannot read.", prompt);
        Assert.DoesNotContain("keyboard focus", prompt);
    }

    private static ComputerUseOptions Options(DesktopPlatform platform, bool verify = false) => new()
    {
        Platform = platform,
        SettleDelay = TimeSpan.Zero,
        TypingDelay = TimeSpan.Zero,
        VerifyCompletion = verify,
        KeepRecentScreenshots = 10,
    };
}
