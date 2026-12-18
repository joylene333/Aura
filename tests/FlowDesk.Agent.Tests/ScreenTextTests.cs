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

        public Task<IReadOnlyList<TextLine>> RecognizeAsync(string pngPath, CancellationToken cancellationToken)
        {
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
}
