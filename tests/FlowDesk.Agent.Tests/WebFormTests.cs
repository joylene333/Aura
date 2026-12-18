using System.Text.Json;
using FlowDesk.Agent.Linux;
using FlowDesk.Agent.Tools;
using FlowDesk.Contracts;
using Microsoft.Extensions.AI;

namespace FlowDesk.Agent.Tests;

/// <summary>
/// Web forms, on Windows, a Mac and Linux: fill_form fills what it can and says what it skipped, a click that lands on
/// the page beside a field is caught, the same refused call twice ends the step, and a model's loosely typed arguments
/// are taken as meant.
/// </summary>
public class WebFormTests
{
    public static TheoryData<DesktopPlatform> Platforms => [DesktopPlatform.Windows, DesktopPlatform.MacOS, DesktopPlatform.Linux];

    private static LlmSettings Llm => new() { Provider = LlmProviders.OpenAICompatible, Model = "test-model", ApiKey = "" };

    private static Dictionary<string, object?> At(int field, object? value) => new()
    {
        ["x"] = FakeForm.Boxes[field].Left + 20, ["y"] = FakeForm.Boxes[field].Top + 15, ["value"] = value,
    };

    private static Func<ChatResponse> Fill(params Dictionary<string, object?>[] fields) =>
        ScriptedChatClient.Call("fill_form", new() { ["fields"] = fields });

    private static Func<ChatResponse> Stop => ScriptedChatClient.Call("task_failed", new() { ["reason"] = "stop" });

    private static async Task<(TaskResult Result, List<string> Answers, ScriptedChatClient Model)> Go(
        FakeForm form, DesktopPlatform platform, Func<ChatResponse>[] calls, IUiAutomation? ui = null)
    {
        var model = new ScriptedChatClient(calls);
        var options = new ComputerUseOptions { Platform = platform, SettleDelay = TimeSpan.Zero, TypingDelay = TimeSpan.Zero };
        var agent = new ComputerUseAgent(form, new FakeAgentFactory(model), new NoAppsLauncher(), options, uiAutomation: ui, focusReader: form);
        var result = await agent.RunAsync(new ComputerUseTaskRequest { TaskId = "web", Instructions = "Fill the form with test data.", Llm = Llm });
        var answers = model.Requests.SelectMany(r => r).SelectMany(m => m.Contents.OfType<FunctionResultContent>())
            .DistinctBy(c => c.CallId).Select(c => c.Result?.ToString() ?? "").ToList();
        return (result, answers, model);
    }

    [Theory]
    [MemberData(nameof(Platforms))]
    public async Task A_field_without_a_value_is_skipped_and_the_others_are_filled(DesktopPlatform platform)
    {
        var form = new FakeForm();
        var noValue = At(1, null);
        noValue.Remove("value");
        var (_, answers, _) = await Go(form, platform, [Fill(At(0, "Ada"), noValue, At(2, 5000)), Stop]);

        Assert.Equal(["Ada", "", "5000"], form.Values); // a number for a text field is entered as text
        Assert.StartsWith("Filled 2 of 2 fields.", answers[0]);
        Assert.Contains("1. (120, 115) = \"Ada\".", answers[0]);
        Assert.Contains("3. (120, 315) = \"5000\".", answers[0]);
        Assert.Contains("2. Skipped (120, 215): the call gave it no value.", answers[0]);
    }

    [Fact]
    public async Task A_call_with_nothing_to_fill_says_why_for_each_field()
    {
        var form = new FakeForm();
        var noValue = At(1, null);
        noValue.Remove("value");
        var (_, answers, _) = await Go(form, DesktopPlatform.Windows, [Fill(noValue, new() { ["x"] = 120, ["y"] = 315, ["checked"] = true }), Stop]);

        Assert.Equal(["", "", ""], form.Values);
        Assert.StartsWith("Nothing was filled:\n1. Skipped (120, 215): the call gave it no value.", answers[0]);
        Assert.Contains("2. Skipped (120, 315): checked and option work for a field given by its number", answers[0]);
    }

    [Fact]
    public async Task The_same_refused_call_twice_ends_the_step_with_a_new_screenshot()
    {
        var form = new FakeForm();
        var noValue = At(1, null);
        noValue.Remove("value");
        var (result, answers, model) = await Go(form, DesktopPlatform.Windows, [Fill(noValue), Fill(noValue), Stop]);

        Assert.StartsWith("Nothing was filled:", answers[0]);
        Assert.DoesNotContain("same answer", answers[0]);
        Assert.Contains("This is the same answer as for your last fill_form call: calling it the same way again will not work.", answers[1]);
        Assert.EndsWith("A new screenshot follows.", answers[1]);
        Assert.Equal(TaskOutcome.Failed, result.Outcome);
        // The second refusal ended the step: the model saw a new screenshot before its next call.
        Assert.Contains(model.Requests[^1].SelectMany(m => m.Contents), c => c is DataContent);
    }

    [Theory]
    [MemberData(nameof(Platforms))]
    public async Task Check_boxes_and_drop_downs_given_by_number_are_set_and_aliases_are_understood(DesktopPlatform platform)
    {
        var form = new FakeForm();
        var ui = new FakeUiAutomation();
        var (_, answers, _) = await Go(form, platform,
        [
            Fill(new() { ["control"] = "3", ["checked"] = "yes" }, new() { ["id"] = 4, ["option"] = "Japan" }, new() { ["control"] = 1, ["text"] = 42 }),
            Stop,
        ], ui);

        Assert.Equal(["check 3 True", "select 4 Japan", "set 1 42"], ui.Calls);
        Assert.StartsWith("Filled 3 of 3 fields.", answers[0]);
    }

    [Fact]
    public async Task A_check_box_that_cannot_be_set_is_reported_and_not_counted()
    {
        var form = new FakeForm();
        var ui = new FakeUiAutomation { Result = call => call.StartsWith("check", StringComparison.Ordinal) ? UiActionResult.NotSupported("no") : UiActionResult.Done("Set " + call) };
        var (_, answers, _) = await Go(form, DesktopPlatform.Windows,
            [Fill(new() { ["control"] = 3, ["checked"] = true }, new() { ["control"] = 1, ["value"] = "Acme" }), Stop], ui);

        Assert.StartsWith("Filled 1 of 2 fields.", answers[0]);
        Assert.Contains("1. Not set [3] CheckBox \"Active\": no Click it instead.", answers[0]);
        Assert.Contains("set 1 Acme", ui.Calls);
    }

    [Theory]
    [MemberData(nameof(Platforms))]
    public async Task A_click_on_the_page_beside_a_field_types_nothing_until_asked_again(DesktopPlatform platform)
    {
        var form = new FakeForm { OnWebPage = true };
        var label = new Dictionary<string, object?> { ["text"] = "Ada", ["x"] = 40, ["y"] = 115, ["clearFirst"] = true };
        var (result, answers, _) = await Go(form, platform,
        [
            ScriptedChatClient.Call("type_text", label),
            Fill(new Dictionary<string, object?> { ["x"] = 40, ["y"] = 215, ["value"] = "Lovelace" }),
            ScriptedChatClient.Call("type_text", label),
            Stop,
        ]);

        Assert.StartsWith("Nothing was typed: the click at (40, 115) did not put the cursor in a text field", answers[0]);
        Assert.Contains("Click inside the field's box, which is usually right of or below its label", answers[0]);
        Assert.Contains("1. Not filled at (40, 215): the click at (40, 215) did not put the cursor in a text field", answers[1]);
        Assert.StartsWith("Typed \"Ada\"", answers[2]); // asked again: typed to the page, as for a game
        Assert.Equal(["", "", ""], form.Values);
        Assert.DoesNotContain(form.Keys, k => k.Contains(VirtualKey.A)); // the page's text was never selected
        // FlowDesk's own clicks are not taken for the person moving the mouse.
        Assert.Equal(TaskOutcome.Failed, result.Outcome);
    }

    [Fact]
    public void Loose_arguments_are_fitted_to_the_schema()
    {
        using var schema = JsonDocument.Parse("""
            {"type":"object","properties":{
              "x":{"type":"integer"},
              "ok":{"type":"boolean"},
              "fields":{"type":"array","items":{"type":"object","properties":{
                "control":{"type":["integer","null"]},"value":{"type":["string","null"]},"checked":{"type":["boolean","null"]},"option":{"type":["string","null"]}}}}}}
            """);
        var arguments = new AIFunctionArguments
        {
            ["x"] = JsonSerializer.SerializeToElement("42"),
            ["ok"] = JsonSerializer.SerializeToElement("no"),
            ["fields"] = JsonSerializer.SerializeToElement(new object[]
            {
                new Dictionary<string, object> { ["id"] = "3", ["text"] = 12.5, ["tick"] = "checked" },
                new Dictionary<string, object> { ["control"] = 4, ["choice"] = "Japan", ["value"] = true },
            }),
        };
        ToolCalls.Coerce(schema.RootElement, arguments);

        Assert.Equal(42, ((JsonElement)arguments["x"]!).GetInt64());
        Assert.False(((JsonElement)arguments["ok"]!).GetBoolean());
        var fields = ((JsonElement)arguments["fields"]!).EnumerateArray().ToList();
        static string Fields(JsonElement e) => string.Join(",", e.EnumerateObject().OrderBy(p => p.Name).Select(p => $"{p.Name}={p.Value.GetRawText()}"));
        Assert.Equal("checked=true,control=3,value=\"12.5\"", Fields(fields[0]));
        Assert.Equal("control=4,option=\"Japan\",value=\"true\"", Fields(fields[1]));
    }

    [Fact]
    public void Fields_are_named_by_the_text_on_their_left_or_just_above()
    {
        var first = Field(1, new ScreenRect(150, 100, 200, 30));
        var last = Field(2, new ScreenRect(500, 100, 200, 30));
        var below = Field(3, new ScreenRect(150, 200, 200, 30));
        var named = Field(4, new ScreenRect(500, 200, 200, 30), "Phone");
        var button = new UiControl(5, "Button", "", null, null, false, true, false, false, null, new ScreenRect(150, 300, 80, 30), UiControlAbilities.Invoke, 1);
        UiControlLists.Label[] labels =
        [
            new("First Name:", new ScreenRect(40, 105, 90, 20)),
            new("Last Name *", new ScreenRect(380, 105, 90, 20)),
            new("Address", new ScreenRect(150, 175, 80, 20)), // above its field
            new("Fax", new ScreenRect(380, 205, 90, 20)),
            new("Send", new ScreenRect(380, 305, 90, 20)),
        ];
        var (kept, truncated) = UiControlLists.Prepare([button, first, last, below, named], labels, 4);

        Assert.True(truncated);
        Assert.Equal(["First Name", "Last Name", "Address", "Phone"], kept.Select(k => k.Control.Name)); // fields first, named
        Assert.Equal([1, 2, 3, 4], kept.Select(k => k.Control.Id)); // numbered again from 1
        Assert.Equal([1, 2, 3, 4], kept.Select(k => k.ReadId));
    }

    private static UiControl Field(int id, ScreenRect bounds, string name = "") =>
        new(id, "Edit", name, null, "", false, true, false, false, null, bounds, UiControlAbilities.SetValue, 1);

    [Fact]
    public async Task Text_is_read_the_other_way_when_the_first_engine_cannot_start()
    {
        var calls = new List<string>();
        var first = new ThrowingEngine(() => { calls.Add("first"); throw new DllNotFoundException("no WinRT"); });
        var second = new ThrowingEngine(() => { calls.Add("second"); return [new TextLine("Total", new ScreenRect(0, 0, 10, 10), [])]; });
        var engine = new FallbackEngine(first, second);

        Assert.Equal("Total", (await engine.RecognizeAsync("a.png", default)).Single().Text);
        Assert.Equal("Total", (await engine.RecognizeAsync("b.png", default)).Single().Text);
        Assert.Equal(["first", "second", "second"], calls);
    }

    [Fact]
    public async Task A_picture_the_first_engine_cannot_read_is_not_a_reason_to_switch()
    {
        var engine = new FallbackEngine(new ThrowingEngine(() => throw new InvalidOperationException("bad picture")),
            new ThrowingEngine(() => throw new Xunit.Sdk.XunitException("should not be used")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.RecognizeAsync("a.png", default));
    }

    private sealed class ThrowingEngine(Func<IReadOnlyList<TextLine>> read) : ITextEngine
    {
        public string? Problem => null;
        public Task<IReadOnlyList<TextLine>> RecognizeAsync(string pngPath, CancellationToken cancellationToken) => Task.FromResult(read());
    }

    [Fact]
    public void Chromium_programs_are_known_by_their_engine_files_wherever_they_are_linked_from()
    {
        var root = Path.Combine(Path.GetTempPath(), $"flowdesk-chromium-{Guid.NewGuid():N}");
        var browser = Path.Combine(root, "opt", "browser");
        var plain = Path.Combine(root, "opt", "editor");
        var bin = Path.Combine(root, "bin");
        try
        {
            foreach (var dir in new[] { browser, plain, bin }) Directory.CreateDirectory(dir);
            foreach (var file in new[] { "icudtl.dat", "resources.pak", "v8_context_snapshot.bin", "browser" }) File.WriteAllText(Path.Combine(browser, file), "");
            File.WriteAllText(Path.Combine(plain, "editor"), "");
            File.CreateSymbolicLink(Path.Combine(bin, "web-browser"), Path.Combine(browser, "browser"));
            File.CreateSymbolicLink(Path.Combine(bin, "text-editor"), Path.Combine(plain, "editor"));

            Assert.True(ChromiumPrograms.Is(Path.Combine(browser, "browser")));
            Assert.True(ChromiumPrograms.Is("web-browser", bin));
            Assert.False(ChromiumPrograms.Is("text-editor", bin));
            Assert.False(ChromiumPrograms.Is("missing", bin));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("https://www.example.com/form", true)]
    [InlineData("file:///home/me/form.html", true)]
    [InlineData("about:blank", true)]
    [InlineData("Hello there", false)]
    [InlineData("www.example.com", false)]
    [InlineData("C:\\Users\\me", false)]
    [InlineData(null, false)]
    public void A_page_address_is_told_from_text(string? value, bool address) => Assert.Equal(address, WebPage.IsAddress(value));
}
