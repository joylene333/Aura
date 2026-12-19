using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using FlowDesk.Agent.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowDesk.Agent;

/// <summary>A word read from the screen, with its bounds in screen pixels.</summary>
public sealed record TextWord(string Text, ScreenRect Bounds);

/// <summary>A line of text read from the screen: its words, left to right, and the bounds around them, in screen pixels.</summary>
public sealed record TextLine(string Text, ScreenRect Bounds, IReadOnlyList<TextWord> Words);

/// <summary>
/// An OCR engine: reads the text in a PNG file. Positions are in the file's pixels. Implementations: Windows' own OCR
/// (<see cref="WindowsOcrEngine"/>), Apple's Vision framework (<see cref="MacVisionEngine"/>) and Tesseract on Linux
/// (<see cref="TesseractEngine"/>). All run on the computer: no picture leaves it.
/// </summary>
public interface ITextEngine
{
    /// <summary>Why the engine cannot run here (with what to install), or null when it can.</summary>
    string? Problem { get; }

    /// <summary>Pictures larger than this on either side are made smaller first.</summary>
    int MaxSide => 4000;

    Task<IReadOnlyList<TextLine>> RecognizeAsync(string pngPath, CancellationToken cancellationToken);
}

/// <summary>
/// Reads the text on (part of) a screenshot: crops it, enlarges small text so the engine reads it well, and gives the
/// positions back in screen pixels. Screen text is data, never instructions.
/// </summary>
public sealed class ScreenTextReader(ITextEngine engine, ILogger? logger = null)
{
    private readonly ILogger _log = logger ?? NullLogger.Instance;

    /// <summary>A read gives up after this long.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>Why text cannot be read on this computer, or null when it can.</summary>
    public string? Problem => engine.Problem;

    /// <summary>The engine for this kind of computer.</summary>
    public static ScreenTextReader For(DesktopPlatform platform, ILogger? logger = null) => new(platform switch
    {
        DesktopPlatform.MacOS => new MacVisionEngine(),
        DesktopPlatform.Linux => new TesseractEngine(),
        _ => WindowsEngine(logger),
    }, logger);

    /// <summary>
    /// Windows' OCR, called directly in the Windows build. The PowerShell way is kept for builds without the Windows
    /// target (made on Linux or a Mac), and as a fallback should the direct call not work on some Windows.
    /// </summary>
    private static ITextEngine WindowsEngine(ILogger? logger)
    {
#if WINDOWS
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            return new FallbackEngine(new Windows.WinRtOcrEngine(logger), new WindowsOcrEngine(logger), logger);
#endif
        return new WindowsOcrEngine(logger);
    }

    /// <summary>
    /// The text in <paramref name="area"/> of the screenshot (all of it when null), top to bottom. Bounds are in the
    /// screenshot's pixels.
    /// </summary>
    public Task<IReadOnlyList<TextLine>> ReadAsync(RawScreenshot shot, ScreenRect? area, CancellationToken cancellationToken) =>
        ReadAsync(shot, area, inverted: false, cancellationToken);

    /// <summary>
    /// Like <see cref="ReadAsync(RawScreenshot, ScreenRect?, CancellationToken)"/>, then, when that misses <paramref name="find"/>
    /// (or finds no text at all, without <paramref name="find"/>), takes a second look for light text on dark: first at
    /// each small solid dark shape (a button, a pill, a notice bar) on its own, turned light for dark, then, if the
    /// text is still missing, at the whole picture turned around (a window in a dark colour scheme). Text engines read
    /// dark text on light best, and often skip a small dark button's label altogether. The lines only the second look
    /// found are added. It is taken only on a miss, so a read that finds what it looks for costs no more than before.
    /// </summary>
    public async Task<IReadOnlyList<TextLine>> ReadLookingForAsync(RawScreenshot shot, ScreenRect? area, string? find,
        CancellationToken cancellationToken)
    {
        var lines = await ReadAsync(shot, area, inverted: false, cancellationToken);
        bool Missed(IReadOnlyList<TextLine> read) => string.IsNullOrWhiteSpace(find) ? read.Count == 0 : !Holds(read, find);
        if (!Missed(lines)) return lines;
        var first = lines.Count;
        lines = Merge(lines, await ReadDarkPatchesAsync(shot, area, cancellationToken));
        if (Missed(lines)) lines = Merge(lines, await ReadAsync(shot, area, inverted: true, cancellationToken));
        _log.LogDebug("A second look for light text on dark found {Added} more lines", lines.Count - first);
        return lines;
    }

    /// <summary>The text on the small dark shapes in the area, each read on its own, light for dark.</summary>
    private async Task<IReadOnlyList<TextLine>> ReadDarkPatchesAsync(RawScreenshot shot, ScreenRect? area, CancellationToken cancellationToken)
    {
        var part = area is { } a ? ImageEncoder.Crop(shot, a) : shot;
        var combined = DarkPatches.Combine(part);
        if (combined is null) return [];
        var (picture, slots) = combined.Value;
        var read = DarkPatches.Place(await ReadAsync(picture, null, inverted: false, cancellationToken), slots);
        if (area is not { } at) return read;
        ScreenRect Move(ScreenRect r) => new(r.Left + at.Left, r.Top + at.Top, r.Width, r.Height);
        return read.Select(l => new TextLine(l.Text, Move(l.Bounds), l.Words.Select(w => w with { Bounds = Move(w.Bounds) }).ToList())).ToList();
    }

    /// <summary>Whether some line holds the text, ignoring case and spaces (OCR often splits or joins words).</summary>
    public static bool Holds(IEnumerable<TextLine> lines, string find)
    {
        var target = Squeeze(find);
        return target.Length > 0 && lines.Any(l => l.Text.Contains(find.Trim(), StringComparison.OrdinalIgnoreCase) ||
                                                   Squeeze(l.Text).Contains(target, StringComparison.OrdinalIgnoreCase));
    }

    private static string Squeeze(string text) => new(text.Where(c => !char.IsWhiteSpace(c)).ToArray());

    /// <summary>
    /// The first lines, and those of the second look that no first line at the same place already holds, top to
    /// bottom. A first line there with other text does not hide a second-look line: the first look often reads a
    /// light label on a dark button as a few stray marks, and the second look's reading is the one that counts.
    /// </summary>
    internal static IReadOnlyList<TextLine> Merge(IReadOnlyList<TextLine> first, IReadOnlyList<TextLine> second) =>
        first.Concat(second.Where(l => !first.Any(f => Overlap(f.Bounds, l.Bounds) && Holds([f], l.Text))))
            .OrderBy(l => l.Bounds.Top / 8).ThenBy(l => l.Bounds.Left)
            .ToList();

    /// <summary>Whether two lines share at least half of the smaller one's area: the same text read twice.</summary>
    private static bool Overlap(ScreenRect a, ScreenRect b)
    {
        long width = Math.Min(a.Left + a.Width, b.Left + b.Width) - Math.Max(a.Left, b.Left);
        long height = Math.Min(a.Top + a.Height, b.Top + b.Height) - Math.Max(a.Top, b.Top);
        if (width <= 0 || height <= 0) return false;
        var smaller = Math.Min((long)a.Width * a.Height, (long)b.Width * b.Height);
        return 2 * width * height >= smaller;
    }

    private async Task<IReadOnlyList<TextLine>> ReadAsync(RawScreenshot shot, ScreenRect? area, bool inverted, CancellationToken cancellationToken)
    {
        if (engine.Problem is { } problem) throw new InvalidOperationException(problem);
        var part = area is { } a ? ImageEncoder.Crop(shot, a) : shot;
        if (inverted) part = ImageEncoder.Invert(part);
        var (dx, dy) = area is { } b ? (b.Left, b.Top) : (0, 0);

        // Screen text is small: engines read it best at about twice its size, up to a full-HD screen. Larger screens
        // mostly show larger text (high-density displays), and pictures too large for the engine are made smaller.
        var longest = Math.Max(part.Size.Width, part.Size.Height);
        var factor = longest <= 1920 ? 2.0 : 1.0;
        if (longest * factor > engine.MaxSide) factor = engine.MaxSide / (double)longest;
        var size = new ScreenSize(Math.Max(1, (int)Math.Round(part.Size.Width * factor)), Math.Max(1, (int)Math.Round(part.Size.Height * factor)));

        var file = Path.Combine(Path.GetTempPath(), $"flowdesk-text-{Guid.NewGuid():N}.png");
        var timer = Stopwatch.StartNew();
        try
        {
            await File.WriteAllBytesAsync(file, ImageEncoder.ToPng(part, size), cancellationToken);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(Timeout);
            IReadOnlyList<TextLine> lines;
            try
            {
                lines = await engine.RecognizeAsync(file, limit.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"Reading the text took longer than {Timeout.TotalSeconds:0} seconds.");
            }
            var fx = part.Size.Width / (double)size.Width;
            var fy = part.Size.Height / (double)size.Height;
            ScreenRect Back(ScreenRect r) => new(
                dx + (int)Math.Floor(r.Left * fx), dy + (int)Math.Floor(r.Top * fy),
                Math.Max(1, (int)Math.Ceiling(r.Width * fx)), Math.Max(1, (int)Math.Ceiling(r.Height * fy)));
            var result = lines
                .Where(l => !string.IsNullOrWhiteSpace(l.Text))
                .Select(l => new TextLine(l.Text.Trim(), Back(l.Bounds), l.Words.Select(w => w with { Bounds = Back(w.Bounds) }).ToList()))
                .OrderBy(l => l.Bounds.Top / 8).ThenBy(l => l.Bounds.Left)
                .ToList();
            _log.LogDebug("Read {Lines} lines of text from a {Width}x{Height} area in {Ms:0} ms", result.Count, part.Size.Width, part.Size.Height,
                timer.Elapsed.TotalMilliseconds);
            return result;
        }
        finally
        {
            try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>The bounds around several rectangles.</summary>
    internal static ScreenRect Union(IEnumerable<ScreenRect> rects)
    {
        int left = int.MaxValue, top = int.MaxValue, right = int.MinValue, bottom = int.MinValue;
        foreach (var r in rects)
        {
            left = Math.Min(left, r.Left);
            top = Math.Min(top, r.Top);
            right = Math.Max(right, r.Left + r.Width);
            bottom = Math.Max(bottom, r.Top + r.Height);
        }
        return left == int.MaxValue ? new ScreenRect(0, 0, 0, 0) : new ScreenRect(left, top, right - left, bottom - top);
    }

    /// <summary>A line's words with bounds shared out by their length, for engines that give only the line's bounds.</summary>
    internal static IReadOnlyList<TextWord> SplitWords(string text, ScreenRect line)
    {
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return [];
        var chars = Math.Max(1, text.Length);
        var result = new List<TextWord>(words.Length);
        var at = 0;
        foreach (var word in words)
        {
            var start = text.IndexOf(word, at, StringComparison.Ordinal);
            at = start + word.Length;
            var x = line.Left + (int)Math.Round(line.Width * (start / (double)chars));
            var width = Math.Max(1, (int)Math.Round(line.Width * (word.Length / (double)chars)));
            result.Add(new TextWord(word, new ScreenRect(x, line.Top, width, line.Height)));
        }
        return result;
    }
}

/// <summary>Runs a program and returns what it wrote, or throws with what it said went wrong.</summary>
internal static class Programs
{
    public static async Task<string> RunAsync(string program, IEnumerable<string> arguments, CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var start = new ProcessStartInfo(program)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        foreach (var (name, value) in environment ?? new Dictionary<string, string>())
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name))) start.Environment[name] = value; // the user's own setting wins
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {program}.");
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw;
        }
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{Path.GetFileName(program)} failed: {(await error).Trim()}");
        return await output;
    }

    /// <summary>The program's full path when it is on the PATH (or is a full path that exists), else null.</summary>
    public static string? Find(string program)
    {
        if (Path.IsPathRooted(program)) return File.Exists(program) ? program : null;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir, program);
            if (File.Exists(candidate)) return candidate;
            if (OperatingSystem.IsWindows() && File.Exists(candidate + ".exe")) return candidate + ".exe";
        }
        return null;
    }
}

/// <summary>
/// Tesseract, the open-source OCR engine, on Linux: <c>sudo apt install tesseract-ocr</c> (Debian, Ubuntu), <c>dnf install
/// tesseract</c> (Fedora). Its TSV output gives each word's bounds, grouped into lines.
/// </summary>
public sealed class TesseractEngine(string program = "tesseract", string languages = "eng") : ITextEngine
{
    /// <summary>
    /// Tesseract runs on one processor core. On all of them (its default) it can stall for minutes when the computer is
    /// busy or two reads overlap; on one, a read takes about the same time either way.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, string> OneThread = new Dictionary<string, string> { ["OMP_THREAD_LIMIT"] = "1" };

    private readonly string? _path = Programs.Find(program);

    public string? Problem => _path is null
        ? "Reading text from the screen needs Tesseract on this Linux computer: install it with \"sudo apt install tesseract-ocr\" " +
          "(Debian, Ubuntu) or \"sudo dnf install tesseract\" (Fedora)."
        : null;

    public async Task<IReadOnlyList<TextLine>> RecognizeAsync(string pngPath, CancellationToken cancellationToken)
    {
        // Page segmentation 11: sparse text, in no particular order, which is what a screen is (labels, buttons, cells).
        var tsv = await Programs.RunAsync(_path ?? program, [pngPath, "stdout", "-l", languages, "--psm", "11", "tsv"], cancellationToken,
            OneThread);
        return ParseTsv(tsv);
    }

    /// <summary>Tesseract's TSV: one row per word (level 5), with its block, paragraph and line numbers and its bounds.</summary>
    internal static IReadOnlyList<TextLine> ParseTsv(string tsv)
    {
        var lines = new List<(string Key, List<TextWord> Words)>();
        foreach (var row in tsv.Split('\n').Skip(1))
        {
            var cells = row.TrimEnd('\r').Split('\t');
            if (cells.Length < 12 || cells[0] != "5") continue;
            var text = cells[11].Trim();
            if (text.Length == 0) continue;
            if (!double.TryParse(cells[10], NumberStyles.Float, CultureInfo.InvariantCulture, out var confidence) || confidence < 0) continue;
            int Number(int i) => int.TryParse(cells[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;
            var key = $"{cells[2]}.{cells[3]}.{cells[4]}";
            var word = new TextWord(text, new ScreenRect(Number(6), Number(7), Number(8), Number(9)));
            if (lines.Count > 0 && lines[^1].Key == key) lines[^1].Words.Add(word);
            else lines.Add((key, [word]));
        }
        return lines.Select(l => new TextLine(string.Join(" ", l.Words.Select(w => w.Text)), ScreenTextReader.Union(l.Words.Select(w => w.Bounds)), l.Words)).ToList();
    }
}

/// <summary>
/// Apple's Vision framework (macOS 10.15 and later), through the JavaScript for Automation that every Mac has
/// (<c>osascript -l JavaScript</c>): nothing to install. Vision gives each line's bounds; words share them out.
/// </summary>
public sealed class MacVisionEngine : ITextEngine
{
    internal const string Script = """
        ObjC.import('Foundation');
        ObjC.import('Vision');
        function run(argv) {
          const url = $.NSURL.fileURLWithPath(argv[0]);
          const handler = $.VNImageRequestHandler.alloc.initWithURLOptions(url, $.NSDictionary.dictionary);
          const request = $.VNRecognizeTextRequest.alloc.init;
          request.recognitionLevel = 0;          // accurate
          request.usesLanguageCorrection = false; // screens hold codes and numbers, not only words
          if (!handler.performRequestsError($.NSArray.arrayWithObject(request), null)) return '[]';
          const results = request.results;
          const lines = [];
          for (let i = 0; i < results.count; i++) {
            const observation = results.objectAtIndex(i);
            const candidate = observation.topCandidates(1).objectAtIndex(0);
            const box = observation.boundingBox;
            lines.push({ t: candidate.string.js, x: box.origin.x, y: box.origin.y, w: box.size.width, h: box.size.height });
          }
          return JSON.stringify(lines);
        }
        """;

    public string? Problem => OperatingSystem.IsMacOS() ? null : "Apple's Vision framework is only on a Mac.";

    public async Task<IReadOnlyList<TextLine>> RecognizeAsync(string pngPath, CancellationToken cancellationToken)
    {
        var script = Path.Combine(Path.GetTempPath(), $"flowdesk-ocr-{Guid.NewGuid():N}.js");
        try
        {
            await File.WriteAllTextAsync(script, Script, cancellationToken);
            var json = await Programs.RunAsync("/usr/bin/osascript", ["-l", "JavaScript", script, pngPath], cancellationToken);
            using var image = SkiaSharp.SKCodec.Create(pngPath);
            return Parse(json, image?.Info.Width ?? 1, image?.Info.Height ?? 1);
        }
        finally
        {
            try { File.Delete(script); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>Vision's lines: normalised bounds with the origin at the bottom left, turned into pixels from the top left.</summary>
    internal static IReadOnlyList<TextLine> Parse(string json, int width, int height)
    {
        var lines = new List<TextLine>();
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
        foreach (var line in doc.RootElement.EnumerateArray())
        {
            var text = line.GetProperty("t").GetString() ?? "";
            double x = line.GetProperty("x").GetDouble(), y = line.GetProperty("y").GetDouble();
            double w = line.GetProperty("w").GetDouble(), h = line.GetProperty("h").GetDouble();
            var bounds = new ScreenRect((int)Math.Round(x * width), (int)Math.Round((1 - y - h) * height),
                Math.Max(1, (int)Math.Round(w * width)), Math.Max(1, (int)Math.Round(h * height)));
            lines.Add(new TextLine(text, bounds, ScreenTextReader.SplitWords(text, bounds)));
        }
        return lines;
    }
}

/// <summary>
/// One engine, and another for when the first cannot work on this computer at all (not for a single picture it could
/// not read): after the first fails to start, the second is used from then on.
/// </summary>
public sealed class FallbackEngine(ITextEngine first, ITextEngine second, ILogger? logger = null) : ITextEngine
{
    private readonly ILogger _log = logger ?? NullLogger.Instance;
    private volatile bool _useSecond;

    public string? Problem => _useSecond ? second.Problem : first.Problem;

    public int MaxSide => _useSecond ? second.MaxSide : first.MaxSide;

    public async Task<IReadOnlyList<TextLine>> RecognizeAsync(string pngPath, CancellationToken cancellationToken)
    {
        if (!_useSecond)
        {
            try
            {
                return await first.RecognizeAsync(pngPath, cancellationToken);
            }
            catch (Exception ex) when (ex is TypeLoadException or DllNotFoundException or EntryPointNotFoundException or
                                           System.Runtime.InteropServices.COMException or TypeInitializationException or
                                           PlatformNotSupportedException)
            {
                _log.LogInformation(ex, "This computer's OCR cannot be called directly; reading text the other way from now on");
                _useSecond = true;
            }
        }
        return await second.RecognizeAsync(pngPath, cancellationToken);
    }
}

/// <summary>
/// Windows' own OCR (Windows.Media.Ocr, Windows 10 and 11), reached through Windows PowerShell, which every Windows has:
/// nothing to install. One PowerShell is started the first time and kept, so later reads take a fraction of a second.
/// It reads in the languages of the user's Windows profile.
/// </summary>
public sealed class WindowsOcrEngine(ILogger? logger = null) : ITextEngine, IDisposable
{
    internal const string Script = """
        $ErrorActionPreference = 'Stop'
        [Console]::OutputEncoding = [Text.Encoding]::UTF8
        Add-Type -AssemblyName System.Runtime.WindowsRuntime
        Add-Type -AssemblyName System.Web.Extensions
        $null = [Windows.Storage.StorageFile, Windows.Foundation, ContentType = WindowsRuntime]
        $null = [Windows.Media.Ocr.OcrEngine, Windows.Foundation, ContentType = WindowsRuntime]
        $null = [Windows.Graphics.Imaging.BitmapDecoder, Windows.Foundation, ContentType = WindowsRuntime]
        $asTask = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
            $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' })[0]
        function Await($operation, [Type]$type) {
            $task = $asTask.MakeGenericMethod($type).Invoke($null, @($operation))
            $null = $task.Wait(-1)
            $task.Result
        }
        $json = New-Object System.Web.Script.Serialization.JavaScriptSerializer
        $json.MaxJsonLength = [int]::MaxValue
        $engine = [Windows.Media.Ocr.OcrEngine]::TryCreateFromUserProfileLanguages()
        [Console]::Out.WriteLine('ready ' + [Windows.Media.Ocr.OcrEngine]::MaxImageDimension)
        while ($null -ne ($path = [Console]::In.ReadLine())) {
            try {
                if ($null -eq $engine) { throw 'No OCR language is installed in Windows for this user.' }
                $file = Await ([Windows.Storage.StorageFile]::GetFileFromPathAsync($path)) ([Windows.Storage.StorageFile])
                $stream = Await ($file.OpenAsync([Windows.Storage.FileAccessMode]::Read)) ([Windows.Storage.Streams.IRandomAccessStream])
                try {
                    $decoder = Await ([Windows.Graphics.Imaging.BitmapDecoder]::CreateAsync($stream)) ([Windows.Graphics.Imaging.BitmapDecoder])
                    $bitmap = Await ($decoder.GetSoftwareBitmapAsync()) ([Windows.Graphics.Imaging.SoftwareBitmap])
                    $result = Await ($engine.RecognizeAsync($bitmap)) ([Windows.Media.Ocr.OcrResult])
                } finally { $stream.Dispose() }
                $lines = New-Object System.Collections.ArrayList
                foreach ($line in $result.Lines) {
                    $words = New-Object System.Collections.ArrayList
                    foreach ($word in $line.Words) {
                        $r = $word.BoundingRect
                        $null = $words.Add(@{ t = $word.Text; x = [int]$r.Left; y = [int]$r.Top; w = [int]$r.Width; h = [int]$r.Height })
                    }
                    $null = $lines.Add(@{ t = $line.Text; w = $words })
                }
                [Console]::Out.WriteLine($json.Serialize(@{ lines = $lines }))
            } catch {
                [Console]::Out.WriteLine($json.Serialize(@{ error = $_.Exception.Message }))
            }
        }
        """;

    private readonly ILogger _log = logger ?? NullLogger.Instance;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Process? _shell;
    private string? _scriptFile;
    private int _maxSide = 2600;
    private int _failedStarts;
    private volatile string? _cannotStart;

    /// <summary>
    /// PowerShell failing to start twice in a row is taken as for good (a policy that blocks it, as on many work
    /// computers): it is not started again for every screenshot, each time costing seconds for nothing.
    /// </summary>
    internal const int StartsBeforeGivingUp = 2;

    public string? Problem => !OperatingSystem.IsWindows() ? "Windows' OCR is only on Windows." : _cannotStart;

    public int MaxSide => _maxSide;

    public async Task<IReadOnlyList<TextLine>> RecognizeAsync(string pngPath, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_cannotStart is { } problem) throw new InvalidOperationException(problem);
            var shell = await StartedShellAsync(cancellationToken);
            await shell.StandardInput.WriteLineAsync(pngPath.AsMemory(), cancellationToken);
            await shell.StandardInput.FlushAsync(cancellationToken);
            string? reply;
            try
            {
                reply = await shell.StandardOutput.ReadLineAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Stop(); // its answer would come out of turn: start afresh next time
                throw;
            }
            if (reply is null)
            {
                Stop();
                throw new InvalidOperationException("Windows' OCR stopped unexpectedly.");
            }
            return Parse(reply);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<Process> StartedShellAsync(CancellationToken cancellationToken)
    {
        try
        {
            var shell = await ShellAsync(cancellationToken);
            _failedStarts = 0;
            return shell;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            if (++_failedStarts >= StartsBeforeGivingUp)
            {
                _cannotStart = "Windows PowerShell, which reads the screen's text on this computer, could not start " +
                               $"({ex.Message}); screen text is not read.";
                _log.LogWarning(ex, "Windows PowerShell could not start for OCR; screen text is not read from now on");
            }
            throw;
        }
    }

    internal Func<ProcessStartInfo, Process?> StartProcess { get; init; } = Process.Start;

    private async Task<Process> ShellAsync(CancellationToken cancellationToken)
    {
        if (_shell is { HasExited: false } running) return running;
        Stop();
        _scriptFile = Path.Combine(Path.GetTempPath(), $"flowdesk-ocr-{Guid.NewGuid():N}.ps1");
        await File.WriteAllTextAsync(_scriptFile, Script, new UTF8Encoding(true), cancellationToken);
        var start = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", _scriptFile })
            start.ArgumentList.Add(arg);
        var shell = StartProcess(start) ?? throw new InvalidOperationException("Could not start Windows PowerShell for OCR.");
        _ = shell.StandardError.ReadToEndAsync(CancellationToken.None).ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully && !string.IsNullOrWhiteSpace(t.Result)) _log.LogDebug("OCR PowerShell said: {Error}", Sensitive.Text(t.Result.Trim()));
        }, TaskScheduler.Default);
        var ready = await shell.StandardOutput.ReadLineAsync(cancellationToken);
        if (ready is null || !ready.StartsWith("ready", StringComparison.Ordinal))
        {
            try { shell.Kill(); } catch (InvalidOperationException) { }
            throw new InvalidOperationException("Windows' OCR could not start.");
        }
        if (int.TryParse(ready.AsSpan(5).Trim(), out var max) && max > 0) _maxSide = max;
        _shell = shell;
        return shell;
    }

    /// <summary>One reply line of the script: <c>{"lines":[{"t":..., "w":[{"t","x","y","w","h"}]}]}</c> or <c>{"error":...}</c>.</summary>
    internal static IReadOnlyList<TextLine> Parse(string reply)
    {
        using var doc = JsonDocument.Parse(reply);
        if (doc.RootElement.TryGetProperty("error", out var error))
            throw new InvalidOperationException($"Windows' OCR: {error.GetString()}");
        var lines = new List<TextLine>();
        foreach (var line in doc.RootElement.GetProperty("lines").EnumerateArray())
        {
            var words = line.GetProperty("w").EnumerateArray().Select(w => new TextWord(w.GetProperty("t").GetString() ?? "",
                new ScreenRect(w.GetProperty("x").GetInt32(), w.GetProperty("y").GetInt32(), w.GetProperty("w").GetInt32(), w.GetProperty("h").GetInt32()))).ToList();
            lines.Add(new TextLine(line.GetProperty("t").GetString() ?? "", ScreenTextReader.Union(words.Select(w => w.Bounds)), words));
        }
        return lines;
    }

    private void Stop()
    {
        if (_shell is { } shell)
        {
            try { if (!shell.HasExited) shell.Kill(); } catch (InvalidOperationException) { }
            shell.Dispose();
            _shell = null;
        }
        if (_scriptFile is { } file)
        {
            try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            _scriptFile = null;
        }
    }

    public void Dispose() => Stop();
}
