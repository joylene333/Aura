using FlowDesk.Contracts;
using Microsoft.Extensions.AI;

namespace FlowDesk.Agent.Tests;

/// <summary>
/// A form whose fields take no value through accessibility (as in some browsers), so FlowDesk types into them. A bar
/// that stays on top of the page covers the first field: a click at its centre lands on the bar's link. The fields can
/// be given the keyboard focus directly unless told otherwise.
/// </summary>
internal sealed class CoveredForm : IComputer, IFocusReader, IUiAutomation
{
    private readonly FakeComputer _screen = new(1280, 800);
    private bool _selected;
    private int _focused = -1;  // a field's index, or -1
    private bool _onBarLink;
    private bool _onPage;

    public static readonly ScreenRect Bar = new(0, 80, 1280, 60);
    public static readonly ScreenRect[] Boxes = [new(100, 100, 400, 30), new(100, 200, 400, 30), new(100, 300, 400, 30)];
    public string[] Names { get; } = ["Full name", "Pass code", "Town"];
    public string[] Values { get; } = ["", "", ""];

    /// <summary>Whether a field takes the focus without the mouse.</summary>
    public bool TakesFocus { get; set; } = true;
    /// <summary>A click on a field that does not land on the bar leaves the focus on the page (something unseen covers it).</summary>
    public bool ClicksMissTheFields { get; set; }
    /// <summary>A click on any field puts the focus in this field instead, which cannot say where it is.</summary>
    public int? ClicksLandIn { get; set; }
    private bool _boundsUnknown;

    public List<ScreenPoint> Clicks { get; } = [];
    public List<string> Focused { get; } = [];
    public int LinksFollowed { get; private set; }

    public ScreenSize GetScreenSize() => _screen.GetScreenSize();
    public RawScreenshot CaptureScreen() => _screen.CaptureScreen();
    public ScreenPoint GetCursorPosition() => _screen.GetCursorPosition();
    public void MoveMouse(ScreenPoint point) => _screen.MoveMouse(point);
    public void Drag(ScreenPoint from, ScreenPoint to) => _screen.Drag(from, to);
    public void Scroll(ScreenPoint point, int vertical, int horizontal) => _screen.Scroll(point, vertical, horizontal);

    public void Click(ScreenPoint point, MouseButton button, int clickCount)
    {
        _screen.Click(point, button, clickCount);
        Clicks.Add(point);
        _selected = false;
        _focused = -1;
        _onBarLink = _onPage = _boundsUnknown = false;
        if (In(Bar, point))
        {
            _onBarLink = true;
            LinksFollowed++;
            return;
        }
        var field = Array.FindIndex(Boxes, b => In(b, point));
        if (field < 0 || ClicksMissTheFields) _onPage = true;
        else if (ClicksLandIn is { } other) (_focused, _boundsUnknown) = (other, true);
        else _focused = field;
    }

    public List<IReadOnlyList<VirtualKey>> Keys { get; } = [];

    public void PressKeys(IReadOnlyList<VirtualKey> chord)
    {
        Keys.Add(chord);
        _screen.PressKeys(chord);
        if (chord.Contains(VirtualKey.A) && (chord.Contains(VirtualKey.Control) || chord.Contains(VirtualKey.LeftWindows))) _selected = true;
    }

    public string TypedElsewhere { get; private set; } = "";

    public void TypeText(string text, TimeSpan delay)
    {
        _screen.TypeText(text, delay);
        if (_focused < 0)
        {
            TypedElsewhere += text;
            return;
        }
        Values[_focused] = _selected ? text : Values[_focused] + text;
        _selected = false;
    }

    public FocusedControl? Read(TimeSpan timeout) =>
        _focused >= 0 ? new FocusedControl(42, "edit", Names[_focused], _focused == 1 ? null : Values[_focused], IsPassword: _focused == 1, Bounds: _boundsUnknown ? null : Boxes[_focused])
        : _onBarLink ? new FocusedControl(42, "link", "Home", null, Bounds: Bar)
        : _onPage ? new FocusedControl(42, "document", "Form", "https://forms.example.com/sign-up", IsWebPage: true)
        : null;

    public UiSnapshot? Snapshot(TimeSpan timeout) => new("Sign up - Browser", 42,
    [
        FakeUiAutomation.Control(1, "Edit", Names[0], Boxes[0], UiControlAbilities.SetValue, value: Values[0]),
        FakeUiAutomation.Control(2, "Edit", Names[1], Boxes[1], UiControlAbilities.SetValue, password: true),
        FakeUiAutomation.Control(3, "Edit", Names[2], Boxes[2], UiControlAbilities.SetValue, value: Values[2]),
    ], Truncated: false);

    public UiActionResult SetValue(int controlId, string text) => UiActionResult.NotSupported($"[{controlId}] takes no value directly.");
    public UiActionResult Press(int controlId) => UiActionResult.NotSupported("no");
    public UiActionResult SetChecked(int controlId, bool isChecked) => UiActionResult.NotSupported("no");
    public UiActionResult SelectOption(int controlId, string option) => UiActionResult.NotSupported("no");

    public UiActionResult Focus(int controlId)
    {
        if (!TakesFocus) return UiActionResult.NotSupported($"[{controlId}] cannot be given the focus directly.");
        Focused.Add(Names[controlId - 1]);
        _focused = controlId - 1;
        _onBarLink = _onPage = false;
        _selected = false;
        return UiActionResult.Done($"Focused [{controlId}]");
    }

    private static bool In(ScreenRect box, ScreenPoint point) =>
        point.X >= box.Left && point.X < box.Left + box.Width && point.Y >= box.Top && point.Y < box.Top + box.Height;
}

/// <summary>
/// Before typing into a field from the control list, FlowDesk puts the focus there without the mouse when it can, falls
/// back to a click when it cannot, and types nothing when the focus is plainly somewhere else. The same on Windows, a Mac
/// and Linux.
/// </summary>
public class FocusBeforeTypingTests
{
    public static TheoryData<DesktopPlatform> Platforms => [DesktopPlatform.Windows, DesktopPlatform.MacOS, DesktopPlatform.Linux];

    private static Dictionary<string, object?> Field(int control, string value) => new() { ["control"] = control, ["value"] = value };

    private static async Task<List<string>> Go(CoveredForm form, DesktopPlatform platform, params Func<ChatResponse>[] calls)
    {
        var model = new ScriptedChatClient([.. calls, ScriptedChatClient.Call("task_failed", new() { ["reason"] = "stop" })]);
        var options = new ComputerUseOptions { Platform = platform, SettleDelay = TimeSpan.Zero, TypingDelay = TimeSpan.Zero };
        var agent = new ComputerUseAgent(form, new FakeAgentFactory(model), new NoAppsLauncher(), options, uiAutomation: form, focusReader: form);
        await agent.RunAsync(new ComputerUseTaskRequest
        {
            TaskId = "focus", Instructions = "Fill the form with test data.",
            Llm = new LlmSettings { Provider = LlmProviders.OpenAICompatible, Model = "test-model", ApiKey = "" },
        });
        return model.Requests.SelectMany(r => r).SelectMany(m => m.Contents.OfType<FunctionResultContent>())
            .DistinctBy(c => c.CallId).Select(c => c.Result?.ToString() ?? "").ToList();
    }

    [Theory]
    [MemberData(nameof(Platforms))]
    public async Task Fields_that_take_the_focus_are_filled_without_a_click_even_when_covered(DesktopPlatform platform)
    {
        var form = new CoveredForm();
        var answers = await Go(form, platform,
            ScriptedChatClient.Call("fill_form", new() { ["fields"] = new[] { Field(1, "Ada Example"), Field(2, "test-code-1"), Field(3, "Springfield") } }));

        Assert.StartsWith("Filled 3 of 3 fields.", answers[0]);
        Assert.Equal(["Ada Example", "test-code-1", "Springfield"], form.Values);
        Assert.Equal(["Full name", "Pass code", "Town"], form.Focused);
        Assert.Empty(form.Clicks);
        Assert.Equal(0, form.LinksFollowed);
        Assert.Equal("", form.TypedElsewhere);
    }

    [Theory]
    [MemberData(nameof(Platforms))]
    public async Task Without_direct_focus_a_click_still_fills_an_uncovered_field(DesktopPlatform platform)
    {
        var form = new CoveredForm { TakesFocus = false };
        var answers = await Go(form, platform, ScriptedChatClient.Call("fill_form", new() { ["fields"] = new[] { Field(3, "Springfield") } }));

        Assert.StartsWith("Filled 1 of 1 field.", answers[0]);
        Assert.Equal("Springfield", form.Values[2]);
        Assert.Equal([Boxes(2).Center], form.Clicks);
    }

    [Theory]
    [MemberData(nameof(Platforms))]
    public async Task A_click_that_lands_on_what_covers_the_field_types_nothing(DesktopPlatform platform)
    {
        var form = new CoveredForm { TakesFocus = false };
        var answers = await Go(form, platform,
            ScriptedChatClient.Call("fill_form", new() { ["fields"] = new[] { Field(1, "Ada Example"), Field(3, "Springfield") } }));

        // The form stops at that field: what covers it may have taken the page elsewhere.
        Assert.StartsWith("Filled 0 of 2 fields.", answers[0]);
        Assert.Contains("1. Not filled [1] Edit \"Full name\": the click did not reach the field: the keyboard focus is in another control", answers[0]);
        Assert.Contains("FlowDesk stopped at that field", answers[0]);
        Assert.Equal(["", "", ""], form.Values);
        Assert.Equal("", form.TypedElsewhere);
        Assert.DoesNotContain(form.Keys.Take(1), k => k.Contains(VirtualKey.A)); // the bar's text was not selected either
    }

    [Theory]
    [MemberData(nameof(Platforms))]
    public async Task A_click_that_leaves_the_focus_on_the_page_types_nothing(DesktopPlatform platform)
    {
        var form = new CoveredForm { TakesFocus = false, ClicksMissTheFields = true };
        var answers = await Go(form, platform, ScriptedChatClient.Call("set_field", new() { ["control"] = 3, ["text"] = "Springfield" }));

        Assert.Contains("Nothing was typed into [3]: the keyboard focus is on the page, not in the field", answers[0]);
        Assert.Equal(["", "", ""], form.Values);
        Assert.Equal("", form.TypedElsewhere);
    }

    [Theory]
    [MemberData(nameof(Platforms))]
    public async Task A_password_is_typed_only_when_the_focus_is_in_a_password_field(DesktopPlatform platform)
    {
        // The click on the pass code field puts the focus in another field: the secret must not go there.
        var form = new CoveredForm { TakesFocus = false, ClicksLandIn = 2 };
        var answers = await Go(form, platform, ScriptedChatClient.Call("fill_form", new() { ["fields"] = new[] { Field(2, "test-code-1") } }));

        Assert.StartsWith("Filled 0 of 1 field.", answers[0]);
        Assert.Contains("the keyboard focus is not in a password field, so the password was not typed anywhere", answers[0]);
        Assert.Equal(["", "", ""], form.Values);
        Assert.DoesNotContain("test-code-1", form.TypedElsewhere);
        Assert.DoesNotContain("test-code-1", string.Join("\n", answers));
    }

    private static ScreenRect Boxes(int index) => CoveredForm.Boxes[index];
}
