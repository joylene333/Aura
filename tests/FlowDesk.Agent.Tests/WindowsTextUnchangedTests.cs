using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.AI;
using FlowDesk.Agent.Tools;

namespace FlowDesk.Agent.Tests;

/// <summary>
/// Everything the model reads on Windows (instructions, tool names, descriptions and parameters, and the
/// messages that guide it), compared with the reference in Golden/windows-model-text.txt. Mac support adds
/// its own wording; this proves it changed nothing for Windows. Set FLOWDESK_UPDATE_GOLDEN=1 to rewrite the
/// reference after a deliberate change.
/// </summary>
public class WindowsTextUnchangedTests
{
    [Fact]
    public void The_model_reads_exactly_the_same_text_on_Windows()
    {
        var actual = Render(new ComputerUseOptions());
        var path = GoldenPath();
        if (Environment.GetEnvironmentVariable("FLOWDESK_UPDATE_GOLDEN") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, actual);
        }
        Assert.Equal(File.ReadAllText(path).ReplaceLineEndings("\n"), actual.ReplaceLineEndings("\n"));
    }

    internal static string Render(ComputerUseOptions options)
    {
        var text = new StringBuilder();
        var size = new ScreenSize(1280, 800);

        var installed = new FakeLauncher();
        var catalog = new ApplicationCatalog(installed, new Dictionary<string, string> { ["the ERP"] = "LegacyERP Client 7" });
        var listed = new FakeLauncher { OnlyListed = true };
        listed.Listed.Add(new AllowedApplication("Billing", @"C:\Billing\billing.exe"));
        var onlyListed = new ApplicationCatalog(listed);

        foreach (var (name, c) in new[] { ("installed", catalog), ("only listed", onlyListed) })
        foreach (var canAsk in new[] { false, true })
        foreach (var controls in new[] { false, true })
        foreach (var limit in new IReadOnlyList<string>?[] { null, [], ["ERP"] })
        {
            text.AppendLine($"=== prompt: {name}, ask {canAsk}, controls {controls}, limit {(limit is null ? "none" : string.Join(",", limit))}");
            text.AppendLine(SystemPrompt.Build(size, c, canAsk, approvalRequired: canAsk, controls, limit, completionCheck: canAsk, canSwitch: true, platform: options.Platform));
        }

        text.AppendLine("=== prompt: installed, every way of looking, 2 displays");
        text.AppendLine(SystemPrompt.Build(size, catalog, true, approvalRequired: false, true, null, completionCheck: true, canSwitch: true,
            platform: options.Platform, focusReadback: true, screenText: true, lookUp: true, vision: true, displays: 2));

        var launcher = new FakeLauncher();
        var switcher = new ApplicationSwitcher(new ApplicationCatalog(launcher), launcher, new FakeDesktop(), options);
        var tools = new ComputerTools(new FakeComputer(), new ScreenScaler(new ScreenSize(2560, 1600), 1280, 800), launcher, options,
            (_, _) => { }, (_, _, _) => Task.FromException<FlowDesk.Contracts.UserInputReply>(new NotSupportedException()), ui: new FakeUiAutomation(),
            guard: new FakeWindowGuard(), switcher: switcher)
        {
            Text = new ScreenTextReader(new NoTextEngine()),
            Vision = (_, _, _) => Task.FromResult(""),
            LookUp = (_, _) => Task.FromResult(""),
            Displays = 2,
            ShowDisplay = _ => null,
        };
        foreach (var tool in tools.Create().OfType<AIFunction>())
        {
            text.AppendLine($"=== tool: {tool.Name}");
            text.AppendLine(tool.Description);
            text.AppendLine(tool.JsonSchema.ToString());
        }

        text.AppendLine("=== messages");
        text.AppendLine(PlatformText.For(options.Platform, ApplicationSwitcher.AlreadyOpenAdvice));
        return text.ToString();
    }

    private sealed class NoTextEngine : ITextEngine
    {
        public string? Problem => null;
        public Task<IReadOnlyList<TextLine>> RecognizeAsync(string pngPath, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<TextLine>>([]);
    }

    private static string GoldenPath([CallerFilePath] string here = "") =>
        Path.Combine(Path.GetDirectoryName(here)!, "Golden", "windows-model-text.txt");
}
