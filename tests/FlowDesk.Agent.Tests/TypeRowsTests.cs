using FlowDesk.Contracts;
using Microsoft.Extensions.AI;

namespace FlowDesk.Agent.Tests;

/// <summary>
/// A spreadsheet on a fake screen: typing fills the current cell, Tab moves right, and Enter moves down, to the column
/// where the typing started (as in Excel and LibreOffice Calc) or, when <paramref name="enterReturnsToStart"/> is off,
/// straight down. Its focus reader reports the current cell like UI Automation, the Accessibility API or AT-SPI.
/// </summary>
internal sealed class FakeSheet(int row, int column, bool enterReturnsToStart = true, bool readable = true) : IComputer, IFocusReader
{
    private readonly FakeComputer _screen = new();
    private int _rowStart = column;
    private string _editing = "";

    public Dictionary<(int Row, int Column), string> Cells { get; } = [];
    public (int Row, int Column) Current => (row, column);
    public int Reads { get; private set; }

    public ScreenSize GetScreenSize() => _screen.GetScreenSize();
    public RawScreenshot CaptureScreen() => _screen.CaptureScreen();
    public ScreenPoint GetCursorPosition() => _screen.GetCursorPosition();
    public void MoveMouse(ScreenPoint point) => _screen.MoveMouse(point);
    public void Click(ScreenPoint point, MouseButton button, int clickCount) => _screen.Click(point, button, clickCount);
    public void Drag(ScreenPoint from, ScreenPoint to) => _screen.Drag(from, to);
    public void Scroll(ScreenPoint point, int v, int h) => _screen.Scroll(point, v, h);

    public void TypeText(string text, TimeSpan delay) { _screen.Touch(); _editing += text; }

    public void PressKeys(IReadOnlyList<VirtualKey> chord)
    {
        _screen.Touch();
        if (chord is [VirtualKey.Tab])
        {
            Commit();
            column++;
        }
        else if (chord is [VirtualKey.Enter])
        {
            Commit();
            row++;
            if (enterReturnsToStart) column = _rowStart;
            _rowStart = column;
        }
    }

    private void Commit()
    {
        if (_editing.Length > 0) Cells[(row, column)] = _editing;
        _editing = "";
    }

    public FocusedControl? Read(TimeSpan timeout)
    {
        Reads++;
        return readable ? new FocusedControl(4242, "cell", "", _editing, Row: row, Column: column) : null;
    }
}

/// <summary>type_rows: whole rows and blocks in one step, checked row by row, the same on every platform.</summary>
public class TypeRowsTests
{
    public static TheoryData<DesktopPlatform> Platforms => [DesktopPlatform.Windows, DesktopPlatform.MacOS, DesktopPlatform.Linux];

    private static LlmSettings Llm => new() { Provider = LlmProviders.OpenAICompatible, Model = "test-model", ApiKey = "" };

    private static readonly string[][] Block =
    [
        ["Name", "Code", "Qty"],
        ["Apple", "'00123", "5"],
        ["Pear", "", "7"],
    ];

    private static async Task<(ScriptedChatClient Model, TaskResult Result)> Run(FakeSheet sheet, object rows,
        DesktopPlatform platform = DesktopPlatform.Windows, bool withReader = true)
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("type_rows", new() { ["rows"] = rows }),
            ScriptedChatClient.Call("task_failed", new() { ["reason"] = "stop" }));
        var options = new ComputerUseOptions { Platform = platform, SettleDelay = TimeSpan.Zero, TypingDelay = TimeSpan.Zero };
        var agent = new ComputerUseAgent(sheet, new FakeAgentFactory(model), new NoAppsLauncher(), options, focusReader: withReader ? sheet : null);
        var result = await agent.RunAsync(new ComputerUseTaskRequest { TaskId = "rows", Instructions = "Fill the block from B3.", Llm = Llm });
        return (model, result);
    }

    private static string Answer(ScriptedChatClient model) =>
        model.Requests[1].SelectMany(m => m.Contents.OfType<FunctionResultContent>()).Single().Result?.ToString() ?? "";

    [Theory]
    [MemberData(nameof(Platforms))]
    public async Task A_block_goes_into_the_right_cells_in_one_step_on_every_platform(DesktopPlatform platform)
    {
        var sheet = new FakeSheet(row: 2, column: 1); // B3
        var (model, _) = await Run(sheet, Block, platform);

        Assert.Equal(new Dictionary<(int, int), string>
        {
            [(2, 1)] = "Name", [(2, 2)] = "Code", [(2, 3)] = "Qty",
            [(3, 1)] = "Apple", [(3, 2)] = "'00123", [(3, 3)] = "5",
            [(4, 1)] = "Pear", [(4, 3)] = "7", // an empty value leaves its cell as it is
        }, sheet.Cells);
        Assert.Equal((5, 1), sheet.Current);
        Assert.StartsWith("Typed 3 of 3 rows (9 cells). A new screenshot follows.", Answer(model));

        var prompt = model.LastOptions?.Instructions ?? "";
        Assert.Contains("type the whole block with\n  one type_rows call instead of cell by cell", prompt);
    }

    [Fact]
    public async Task It_stops_when_the_next_row_does_not_start_in_the_right_column()
    {
        // An application where Enter goes straight down: row 2 would start under the last cell of row 1.
        var sheet = new FakeSheet(row: 2, column: 1, enterReturnsToStart: false);
        var (model, _) = await Run(sheet, Block);

        Assert.Equal(3, sheet.Cells.Count); // only the first row
        Assert.Equal("Name", sheet.Cells[(2, 1)]);
        var answer = Answer(model);
        Assert.Contains("Typed 1 of 3 rows (3 cells)", answer);
        Assert.Contains("After row 1 the cursor went to row 4, column 4, not to row 4, column 2, where row 2 starts", answer);
        Assert.Contains("call type_rows again with the rows not typed yet", answer);
    }

    [Fact]
    public async Task Without_a_readable_cell_it_types_the_first_row_only()
    {
        foreach (var (sheet, withReader) in new[] { (new FakeSheet(2, 1, readable: false), true), (new FakeSheet(2, 1), false) })
        {
            var (model, _) = await Run(sheet, Block, withReader: withReader);
            Assert.Equal(3, sheet.Cells.Count);
            var answer = Answer(model);
            Assert.Contains("Typed 1 of 3 rows (3 cells)", answer);
            Assert.Contains("typed the first row only", answer);
        }

        // One row needs no check.
        var single = new FakeSheet(0, 0, readable: false);
        var (singleModel, _) = await Run(single, new[] { new[] { "a", "b" } });
        Assert.Equal(2, single.Cells.Count);
        Assert.StartsWith("Typed 1 of 1 row (2 cells).", Answer(singleModel));
    }

    [Theory]
    [InlineData("tab", "contains a tab or a line break")]
    [InlineData("empty", "at least one row")]
    [InlineData("many", "more than 50 rows or 500 cells")]
    public async Task Blocks_it_cannot_type_safely_are_refused_without_typing(string kind, string reason)
    {
        object rows = kind switch
        {
            "tab" => new[] { new[] { "a\tb" } },
            "empty" => new[] { Array.Empty<string>() },
            _ => Enumerable.Range(0, 51).Select(i => new[] { $"{i}" }).ToArray(),
        };
        var sheet = new FakeSheet(0, 0);
        var (model, _) = await Run(sheet, rows);

        Assert.Empty(sheet.Cells);
        Assert.Contains(reason, Answer(model));
        Assert.Contains("Nothing was typed", Answer(model));
    }
}
