using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using FlowDesk.Agent.Linux;
using FlowDesk.Contracts;
using Microsoft.Extensions.AI;

namespace FlowDesk.Agent.Tests;

/// <summary>
/// Runs only on an X11 desktop with a browser and Tesseract: FLOWDESK_X11_TESTS=1, DISPLAY, FLOWDESK_BROWSER_PATH (a
/// Chromium) and the tesseract program.
/// </summary>
public sealed class RealTaskFactAttribute : FactAttribute
{
    public RealTaskFactAttribute()
    {
        if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("FLOWDESK_X11_TESTS") != "1" ||
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
            Environment.GetEnvironmentVariable("FLOWDESK_BROWSER_PATH") is not { Length: > 0 } browser || !File.Exists(browser) ||
            new TesseractEngine().Problem is not null)
            Skip = "Set FLOWDESK_X11_TESTS=1, DISPLAY and FLOWDESK_BROWSER_PATH, and install Tesseract, to run the real tasks.";
    }
}

/// <summary>
/// A small set of real tasks on a real screen: a number-merging game played with the arrow keys, a sudoku filled in by
/// cells, and a form whose fields are found by the text beside them. Each page runs in a real browser window on the X11
/// desktop; FlowDesk sees it only through screenshots and OCR, and acts with the real mouse and keyboard. The model's
/// part is scripted, reading FlowDesk's own answers as a model would.
/// </summary>
[Collection("X11 desktop")]
[SupportedOSPlatform("linux")]
public class RealTaskTests
{
    private static string Page(string name, [CallerFilePath] string here = "") =>
        new Uri(Path.Combine(Path.GetDirectoryName(here)!, "RealTasks", name)).AbsoluteUri;

    /// <summary>
    /// Opens the page in a browser window that fills the screen, and waits until it shows. The board is given in
    /// screenshot pixels, as the model would read it from the screenshot.
    /// </summary>
    private static Process OpenPage(string name, LinuxComputer computer, out ScreenRect board, out string profile)
    {
        profile = Path.Combine(Path.GetTempPath(), $"flowdesk-realtask-{Guid.NewGuid():N}");
        var size = computer.GetScreenSize();
        var browser = LinuxDesktopTests.Start(Environment.GetEnvironmentVariable("FLOWDESK_BROWSER_PATH")!,
            "--no-sandbox", "--no-first-run", "--disable-gpu", "--force-device-scale-factor=1", "--disable-features=Translate",
            "--disable-background-networking", "--disable-component-update", "--password-store=basic",
            $"--user-data-dir={profile}", "--window-position=0,0", $"--window-size={size.Width},{size.Height}", $"--app={Page(name)}");
        var timer = Stopwatch.StartNew();
        while (true)
        {
            if (Blue(computer.CaptureScreen()) is { } found)
            {
                Thread.Sleep(500); // the window settles where the window manager puts it
                board = ScreenshotPixels.Area(size, Blue(computer.CaptureScreen()) ?? found);
                return browser;
            }
            if (timer.Elapsed > TimeSpan.FromSeconds(30)) throw new TimeoutException("The page did not show.");
            Thread.Sleep(250);
        }
    }

    /// <summary>Where the page's blue board (#2c5aa0) is on the screen.</summary>
    private static ScreenRect? Blue(RawScreenshot shot)
    {
        int left = int.MaxValue, top = int.MaxValue, right = -1, bottom = -1;
        for (var y = 0; y < shot.Size.Height; y += 2)
        for (var x = 0; x < shot.Size.Width; x += 2)
        {
            var i = (y * shot.Size.Width + x) * 4;
            if (Math.Abs(shot.Bgra[i] - 0xa0) > 10 || Math.Abs(shot.Bgra[i + 1] - 0x5a) > 10 || Math.Abs(shot.Bgra[i + 2] - 0x2c) > 10) continue;
            (left, top, right, bottom) = (Math.Min(left, x), Math.Min(top, y), Math.Max(right, x), Math.Max(bottom, y));
        }
        return right - left > 200 && bottom - top > 30 ? new ScreenRect(left, top, right - left + 2, bottom - top + 2) : null;
    }

    private static void Close(Process browser, string profile)
    {
        try { browser.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        browser.Dispose();
        try { Directory.Delete(profile, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static Task<(TaskResult Result, ScriptedChatClient Model)> Run(LinuxComputer computer, params Func<ChatResponse>[] calls) =>
        Run(computer, Script(calls));

    private static ScriptedChatClient Script(params Func<ChatResponse>[] calls) =>
        new([.. calls, ScriptedChatClient.Call("task_failed", new() { ["reason"] = "end of the script" })]);

    private static async Task<(TaskResult Result, ScriptedChatClient Model)> Run(LinuxComputer computer, ScriptedChatClient model)
    {
        var options = new ComputerUseOptions
        {
            Platform = DesktopPlatform.Linux, ReadScreenText = false, ReadFocus = false, UseControlList = false,
            SettleDelay = TimeSpan.FromMilliseconds(800), TypingDelay = TimeSpan.FromMilliseconds(10),
        };
        var agent = new ComputerUseAgent(computer, new FakeAgentFactory(model), new NoAppsLauncher(), options,
            screenText: ScreenTextReader.For(DesktopPlatform.Linux));
        var result = await agent.RunAsync(new ComputerUseTaskRequest
        {
            TaskId = "real",
            Instructions = "Do the task on the page.",
            Llm = new LlmSettings { Provider = LlmProviders.OpenAICompatible, Model = "test-model", ApiKey = "" },
        });
        return (result, model);
    }

    private static List<string> Answers(ScriptedChatClient model)
    {
        var answers = model.Requests[^1].SelectMany(m => m.Contents.OfType<FunctionResultContent>()).Select(r => r.Result?.ToString() ?? "").ToList();
        if (Environment.GetEnvironmentVariable("FLOWDESK_REALTASK_DUMP") is { Length: > 0 } dump)
            File.AppendAllText(dump, string.Join("\n---\n", answers) + "\n=====\n");
        return answers;
    }

    private static string Squash(string text) => Regex.Replace(text, " +", " ");

    private static Func<ChatResponse> Call(string name, Dictionary<string, object?> args) => ScriptedChatClient.Call(name, args);

    private static Func<ChatResponse> SetGrid(ScreenRect board) => Call("set_grid", new()
    {
        ["x"] = board.Left, ["y"] = board.Top, ["width"] = board.Width, ["height"] = board.Height, ["rows"] = 4, ["columns"] = 4,
    });

    [RealTaskFact]
    public async Task Plays_the_number_merging_game_with_the_arrow_keys()
    {
        var computer = new LinuxComputer();
        var browser = OpenPage("merge.html", computer, out var board, out var profile);
        try
        {
            var (_, model) = await Run(computer,
                SetGrid(board),
                Call("read_grid", new()),
                Call("click_cell", new() { ["row"] = 2, ["column"] = 2 }), // an empty cell: gives the page the keyboard
                Call("press_keys", new() { ["sequence"] = "left down" }),
                Call("read_grid", new()));

            var answers = Answers(model);
            var before = Squash(answers[1]);
            Assert.Contains("row 1: 2 | 2 | . | .", before);
            Assert.Contains("row 4: . | . | . | 4", before);
            Assert.StartsWith("Pressed left down.", answers[3]);
            // left: 2+2 merge into 4 and a 2 appears in the first empty cell; down: the two 4s merge into 8.
            var after = Squash(answers[4]);
            Assert.Contains("row 1: 2 | . | . | .", after);
            Assert.Contains("row 4: 8 | 2 | . | .", after);
        }
        finally
        {
            Close(browser, profile);
        }
    }

    [RealTaskFact]
    public async Task Solves_the_sudoku_by_cells_and_waits_for_the_result()
    {
        var computer = new LinuxComputer();
        var browser = OpenPage("sudoku.html", computer, out var board, out var profile);
        try
        {
            var blanks = new[] { (1, 2, "2"), (1, 3, "3"), (2, 1, "3"), (2, 4, "2"), (3, 2, "1"), (3, 3, "4"), (4, 1, "4"), (4, 4, "1") };
            var (_, model) = await Run(computer,
                SetGrid(board),
                Call("read_grid", new()),
                Call("fill_cells", new() { ["cells"] = System.Text.Json.JsonSerializer.SerializeToElement(
                    blanks.Select(b => new { row = b.Item1, column = b.Item2, value = b.Item3 })) }),
                Call("wait_until", new() { ["condition"] = "text_appears", ["text"] = "Solved", ["seconds"] = 15 }));

            var answers = Answers(model);
            var givens = Squash(answers[1]);
            Assert.Contains("row 1: 1 | . | . | 4", givens);
            Assert.Contains("row 3: 2 | . | . | 3", givens);
            Assert.StartsWith("Filled 8 cells", answers[2]);
            Assert.DoesNotContain("⚠", answers[2]); // every cell read back as typed
            Assert.Matches("^\"Solved\" appeared after", answers[3]);
        }
        finally
        {
            Close(browser, profile);
        }
    }

    [RealTaskFact]
    public async Task Fills_a_form_found_by_the_text_beside_its_fields()
    {
        var computer = new LinuxComputer();
        var browser = OpenPage("form.html", computer, out var button, out var profile);
        try
        {
            ScriptedChatClient? model = null;
            // Where read_text found a text, as the model reads it from FlowDesk's answer.
            (int X, int Y) Found() =>
                Regex.Match(Answers(model!)[^1], @"\((\d+), (\d+)\) in the line") is { Success: true } m
                    ? (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value))
                    : throw new InvalidOperationException("read_text did not find it: " + Answers(model!)[^1]);
            Func<ChatResponse> TypeBelow(string text) => () =>
            {
                var (x, y) = Found();
                // The field is about 45 screen pixels below the middle of its label.
                var below = ScreenshotPixels.Length(computer.GetScreenSize(), 45);
                return ScriptedChatClient.Call("type_text", new() { ["text"] = text, ["x"] = x, ["y"] = y + below })();
            };
            Func<ChatResponse> ClickFound() => () =>
            {
                var (x, y) = Found();
                return ScriptedChatClient.Call("click", new() { ["x"] = x, ["y"] = y })();
            };

            model = Script(
                Call("read_text", new() { ["find"] = "Full name" }),
                TypeBelow("Contestant A"),
                Call("read_text", new() { ["find"] = "Email" }),
                TypeBelow("a@example.com"),
                // Tesseract skips light text on a solid button within a page, but reads it in the button's own area,
                // as FlowDesk's answer tells the model when it does not find a text it can see.
                Call("read_text", new()
                {
                    ["find"] = "Send", ["x"] = button.Left + 2, ["y"] = button.Top + 2, ["width"] = button.Width - 4,
                    ["height"] = button.Height - 4,
                }),
                ClickFound(),
                Call("wait_until", new() { ["condition"] = "text_appears", ["text"] = "Sent", ["seconds"] = 10 }),
                Call("read_text", new() { ["find"] = "Sent" }));
            await Run(computer, model);
            var answers = Answers(model);

            Assert.Matches("^\"Sent\" appeared after", answers[6]);
            Assert.Contains("Contestant A / a@example.com", answers[7]);
        }
        finally
        {
            Close(browser, profile);
        }
    }
}
