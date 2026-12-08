using System.Text.Json;
using FlowDesk.Contracts;
using Microsoft.Extensions.AI;

namespace FlowDesk.Agent.Tests;

/// <summary>
/// The rules for spreadsheets and calculated values, and the strict completion check: the same on Windows, a Mac
/// and Linux, in each one's wording.
/// </summary>
public class SpreadsheetRulesTests
{
    public static TheoryData<DesktopPlatform> Platforms => [DesktopPlatform.Windows, DesktopPlatform.MacOS, DesktopPlatform.Linux];

    private static string Prompt(DesktopPlatform platform, bool canAskUser = true) =>
        SystemPrompt.Build(new ScreenSize(1280, 800), new ApplicationCatalog(new FakeLauncher()), canAskUser: canAskUser,
            windowLimit: ["Excel"], canSwitch: true, platform: platform);

    [Theory]
    [MemberData(nameof(Platforms))]
    public void Cells_are_reached_by_address_and_checked_on_every_platform(DesktopPlatform platform)
    {
        var prompt = Prompt(platform);
        Assert.Contains("Spreadsheets and tables (Excel, LibreOffice Calc, Numbers", prompt);
        Assert.Contains("Go to a cell by its address instead of clicking", prompt);
        Assert.Contains("(the Name Box, left of the\n  formula bar)", prompt);
        Assert.Contains("Go To command", prompt);
        Assert.Contains("check that the address box", prompt);
        Assert.Contains("right row and column, exactly as given", prompt);
    }

    [Theory]
    [MemberData(nameof(Platforms))]
    public void Values_spreadsheets_would_change_are_typed_with_an_apostrophe_on_every_platform(DesktopPlatform platform)
    {
        var prompt = Prompt(platform);
        Assert.Contains("Leading zeros (00123)", prompt);
        Assert.Contains("longer than 15\n  digits", prompt);
        Assert.Contains("look like dates", prompt);
        Assert.Contains("type an apostrophe first ('00123)", prompt);
        Assert.Contains("set the cell's format to Text", prompt);
    }

    [Theory]
    [MemberData(nameof(Platforms))]
    public void Calculated_values_are_formulas_and_never_worked_out_by_the_agent_on_every_platform(DesktopPlatform platform)
    {
        Assert.Contains("Never work out a number yourself to enter it", Prompt(platform));
        Assert.Contains("=SUM(B2:B10)", Prompt(platform));
        Assert.Contains("value that has to be calculated, ask the user for it.", Prompt(platform, canAskUser: true));
        Assert.Contains("call task_failed and say which value is missing.", Prompt(platform, canAskUser: false));
    }

    [Fact]
    public void Each_platform_keeps_its_own_wording_in_the_new_rules()
    {
        var mac = Prompt(DesktopPlatform.MacOS);
        Assert.DoesNotContain("Ctrl+", mac);
        Assert.DoesNotContain("Windows computer", mac);
        var linux = Prompt(DesktopPlatform.Linux);
        Assert.Contains("operates a Linux computer", linux);
        Assert.DoesNotContain("Windows computer", linux);
        Assert.DoesNotContain("Cmd", linux);
    }

    [Theory]
    [InlineData(DesktopPlatform.Windows, "operated a Windows computer")]
    [InlineData(DesktopPlatform.MacOS, "operated a Mac")]
    [InlineData(DesktopPlatform.Linux, "operated a Linux computer")]
    public async Task The_completion_check_is_strict_and_sees_the_screens_before_the_agents_claim_on_every_platform(
        DesktopPlatform platform, string computer)
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("task_complete", new() { ["summary"] = "Typed Hello into B3." }),
            ScriptedChatClient.Call("task_failed", new() { ["reason"] = "stop" }));
        var checker = new ScriptedChatClient(ScriptedChatClient.Say("NOT CONFIRMED: Hello is in B5, not B3."));
        var factory = new FakeAgentFactory(model, checker);
        var options = new ComputerUseOptions { Platform = platform, SettleDelay = TimeSpan.Zero, TypingDelay = TimeSpan.Zero };
        var agent = new ComputerUseAgent(new FakeComputer(), factory, new NoAppsLauncher(), options);

        await agent.RunAsync(new ComputerUseTaskRequest
        {
            TaskId = "sheet",
            Instructions = "Type Hello into cell B3 of the open sheet and save.",
            Data = JsonDocument.Parse("""{"B3":"Hello"}""").RootElement,
            Llm = new LlmSettings { Provider = LlmProviders.OpenAICompatible, Model = "test-model", ApiKey = "" },
        });

        var instructions = factory.CheckerOptions!.ChatOptions!.Instructions!;
        Assert.Contains(computer, instructions);
        Assert.Contains("First judge the screenshots on your own", instructions);
        Assert.Contains("the right cell (check the row number\nand column letter, or the address box)", instructions);
        Assert.Contains("Answer NOT CONFIRMED when a value is in the wrong field, row, column or cell", instructions);
        Assert.DoesNotContain("even if not every value is visible", instructions);

        // The agent's own account comes after the last screenshot.
        var sent = checker.Requests[0].SelectMany(m => m.Contents).ToList();
        var lastImage = sent.FindLastIndex(c => c is DataContent);
        var report = sent.FindIndex(c => c is TextContent t && t.Text.Contains("The agent reports: Typed Hello into B3."));
        Assert.True(report > lastImage);

        // The agent is told to move the value, clearing the wrong cell, or to show values that are off screen.
        var told = model.Requests[^1].SelectMany(m => m.Contents.OfType<TextContent>()).Select(t => t.Text)
            .First(t => t.StartsWith("You called task_complete"));
        Assert.Contains("Hello is in B5, not B3.", told);
        Assert.Contains("must also be removed from there", told);
        Assert.Contains("bring them into view", told);
    }
}
