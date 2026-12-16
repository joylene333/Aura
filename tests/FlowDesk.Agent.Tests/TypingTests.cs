using FlowDesk.Agent.Tools;
using FlowDesk.Contracts;
using Microsoft.Extensions.AI;

namespace FlowDesk.Agent.Tests;

/// <summary>
/// A text editor for the typing checks: typing adds to the document, select-all then typing replaces it, and the
/// new-document shortcut (Ctrl+N, or Cmd+N on a Mac) starts an empty one and keeps the old one as it was.
/// </summary>
internal sealed class FakeEditor(string text = "", bool readable = true) : IComputer, IFocusReader
{
    private readonly FakeComputer _screen = new();
    private bool _selected;

    public string Text { get; private set; } = text;
    public List<string> Earlier { get; } = [];
    public Func<string, string> Autocorrect { get; set; } = t => t;
    public string Role { get; set; } = "document";
    public Func<string, string> Name { get; set; } = _ => "Text editor";
    public int? Row { get; set; }
    public int? Column { get; set; }

    public ScreenSize GetScreenSize() => _screen.GetScreenSize();
    public RawScreenshot CaptureScreen() => _screen.CaptureScreen();
    public ScreenPoint GetCursorPosition() => _screen.GetCursorPosition();
    public void MoveMouse(ScreenPoint point) => _screen.MoveMouse(point);
    public void Click(ScreenPoint point, MouseButton button, int clickCount) { _selected = false; _screen.Click(point, button, clickCount); }
    public void Drag(ScreenPoint from, ScreenPoint to) => _screen.Drag(from, to);
    public void Scroll(ScreenPoint point, int vertical, int horizontal) => _screen.Scroll(point, vertical, horizontal);

    public void PressKeys(IReadOnlyList<VirtualKey> chord)
    {
        _screen.Touch();
        var command = chord.Contains(VirtualKey.Control) || chord.Contains(VirtualKey.LeftWindows);
        if (command && chord.Contains(VirtualKey.A)) _selected = true;
        if (command && chord.Contains(VirtualKey.N))
        {
            Earlier.Add(Text);
            Text = "";
            _selected = false;
        }
    }

    public void TypeText(string typed, TimeSpan delay)
    {
        _screen.Touch();
        typed = Autocorrect(typed);
        Text = _selected ? typed : Text + typed;
        _selected = false;
    }

    public FocusedControl? Read(TimeSpan timeout) => readable
        ? new FocusedControl(4242, Role, Name(Text), Text, Row: Row, Column: Column, Bounds: new ScreenRect(200, 200, 1600, 900))
        : null;
}

/// <summary>
/// type_text and the two mistakes it guards against, on Windows, a Mac and Linux: typing a value again to correct it
/// (it then appears twice), and typing into a document that was already there (someone's work).
/// </summary>
public class TypingTests
{
    public static TheoryData<DesktopPlatform> Platforms => [DesktopPlatform.Windows, DesktopPlatform.MacOS, DesktopPlatform.Linux];

    private static LlmSettings Llm => new() { Provider = LlmProviders.OpenAICompatible, Model = "test-model", ApiKey = "" };

    private static Func<ChatResponse> Type(string text, bool clearFirst = false) =>
        ScriptedChatClient.Call("type_text", clearFirst ? new() { ["text"] = text, ["clearFirst"] = true } : new() { ["text"] = text });

    private static Func<ChatResponse> Keys(string keys) => ScriptedChatClient.Call("press_keys", new() { ["keys"] = keys });

    private static string NewDocumentKeys(DesktopPlatform platform) => platform == DesktopPlatform.MacOS ? "cmd+n" : "ctrl+n";

    /// <summary>Runs the calls, then ends the task, and returns what each call answered.</summary>
    private static async Task<List<string>> Run(FakeEditor editor, DesktopPlatform platform, params Func<ChatResponse>[] calls)
    {
        var model = new ScriptedChatClient([.. calls, ScriptedChatClient.Call("task_failed", new() { ["reason"] = "stop" })]);
        var options = new ComputerUseOptions { Platform = platform, SettleDelay = TimeSpan.Zero, TypingDelay = TimeSpan.Zero };
        var agent = new ComputerUseAgent(editor, new FakeAgentFactory(model), new NoAppsLauncher(), options, focusReader: editor);
        await agent.RunAsync(new ComputerUseTaskRequest { TaskId = "typing", Instructions = "Type in Notepad.", Llm = Llm });
        return model.Requests[^1].SelectMany(m => m.Contents.OfType<FunctionResultContent>())
            .Select(r => r.Result?.ToString() ?? "").ToList();
    }

    [Theory]
    [MemberData(nameof(Platforms))]
    public async Task Typing_a_value_again_is_stopped_and_the_model_is_told_to_replace_it(DesktopPlatform platform)
    {
        var editor = new FakeEditor();
        var answers = await Run(editor, platform, Type("Hello Jenifa!"), Type("Hello Jenifa!"), Type("Hello Jenifa!", clearFirst: true));

        Assert.Equal("Hello Jenifa!", editor.Text); // once, not twice
        Assert.StartsWith("Typed \"Hello Jenifa!\"", answers[0]);
        Assert.StartsWith("Nothing was typed: this field already has \"Hello Jenifa!\". It now reads \"Hello Jenifa!\".", answers[1]);
        Assert.Contains("call type_text with clearFirst=true", answers[1]);
        Assert.StartsWith("Typed \"Hello Jenifa!\"", answers[2]);
    }

    [Fact]
    public async Task A_value_the_application_changed_is_still_recognised_as_typed_before()
    {
        // The application corrected the text as it was typed, so the field no longer holds it as given.
        var editor = new FakeEditor { Autocorrect = t => t.Replace("Jenifa", "Jennifer") };
        var answers = await Run(editor, DesktopPlatform.Windows, Type("Hello Jenifa!"), Type("Hello Jenifa!"));

        Assert.Equal("Hello Jennifer!", editor.Text);
        Assert.Contains("(FlowDesk typed it there earlier in this task). It now reads \"Hello Jennifer!\".", answers[1]);
    }

    [Fact]
    public async Task The_same_call_again_goes_ahead_when_it_is_meant()
    {
        var editor = new FakeEditor();
        var answers = await Run(editor, DesktopPlatform.Windows, Type("ha"), Type("ha"), Type("ha"));

        Assert.StartsWith("Nothing was typed", answers[1]);
        Assert.StartsWith("Typed \"ha\"", answers[2]);
        Assert.Equal("haha", editor.Text);
    }

    [Theory]
    [MemberData(nameof(Platforms))]
    public async Task A_document_that_was_already_there_is_left_alone_and_a_new_one_is_used(DesktopPlatform platform)
    {
        const string theirs = "Meeting notes\nCall Bob about the invoice";
        var editor = new FakeEditor(theirs);
        var answers = await Run(editor, platform,
            Type("Hello Jenifa!"), Type("Hello Jenifa!", clearFirst: true), Keys(NewDocumentKeys(platform)), Type("Hello Jenifa!"));

        Assert.Equal([theirs], editor.Earlier); // their document is untouched
        Assert.Equal("Hello Jenifa!", editor.Text); // the task's text is in the new one

        var newDocument = platform == DesktopPlatform.MacOS ? "(File > New or Cmd+N)" : "(File > New or Ctrl+N)";
        Assert.StartsWith("Nothing was typed: this field already holds text FlowDesk did not type: \"Meeting notes ⏎ Call Bob", answers[0]);
        Assert.Contains($"so it is someone's work. Start a new document for this task first {newDocument}", answers[0]);
        Assert.StartsWith("Nothing was typed: clearFirst would erase this whole document, which FlowDesk did not write", answers[1]);
        Assert.Contains(newDocument, answers[1]);
        Assert.StartsWith("Typed \"Hello Jenifa!\"", answers[3]);
    }

    [Fact]
    public async Task A_field_with_a_value_already_in_it_is_replaced_not_added_to()
    {
        var editor = new FakeEditor("India") { Role = "edit", Name = _ => "Country" };
        var answers = await Run(editor, DesktopPlatform.Windows, Type("France"), Type("France", clearFirst: true));

        Assert.StartsWith("Nothing was typed: this field already holds text FlowDesk did not type: \"India\". To replace it, " +
                          "call type_text with clearFirst=true.", answers[0]);
        Assert.Equal("France", editor.Text); // a short value may be replaced at once
    }

    [Fact]
    public async Task FlowDesk_keeps_adding_to_its_own_text_even_when_the_field_is_renamed()
    {
        // Like an editor whose title gains an asterisk once the document changes.
        var editor = new FakeEditor { Name = text => text.Length == 0 ? "Untitled" : "*Untitled" };
        var answers = await Run(editor, DesktopPlatform.Linux,
            Type("Ada Lovelace, ada@example.com\n"), Type("Alan Turing, alan@example.com\n"), Type("Grace Hopper, grace@example.com\n"));

        Assert.All(answers, a => Assert.StartsWith("Typed", a));
        Assert.Equal("Ada Lovelace, ada@example.com\nAlan Turing, alan@example.com\nGrace Hopper, grace@example.com\n", editor.Text);
    }

    [Fact]
    public async Task Cells_and_unreadable_fields_are_typed_as_asked()
    {
        var cell = new FakeEditor("5") { Role = "cell", Row = 2, Column = 1 };
        Assert.StartsWith("Typed", (await Run(cell, DesktopPlatform.Windows, Type("5")))[0]);

        var unreadable = new FakeEditor("Meeting notes\nCall Bob", readable: false);
        var answers = await Run(unreadable, DesktopPlatform.Windows, Type("x1"), Type("x1"));
        Assert.All(answers, a => Assert.StartsWith("Typed", a));
    }
}
