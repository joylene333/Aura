using FlowDesk.Agent.Tools;
using SkiaSharp;

namespace FlowDesk.Agent.Tests;

/// <summary>Runs only where the Tesseract program is installed (on Linux: sudo apt install tesseract-ocr).</summary>
public sealed class TesseractFactAttribute : FactAttribute
{
    public TesseractFactAttribute()
    {
        if (new TesseractEngine().Problem is not null) Skip = "Install Tesseract (sudo apt install tesseract-ocr) to run the real OCR tests.";
    }
}

/// <summary>Reading text from the screen: each engine's output turned into lines and words at screen positions.</summary>
public class ScreenTextTests
{
    /// <summary>A white screen with black text drawn at the given places.</summary>
    internal static RawScreenshot Screen(int width, int height, params (string Text, int X, int Y, float Size)[] texts)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque));
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.White);
            using var font = new SKFont(SKTypeface.Default, 1);
            using var paint = new SKPaint { Color = SKColors.Black, IsAntialias = true };
            foreach (var (text, x, y, size) in texts)
            {
                font.Size = size;
                canvas.DrawText(text, x, y + size, font, paint);
            }
        }
        return new RawScreenshot(new ScreenSize(width, height), bitmap.Bytes);
    }

    private sealed class FixedEngine(params TextLine[] lines) : ITextEngine
    {
        public string? Problem => null;
        public int MaxSide => 4000;
        public (int Width, int Height) Seen { get; private set; }
        public UnixFileMode? Mode { get; private set; }

        public Task<IReadOnlyList<TextLine>> RecognizeAsync(string pngPath, CancellationToken cancellationToken)
        {
            if (!OperatingSystem.IsWindows()) Mode = File.GetUnixFileMode(pngPath);
            using var codec = SKCodec.Create(pngPath);
            Seen = (codec.Info.Width, codec.Info.Height);
            return Task.FromResult<IReadOnlyList<TextLine>>(lines);
        }
    }

    [Fact]
    public void Tesseract_words_are_grouped_into_lines()
    {
        const string tsv = "level\tpage_num\tblock_num\tpar_num\tline_num\tword_num\tleft\ttop\twidth\theight\tconf\ttext\n" +
                           "1\t1\t0\t0\t0\t0\t0\t0\t800\t600\t-1\t\n" +
                           "4\t1\t1\t1\t1\t0\t10\t20\t200\t30\t-1\t\n" +
                           "5\t1\t1\t1\t1\t1\t10\t20\t90\t30\t95.5\tInvoice\n" +
                           "5\t1\t1\t1\t1\t2\t110\t22\t100\t28\t91\tnumber\n" +
                           "5\t1\t2\t1\t1\t1\t400\t300\t40\t30\t88\t2048\n" +
                           "5\t1\t2\t1\t1\t2\t450\t300\t40\t30\t-1\t \n";
        var lines = TesseractEngine.ParseTsv(tsv);
        Assert.Equal(2, lines.Count);
        Assert.Equal("Invoice number", lines[0].Text);
        Assert.Equal(new ScreenRect(10, 20, 200, 30), lines[0].Bounds);
        Assert.Equal(["Invoice", "number"], lines[0].Words.Select(w => w.Text));
        Assert.Equal("2048", lines[1].Text);
        Assert.Equal(new ScreenRect(400, 300, 40, 30), lines[1].Bounds);
    }

    [Fact]
    public void Vision_bounds_are_turned_from_bottom_left_fractions_into_pixels()
    {
        const string json = """[{"t":"Save changes","x":0.25,"y":0.5,"w":0.5,"h":0.1}]""";
        var line = Assert.Single(MacVisionEngine.Parse(json, 1000, 800));
        Assert.Equal("Save changes", line.Text);
        Assert.Equal(new ScreenRect(250, 320, 500, 80), line.Bounds);
        Assert.Equal(2, line.Words.Count);
        Assert.Equal("Save", line.Words[0].Text);
        Assert.Equal(250, line.Words[0].Bounds.Left);
        Assert.True(line.Words[1].Bounds.Left > line.Words[0].Bounds.Left + line.Words[0].Bounds.Width - 1);
        Assert.Empty(MacVisionEngine.Parse("", 10, 10));
    }

    [Fact]
    public void Windows_reply_gives_words_with_their_own_bounds_and_errors_are_raised()
    {
        const string reply = """{"lines":[{"t":"Total 42","w":[{"t":"Total","x":5,"y":6,"w":50,"h":12},{"t":"42","x":60,"y":6,"w":20,"h":12}]}]}""";
        var line = Assert.Single(WindowsOcrEngine.Parse(reply));
        Assert.Equal("Total 42", line.Text);
        Assert.Equal(new ScreenRect(5, 6, 75, 12), line.Bounds);
        Assert.Equal(new ScreenRect(60, 6, 20, 12), line.Words[1].Bounds);

        var error = Assert.Throws<InvalidOperationException>(() => WindowsOcrEngine.Parse("""{"error":"No OCR language"}"""));
        Assert.Contains("No OCR language", error.Message);
    }

    [Fact]
    public async Task Positions_come_back_in_screen_pixels_of_the_area_read()
    {
        // The engine sees the area at twice its size; its positions are halved and moved to the area's place.
        var engine = new FixedEngine(new TextLine("OK", new ScreenRect(20, 10, 40, 20), [new TextWord("OK", new ScreenRect(20, 10, 40, 20))]),
            new TextLine("  ", new ScreenRect(0, 0, 5, 5), []));
        var reader = new ScreenTextReader(engine);
        var lines = await reader.ReadAsync(Screen(800, 600), new ScreenRect(100, 200, 300, 100), CancellationToken.None);

        Assert.Equal((600, 200), engine.Seen);
        var line = Assert.Single(lines);
        Assert.Equal(new ScreenRect(110, 205, 20, 10), line.Bounds);
        Assert.Equal(new ScreenRect(110, 205, 20, 10), line.Words[0].Bounds);
    }

    [Fact]
    public async Task Large_pictures_are_made_smaller_for_the_engine()
    {
        var engine = new FixedEngine();
        await new ScreenTextReader(engine).ReadAsync(Screen(5000, 1000), null, CancellationToken.None);
        Assert.Equal((4000, 800), engine.Seen);
    }

    [Fact]
    public async Task Other_people_on_the_computer_cannot_read_the_picture_of_the_screen()
    {
        var engine = new FixedEngine();
        await new ScreenTextReader(engine).ReadAsync(Screen(800, 600), null, CancellationToken.None);
        Assert.Equal(OperatingSystem.IsWindows() ? null : UnixFileMode.UserRead | UnixFileMode.UserWrite, engine.Mode);

        var folder = Path.Combine(Path.GetTempPath(), $"flowdesk-test-{Guid.NewGuid():N}");
        PrivateFiles.CreateFolder(folder);
        try
        {
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(folder));
        }
        finally
        {
            Directory.Delete(folder);
        }
    }

    [Fact]
    public async Task A_missing_engine_says_what_to_install()
    {
        var reader = new ScreenTextReader(new TesseractEngine("flowdesk-no-such-program"));
        Assert.Contains("tesseract", reader.Problem, StringComparison.OrdinalIgnoreCase);
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ReadAsync(Screen(10, 10), null, CancellationToken.None));
    }

    [Fact]
    public void Words_share_out_a_line_by_length()
    {
        var words = ScreenTextReader.SplitWords("ab  cdef", new ScreenRect(0, 0, 80, 10));
        Assert.Equal(["ab", "cdef"], words.Select(w => w.Text));
        Assert.Equal(new ScreenRect(0, 0, 20, 10), words[0].Bounds);
        Assert.Equal(new ScreenRect(40, 0, 40, 10), words[1].Bounds);
    }

    [TesseractFact]
    public async Task Tesseract_reads_text_on_a_screen()
    {
        var shot = Screen(1280, 800, ("Customer name", 100, 100, 18), ("Submit order", 600, 400, 16), ("Score 2048", 900, 700, 20));
        var lines = await ScreenTextReader.For(DesktopPlatform.Linux).ReadAsync(shot, null, CancellationToken.None);

        var submit = Assert.Single(lines, l => l.Text.Contains("Submit", StringComparison.Ordinal));
        Assert.InRange(submit.Bounds.Center.X, 600, 720);
        Assert.InRange(submit.Bounds.Center.Y, 400, 425);
        Assert.Contains(lines, l => l.Text.Contains("Customer name", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Text.Contains("2048", StringComparison.Ordinal));
    }

    [TesseractFact]
    public async Task Tesseract_reads_only_the_area_asked_for()
    {
        var shot = Screen(1280, 800, ("Left side", 50, 50, 18), ("Right side", 800, 50, 18));
        var lines = await ScreenTextReader.For(DesktopPlatform.Linux).ReadAsync(shot, new ScreenRect(700, 0, 580, 200), CancellationToken.None);
        var line = Assert.Single(lines);
        Assert.Contains("Right", line.Text);
        Assert.InRange(line.Bounds.Left, 795, 810);
    }

    /// <summary>
    /// A light page with dark text, and a notice card in a corner with two small buttons, light labels on a black and
    /// on a blue pill, as many pages show.
    /// </summary>
    internal static RawScreenshot PageWithDarkButtons()
    {
        using var bitmap = new SKBitmap(new SKImageInfo(1600, 1000, SKColorType.Bgra8888, SKAlphaType.Opaque));
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.White);
            using var font = new SKFont(SKTypeface.Default, 16);
            using var dark = new SKPaint { Color = SKColors.Black, IsAntialias = true };
            using var light = new SKPaint { Color = SKColors.White, IsAntialias = true };
            canvas.DrawText("First Name", 200, 216, font, dark);
            canvas.DrawText("Last Name", 200, 266, font, dark);
            using var card = new SKPaint { Color = new SKColor(0xFA, 0xFA, 0xFA) };
            canvas.DrawRect(30, 800, 300, 190, card);
            font.Size = 13;
            canvas.DrawText("This site keeps a few settings", 55, 833, font, dark);
            canvas.DrawText("in your browser.", 55, 853, font, dark);
            using var black = new SKPaint { Color = SKColors.Black, IsAntialias = true };
            using var blue = new SKPaint { Color = new SKColor(0x1E, 0x3C, 0xC8), IsAntialias = true };
            canvas.DrawRoundRect(new SKRoundRect(new SKRect(55, 930, 140, 960), 15), black);
            canvas.DrawText("Got it", 76, 950, font, light);
            canvas.DrawRoundRect(new SKRoundRect(new SKRect(160, 930, 260, 960), 15), blue);
            canvas.DrawText("Settings", 180, 950, font, light);
        }
        return new RawScreenshot(new ScreenSize(1600, 1000), bitmap.Bytes);
    }

    [TesseractFact]
    public async Task Light_labels_on_small_dark_buttons_are_found_by_a_second_look()
    {
        var shot = PageWithDarkButtons();
        var reader = ScreenTextReader.For(DesktopPlatform.Linux);
        // The engine alone skips them, even with the whole picture turned around.
        var plain = await reader.ReadAsync(shot, null, CancellationToken.None);
        Assert.False(ScreenTextReader.Holds(plain, "Got it"));

        var lines = await reader.ReadLookingForAsync(shot, null, "Got it", CancellationToken.None);
        var got = Assert.Single(lines, l => l.Text.Contains("Got it", StringComparison.Ordinal));
        Assert.InRange(got.Bounds.Center.X, 60, 135);
        Assert.InRange(got.Bounds.Center.Y, 932, 958);
        var settings = Assert.Single(lines, l => l.Text.Contains("Settings", StringComparison.Ordinal));
        Assert.InRange(settings.Bounds.Center.X, 165, 255);
        Assert.Contains(lines, l => l.Text.Contains("First Name", StringComparison.Ordinal)); // the first look is kept

        // Only an area: positions are still on the screen.
        var area = await reader.ReadLookingForAsync(shot, new ScreenRect(0, 780, 400, 220), "Got it", CancellationToken.None);
        var inArea = Assert.Single(area, l => l.Text.Contains("Got it", StringComparison.Ordinal));
        Assert.InRange(inArea.Bounds.Center.X, 60, 135);
        Assert.InRange(inArea.Bounds.Center.Y, 932, 958);
    }

    [TesseractFact]
    public async Task Light_text_in_a_dark_window_is_read_with_the_colours_turned_around()
    {
        using var bitmap = new SKBitmap(new SKImageInfo(1200, 700, SKColorType.Bgra8888, SKAlphaType.Opaque));
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(new SKColor(0x1A, 0x1A, 0x1A));
            using var font = new SKFont(SKTypeface.Default, 18);
            using var light = new SKPaint { Color = new SKColor(0xDD, 0xDD, 0xDD), IsAntialias = true };
            canvas.DrawText("Monthly report", 80, 120, font, light);
            canvas.DrawText("Export as file", 80, 200, font, light);
        }
        var shot = new RawScreenshot(new ScreenSize(1200, 700), bitmap.Bytes);
        var lines = await ScreenTextReader.For(DesktopPlatform.Linux).ReadLookingForAsync(shot, null, "Export", CancellationToken.None);
        Assert.Contains(lines, l => l.Text.Contains("Export as file", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Tesseract_is_started_on_one_processor_core()
    {
        if (OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("OMP_THREAD_LIMIT") is { Length: > 0 }) return;
        var seen = await Programs.RunAsync("/bin/sh", ["-c", "echo $OMP_THREAD_LIMIT"], CancellationToken.None, TesseractEngine.OneThread);
        Assert.Equal("1", seen.Trim());
        var other = await Programs.RunAsync("/bin/sh", ["-c", "echo \"[$OMP_THREAD_LIMIT]\""], CancellationToken.None);
        Assert.Equal("[]", other.Trim()); // other programs are started as before
    }

    [Fact]
    public void A_second_look_line_is_kept_where_the_first_look_read_only_stray_marks()
    {
        static TextLine At(string text, int left, int top, int width, int height) =>
            new(text, new ScreenRect(left, top, width, height), []);
        var first = new[] { At("Name", 40, 100, 60, 14), At("ep =D", 49, 669, 158, 58), At("Options", 128, 690, 76, 20) };
        var second = new[] { At("Got it", 48, 690, 68, 24), At("OPTIONS", 130, 690, 72, 20), At("Help", 300, 690, 40, 20) };

        var merged = ScreenTextReader.Merge(first, second);

        Assert.Equal(["Name", "ep =D", "Got it", "Options", "Help"], merged.Select(l => l.Text));
        // "Got it" is kept although the stray marks are at its place; "OPTIONS" is not, as a first line there holds it.
    }

    [Fact]
    public async Task The_second_look_is_taken_only_when_the_first_misses()
    {
        var engine = new CountingEngine();
        var reader = new ScreenTextReader(engine);
        var shot = PageWithDarkButtons();

        var found = await reader.ReadLookingForAsync(shot, null, "First Name", CancellationToken.None);
        Assert.Equal(1, engine.Calls);
        Assert.Single(found);

        engine.Calls = 0;
        var missed = await reader.ReadLookingForAsync(shot, null, "Got it", CancellationToken.None);
        Assert.Equal(3, engine.Calls); // the dark shapes, then the whole picture turned around
        Assert.Single(missed); // the fake engine reads nothing new: nothing is made up
    }

    [Fact]
    public void Small_dark_shapes_with_labels_are_found_but_not_a_dark_window_or_plain_text()
    {
        var patches = DarkPatches.Find(PageWithDarkButtons());
        Assert.Equal(2, patches.Count);
        Assert.InRange(patches[0].Left, 52, 60);
        Assert.InRange(patches[1].Left, 156, 164);
        Assert.All(patches, p => Assert.InRange(p.Height, 24, 36));

        Assert.Empty(DarkPatches.Find(Screen(800, 600, ("Only dark text on light", 50, 50, 18))));
        var darkWindow = new RawScreenshot(new ScreenSize(400, 300), Enumerable.Repeat(new byte[] { 20, 20, 20, 255 }, 400 * 300).SelectMany(b => b).ToArray());
        Assert.Empty(DarkPatches.Find(darkWindow));
    }

    [Fact]
    public void Lines_found_on_the_combined_picture_go_back_to_their_shape_and_stray_marks_are_dropped()
    {
        var (picture, slots) = DarkPatches.Combine(PageWithDarkButtons())!.Value;
        Assert.Equal(2, slots.Count);
        Assert.True(picture.Size.Height >= slots.Sum(s => s.To.Height));
        var second = slots[1];
        var word = new TextWord("Settings", new ScreenRect(second.To.Left + 20, second.To.Top + 8, 60, 14));
        var stray = new TextWord("(", new ScreenRect(second.To.Left + 1, second.To.Top + 2, 4, 26));
        var placed = Assert.Single(DarkPatches.Place([new TextLine("( Settings", ScreenTextReader.Union([stray.Bounds, word.Bounds]), [stray, word])], slots));
        Assert.Equal("Settings", placed.Text);
        Assert.Equal(second.From.Left + 20, placed.Bounds.Left);
        Assert.Equal(second.From.Top + 8, placed.Bounds.Top);
    }

    [Fact]
    public void Turning_the_colours_around_keeps_the_alpha()
    {
        var shot = new RawScreenshot(new ScreenSize(1, 1), [10, 20, 30, 255]);
        Assert.Equal(new byte[] { 245, 235, 225, 255 }, ImageEncoder.Invert(shot).Bgra);
    }

    /// <summary>Reads the same one line from every picture, and counts the reads.</summary>
    private sealed class CountingEngine : ITextEngine
    {
        public int Calls { get; set; }
        public string? Problem => null;
        public int MaxSide => 4000;

        public Task<IReadOnlyList<TextLine>> RecognizeAsync(string pngPath, CancellationToken cancellationToken)
        {
            Calls++;
            var line = new TextLine("First Name", new ScreenRect(400, 400, 180, 30), [new TextWord("First", new ScreenRect(400, 400, 80, 30)),
                new TextWord("Name", new ScreenRect(490, 400, 90, 30))]);
            return Task.FromResult<IReadOnlyList<TextLine>>(Calls == 1 ? [line] : []);
        }
    }

    [Fact]
    public async Task PowerShell_that_a_policy_blocks_is_not_started_again_for_every_screenshot()
    {
        var starts = 0;
        using var engine = new WindowsOcrEngine
        {
            StartProcess = _ => { starts++; throw new System.ComponentModel.Win32Exception(5, "Access is denied"); },
        };
        for (var i = 0; i < 5; i++)
            await Assert.ThrowsAnyAsync<Exception>(() => engine.RecognizeAsync("screen.png", CancellationToken.None));

        Assert.Equal(WindowsOcrEngine.StartsBeforeGivingUp, starts);
        if (OperatingSystem.IsWindows()) Assert.Contains("could not start", engine.Problem);
    }
}

/// <summary>After a small change on the screen, only the changed parts have their text read again.</summary>
public class ScreenChangeTests
{
    private static RawScreenshot Blank(int width = 640, int height = 400)
    {
        var bgra = new byte[width * height * 4];
        Array.Fill(bgra, (byte)255);
        return new RawScreenshot(new ScreenSize(width, height), bgra);
    }

    private static RawScreenshot Paint(RawScreenshot shot, ScreenRect r)
    {
        var copy = shot with { Bgra = (byte[])shot.Bgra.Clone() };
        for (var y = r.Top; y < r.Top + r.Height; y++)
        for (var x = r.Left; x < r.Left + r.Width; x++)
            copy.Bgra.AsSpan((y * shot.Size.Width + x) * 4, 3).Clear();
        return copy;
    }

    private static TextLine Line(string text, int left, int top, int width, int height) =>
        new(text, new ScreenRect(left, top, width, height), [new TextWord(text, new ScreenRect(left, top, width, height))]);

    [Fact]
    public void Nothing_changed_means_nothing_to_read() =>
        Assert.Empty(ScreenChange.Parts(Blank(), Blank(), [])!);

    [Fact]
    public void A_word_typed_is_one_small_part_with_room_around_it()
    {
        var before = Blank();
        var part = Assert.Single(ScreenChange.Parts(before, Paint(before, new ScreenRect(100, 50, 30, 10)), [])!);
        Assert.True(part.Left <= 100 - ScreenChange.Margin + 16 && part.Left + part.Width >= 130, part.ToString());
        Assert.True(part.Width * part.Height < 640 * 400 / 20, part.ToString());
    }

    [Fact]
    public void A_line_read_before_that_a_change_touches_is_read_again_whole()
    {
        var before = Blank();
        var line = Line("Name: Jan", 20, 50, 300, 14);
        var part = Assert.Single(ScreenChange.Parts(before, Paint(before, new ScreenRect(200, 52, 10, 10)), [line])!);
        Assert.True(part.Left <= 20 && part.Left + part.Width >= 320, part.ToString());
    }

    [Fact]
    public void Changes_far_apart_are_read_apart_and_a_changed_screen_is_read_whole()
    {
        var before = Blank();
        var two = Paint(Paint(before, new ScreenRect(10, 10, 20, 10)), new ScreenRect(500, 300, 20, 10));
        Assert.Equal(2, ScreenChange.Parts(before, two, [])!.Count);
        Assert.Null(ScreenChange.Parts(before, Paint(before, new ScreenRect(0, 0, 640, 300)), []));
        Assert.Null(ScreenChange.Parts(before, Blank(800, 600), []));
    }

    [Fact]
    public void The_text_outside_the_changed_parts_is_kept_and_the_rest_replaced()
    {
        var kept = Line("Title", 10, 10, 100, 14);
        var old = Line("Name:", 10, 100, 100, 14);
        var parts = new[] { new ScreenRect(0, 90, 300, 30) };
        var merged = ScreenChange.Merge([kept, old], parts, [Line("Name: Jan", 10, 100, 140, 14)]);
        Assert.Equal(["Title", "Name: Jan"], merged.Select(l => l.Text));
    }

    [Fact]
    public async Task Only_the_changed_part_of_the_screen_is_read_again()
    {
        var areas = new List<(int Width, int Height)>();
        var engine = new FakeTextEngine((_, width, height) =>
        {
            areas.Add((width, height));
            return [FakeTextEngine.Line("text", 2, 2, 40, 10)];
        });
        var tools = new ComputerTools(new FakeComputer(640, 400), new ScreenScaler(new ScreenSize(640, 400), 640, 400), new FakeLauncher(),
            new ComputerUseOptions(), (_, _) => { }) { Text = new ScreenTextReader(engine) };
        var first = Blank();
        Assert.NotNull(tools.TextTargets(first, TimeSpan.FromSeconds(5), CancellationToken.None));
        Assert.NotNull(tools.TextTargets(Paint(first, new ScreenRect(300, 200, 40, 12)), TimeSpan.FromSeconds(5), CancellationToken.None));
        Assert.Equal(2, areas.Count);
        Assert.True(areas[1].Width * areas[1].Height < areas[0].Width * areas[0].Height / 20, $"{areas[0]} then {areas[1]}");
    }
}
