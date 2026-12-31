using FlowDesk.Agent.Tools;
using FlowDesk.Contracts;
using Microsoft.Extensions.AI;

namespace FlowDesk.Agent.Tests;

/// <summary>Tasks that ask what something says: the notes stay, and an address replaces the one in the address bar.</summary>
public class ReadingTaskTests
{
    [Theory]
    [InlineData("about:blank", "https://mail.example.org/inbox", true)]
    [InlineData("about:blank", "mail.example.org", true)]
    [InlineData("shop.example.org/list?page=2", "https://shop.example.org/", true)]
    [InlineData("https://shop.example.org/list", "example.net/help", true)]
    [InlineData("example.org:8443/a", "http://example.org/b", true)]
    [InlineData("old report.xlsx", "https://example.org/", false)]
    [InlineData("report.xlsx", "totals.xlsx", false)]
    [InlineData("robin.hart@example.org", "https://example.org/", false)]
    [InlineData("https://example.org/", "Meeting with Robin", false)]
    [InlineData("", "https://example.org/", false)]
    public void An_address_replaces_another_address_only(string held, string typed, bool replaces) =>
        Assert.Equal(replaces, ComputerTools.IsAddressOverAddress(held, typed));

    private static ComputerUseTaskRequest Request => new()
    {
        TaskId = "read-1", Instructions = "Read the first 2 mails and tell me who sent each one.",
        Llm = new LlmSettings { Provider = LlmProviders.OpenAICompatible, Model = "test-model", ApiKey = "", Endpoint = "http://model-server:11434/v1" },
    };

    private static Func<ChatResponse> Note(string what) => ScriptedChatClient.Call("note_found", new() { ["what"] = what });
    private static Func<ChatResponse> Look => ScriptedChatClient.Call("wait", new() { ["seconds"] = 0 });

    private static IEnumerable<string> Texts(IEnumerable<ChatMessage> messages) =>
        messages.SelectMany(m => m.Contents.OfType<TextContent>()).Select(t => t.Text);

    [Fact]
    public async Task What_the_model_noted_stays_with_every_screenshot_and_goes_to_the_final_check()
    {
        var model = new ScriptedChatClient(Note("Mail 1: from Robin Hart"), Look, Look, Look, Look, Look, Look, Look,
            Note("Mail 2: from Sam Reed"), Look,
            ScriptedChatClient.Call("task_complete", new() { ["summary"] = "Robin Hart sent the first and Sam Reed the second." }));
        var checker = new ScriptedChatClient(ScriptedChatClient.Say("CONFIRMED"));
        var progress = new List<TaskProgress>();
        var agent = new ComputerUseAgent(new FakeComputer(), new FakeAgentFactory(model, checker), new FakeLauncher(),
            new ComputerUseOptions { SettleDelay = TimeSpan.Zero, TypingDelay = TimeSpan.Zero });

        var result = await agent.RunAsync(Request, new SyncProgress<TaskProgress>(progress.Add));

        Assert.Equal(TaskOutcome.Succeeded, result.Outcome);
        Assert.Contains(progress, p => p.Message == "Noted: Mail 1: from Robin Hart");
        // Once, with the latest screenshot, however many steps ago it was noted.
        var last = Texts(model.Requests[^1]).ToList();
        Assert.Equal("What you have noted so far:\n- Mail 1: from Robin Hart\n- Mail 2: from Sam Reed",
            Assert.Single(last, t => t.StartsWith("What you have noted so far:", StringComparison.Ordinal)));
        Assert.Contains(Texts(checker.Requests[0]), t => t.Contains("What the agent noted while reading\n- Mail 1: from Robin Hart"));
    }

    [Fact]
    public async Task The_same_thing_is_noted_once()
    {
        var model = new ScriptedChatClient(Note("Tower: 114 steps"), Note("tower: 114 steps"), Look,
            ScriptedChatClient.Call("task_complete", new() { ["summary"] = "114 steps." }));
        await new ComputerUseAgent(new FakeComputer(), new FakeAgentFactory(model), new FakeLauncher(),
            new ComputerUseOptions { SettleDelay = TimeSpan.Zero, TypingDelay = TimeSpan.Zero }).RunAsync(Request);
        Assert.Contains("What you have noted so far:\n- Tower: 114 steps", Texts(model.Requests[^1]));
    }

    [Fact]
    public async Task The_model_and_the_data_check_know_what_day_it_is()
    {
        var day = "Today is " + DateTime.Now.ToString("dddd, d MMMM yyyy", System.Globalization.CultureInfo.InvariantCulture);
        var model = new ScriptedChatClient(ScriptedChatClient.Call("task_failed", new() { ["reason"] = "stop" }));
        await new ComputerUseAgent(new FakeComputer(), new FakeAgentFactory(model), new FakeLauncher(), new ComputerUseOptions()).RunAsync(Request);
        Assert.Contains(Texts(model.Requests[0]), t => t.Contains(day));
    }
}
