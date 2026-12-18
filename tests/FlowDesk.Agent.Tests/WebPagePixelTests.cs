using FlowDesk.Agent.Tools;
using FlowDesk.Contracts;
using Microsoft.Extensions.AI;

namespace FlowDesk.Agent.Tests;

/// <summary>
/// "On web pages: Pixels": a window showing a web page gets the screenshot and its text instead of its control list.
/// Every other window, and every window with the default setting, keeps its control list.
/// </summary>
public class WebPagePixelTests
{
    private static ComputerUseOptions Fast() => new() { SettleDelay = TimeSpan.Zero, TypingDelay = TimeSpan.Zero, CheckDataFirst = false };

    private static ComputerUseTaskRequest Request(string? webPages) => new()
    {
        TaskId = "web", Instructions = "Search for abc on the page.",
        Llm = new LlmSettings { Provider = LlmProviders.OpenAICompatible, Model = "test-model", ApiKey = "", WebPages = webPages },
    };

    private static ScreenTextReader PageText() =>
        new(new FakeTextEngine((_, _, _) => [FakeTextEngine.Line("Search", 40, 40, 120, 24), FakeTextEngine.Line("Category", 40, 100, 160, 24)]));

    private static async Task<(ScriptedChatClient Model, FakeAgentFactory Factory, TaskResult Result)> Run(FakeUiAutomation ui, string? webPages,
        ScreenTextReader? text, params Func<ChatResponse>[] steps)
    {
        var model = new ScriptedChatClient([.. steps, ScriptedChatClient.Call("task_complete", new() { ["summary"] = "Done." })]);
        var factory = new FakeAgentFactory(model);
        var agent = new ComputerUseAgent(new FakeComputer(1280, 800), factory, new NoAppsLauncher(), Fast(), uiAutomation: ui, screenText: text);
        var result = await agent.RunAsync(Request(webPages));
        return (model, factory, result);
    }

    private static string Seen(ScriptedChatClient model, int request = 0) =>
        string.Join("\n", model.Requests[request].SelectMany(m => m.Contents.OfType<TextContent>()).Select(c => c.Text));

    [Fact]
    public async Task A_web_page_gets_its_text_to_aim_at_instead_of_its_control_list()
    {
        var ui = new FakeUiAutomation { WebPage = true };
        var (model, factory, result) = await Run(ui, WebPageModes.Pixels, PageText());

        Assert.Equal(TaskOutcome.Succeeded, result.Outcome);
        var seen = Seen(model);
        Assert.DoesNotContain(UiControlList.Heading, seen);
        Assert.Contains("a web page: no control list is given for it, so FlowDesk read its text to help you aim", seen);
        Assert.Contains("Search", seen);
        Assert.Equal(0, ui.Snapshots); // the page's controls are not even read
        Assert.Contains("On a web page", factory.Options!.ChatOptions!.Instructions);
    }

    [Fact]
    public async Task Control_tools_on_a_web_page_say_there_is_no_list_and_do_nothing()
    {
        var ui = new FakeUiAutomation { WebPage = true };
        var (model, _, _) = await Run(ui, WebPageModes.Pixels, PageText(),
            ScriptedChatClient.Call("set_field", new() { ["control"] = 1, ["text"] = "abc" }));

        Assert.Empty(ui.Calls);
        var answer = model.Requests[1].SelectMany(m => m.Contents.OfType<FunctionResultContent>()).Single().Result?.ToString();
        Assert.Contains("No control list", answer);
    }

    [Fact]
    public async Task A_web_page_whose_text_cannot_be_read_is_still_said_to_be_one()
    {
        var (model, _, _) = await Run(new FakeUiAutomation { WebPage = true }, WebPageModes.Pixels, null);

        var seen = Seen(model);
        Assert.Contains(ComputerTools.WebPageWithoutText, seen);
        Assert.DoesNotContain(UiControlList.Heading, seen);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(null)] // the window could not tell
    public async Task Other_windows_keep_their_control_list(bool? webPage)
    {
        var ui = new FakeUiAutomation { WebPage = webPage };
        var (model, _, _) = await Run(ui, WebPageModes.Pixels, PageText());

        Assert.Contains(UiControlList.Heading, Seen(model));
        Assert.True(ui.Snapshots > 0);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("controls")]
    [InlineData("sparkles")]
    public async Task By_default_web_pages_keep_their_control_list_and_nobody_asks(string? setting)
    {
        var ui = new FakeUiAutomation { WebPage = true };
        var (model, factory, _) = await Run(ui, setting, PageText());

        Assert.Contains(UiControlList.Heading, Seen(model));
        Assert.Equal(0, ui.WebPageLooks);
        Assert.DoesNotContain("On a web page", factory.Options!.ChatOptions!.Instructions);
    }

    [Fact]
    public void A_page_counts_when_it_fills_most_of_its_window()
    {
        var window = new ScreenRect(0, 0, 1200, 800);
        Assert.True(WebPageWindows.Fills(new ScreenRect(0, 120, 1200, 680), window));
        Assert.False(WebPageWindows.Fills(new ScreenRect(800, 500, 300, 200), window)); // a small web view in an application
        Assert.False(WebPageWindows.Fills(new ScreenRect(0, 0, 0, 0), window));
        Assert.Equal(WebPageModes.Pixels, WebPageModes.Normalize(" PIXELS "));
        Assert.Equal(WebPageModes.Controls, WebPageModes.Normalize(null));
    }
}
