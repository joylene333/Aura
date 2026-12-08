using FlowDesk.Agent.MacOS;
using FlowDesk.Agent.Tools;
using Microsoft.Extensions.AI;

namespace FlowDesk.Agent.Tests;

/// <summary>The Mac parts that run on any system: key codes, bundles, shortcuts, wording and program paths.</summary>
public class MacPortTests
{
    private static IReadOnlyList<VirtualKey> Chord(string keys)
    {
        Assert.True(KeyChordParser.TryParse(keys, out var chord, out var error), error);
        return chord;
    }

    [Fact]
    public void Command_shortcuts_map_to_Mac_key_codes()
    {
        Assert.True(MacKeyCodes.TryMap(Chord("cmd+s"), out var codes, out _));
        Assert.Equal(new ushort[] { 0x37, 0x01 }, codes);
        Assert.True(MacKeyCodes.TryMap(Chord("command+shift+n"), out codes, out _));
        Assert.Equal(new ushort[] { 0x37, 0x38, 0x2D }, codes);
        Assert.True(MacKeyCodes.TryMap(Chord("option+enter"), out codes, out _));
        Assert.Equal(new ushort[] { 0x3A, 0x24 }, codes);
        Assert.Equal(0x100000UL, MacKeyCodes.FlagOf(VirtualKey.LeftWindows));
    }

    [Fact]
    public void A_key_a_Mac_keyboard_lacks_is_refused_with_a_reason()
    {
        Assert.False(MacKeyCodes.TryMap([VirtualKey.PrintScreen], out _, out var error));
        Assert.Contains("Mac keyboard has no", error);
    }

    [Theory]
    [InlineData("cmd+space", true)]
    [InlineData("ctrl+space", true)]
    [InlineData("cmd+tab", true)]
    [InlineData("cmd+shift+tab", true)]
    [InlineData("cmd+option+escape", true)]
    [InlineData("ctrl+cmd+q", true)]
    [InlineData("cmd+shift+q", true)]
    [InlineData("cmd+option+h", true)]
    [InlineData("ctrl+left", true)]
    [InlineData("cmd+shift+4", true)]
    [InlineData("cmd+s", false)]
    [InlineData("cmd+n", false)]
    [InlineData("cmd+a", false)]
    [InlineData("cmd+q", false)]
    [InlineData("cmd+w", false)]
    [InlineData("cmd+left", false)]
    [InlineData("cmd+shift+s", false)]
    [InlineData("enter", false)]
    public void Only_system_shortcuts_are_refused_on_a_Mac(string keys, bool refused) =>
        Assert.Equal(refused, MacShortcuts.IsSystemShortcut(Chord(keys)));

    [Fact]
    public void A_program_belongs_to_its_bundle()
    {
        Assert.Equal("/Applications/Microsoft Excel.app",
            MacPaths.BundleOf("/Applications/Microsoft Excel.app/Contents/MacOS/Microsoft Excel"));
        Assert.True(MacPaths.SameApplication("/Applications/Microsoft Excel.app",
            "/Applications/Microsoft Excel.app/Contents/Frameworks/Helper.app/Contents/MacOS/Helper"));
        Assert.False(MacPaths.SameApplication("/Applications/Microsoft Excel.app", "/Applications/Microsoft Word.app/Contents/MacOS/Word"));
        Assert.Null(MacPaths.BundleOf("/usr/bin/zip"));
        Assert.Null(MacPaths.BundleOf(@"C:\Apps\billing.exe"));
    }

    [Fact]
    public void Installed_applications_are_the_bundles_in_the_Applications_folders()
    {
        var root = Directory.CreateTempSubdirectory("flowdesk-apps-").FullName;
        try
        {
            Bundle(root, "Microsoft Excel.app", "Microsoft Excel");
            Bundle(Path.Combine(root, "Vendor"), "Billing.app", "billing");
            Bundle(Path.Combine(root, "Utilities"), "Terminal.app", "Terminal");
            Bundle(root, "Script Editor.app", "Script Editor");

            var apps = new MacInstalledApplications(roots: [root]).List();

            Assert.Equal(["Billing", "Microsoft Excel"], apps.Select(a => a.Name));
            var excel = apps.Single(a => a.Name == "Microsoft Excel");
            Assert.Equal(Path.Combine(root, "Microsoft Excel.app"), excel.Target);
            Assert.Equal(Path.Combine(root, "Microsoft Excel.app", "Contents", "MacOS", "Microsoft Excel"), excel.ExecutablePath);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void A_bundle_without_an_Info_plist_runs_its_only_program()
    {
        var root = Directory.CreateTempSubdirectory("flowdesk-apps-").FullName;
        try
        {
            var macos = Directory.CreateDirectory(Path.Combine(root, "Tool.app", "Contents", "MacOS")).FullName;
            File.WriteAllText(Path.Combine(macos, "tool"), "");
            Assert.Equal(Path.Combine(macos, "tool"), MacInstalledApplications.MainProgram(Path.Combine(root, "Tool.app")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void An_executable_name_that_leaves_the_bundle_is_ignored()
    {
        var plist = System.Xml.Linq.XDocument.Parse(
            "<plist><dict><key>CFBundleExecutable</key><string>../../../bin/sh</string></dict></plist>");
        Assert.Null(MacInstalledApplications.FromXml(plist));
    }

    [Fact]
    public void Mac_program_paths_from_the_admin_page_are_bundles()
    {
        var names = new Dictionary<string, string>
        {
            ["Billing"] = "/Applications/Billing.app",
            ["Shell"] = "/Applications/Utilities/Terminal.app",
            ["Script"] = "/usr/bin/python3",
            ["Up"] = "/Applications/../private/Evil.app",
            ["Gone"] = "/Applications/Missing.app",
        };
        var catalog = new ApplicationCatalog(new FakeLauncher(), names, path => !path.Contains("Missing"), DesktopPlatform.MacOS);

        Assert.Equal("Billing", catalog.Find("Billing").Match?.Name);
        Assert.Contains("terminal or system tool", catalog.Find("Shell").Problem);
        Assert.Contains("not the full path of a Mac application", catalog.Find("Script").Problem);
        Assert.Contains("not the full path of a Mac application", catalog.Find("Up").Problem);
        Assert.Contains("not on this computer", catalog.Find("Gone").Problem);
    }

    [Fact]
    public void Windows_program_paths_are_checked_as_before_on_Windows()
    {
        var names = new Dictionary<string, string> { ["Billing"] = "/Applications/Billing.app" };
        var catalog = new ApplicationCatalog(new FakeLauncher(), names, _ => true, DesktopPlatform.Windows);
        Assert.Contains(@"C:\...\program.exe", catalog.Find("Billing").Problem);
    }

    [Fact]
    public void The_Mac_instructions_speak_of_a_Mac_and_its_shortcuts()
    {
        var launcher = new FakeLauncher();
        var prompt = SystemPrompt.Build(new ScreenSize(1280, 800), new ApplicationCatalog(launcher), canAskUser: true,
            windowLimit: ["Excel"], canSwitch: true, platform: DesktopPlatform.MacOS);

        Assert.Contains("operates a Mac", prompt);
        Assert.Contains("Cmd+N", prompt);
        Assert.Contains("menu bar at the top of the screen", prompt);
        Assert.Contains("the Dock", prompt);
        Assert.Contains("Applications folder", prompt);
        Assert.DoesNotContain("Windows computer", prompt);
        Assert.DoesNotContain("Start menu", prompt);
        Assert.DoesNotContain("Ctrl+", prompt);
        Assert.DoesNotContain("taskbar", prompt);
    }

    [Fact]
    public void The_Mac_tool_descriptions_use_Mac_wording()
    {
        var text = WindowsTextUnchangedTests.Render(new ComputerUseOptions { Platform = DesktopPlatform.MacOS });
        Assert.DoesNotContain("Ctrl+", text);
        Assert.DoesNotContain("ctrl+", text);
        Assert.DoesNotContain("Start menu", text);
        Assert.DoesNotContain("taskbar", text);
        Assert.DoesNotContain("Windows computer", text);
        Assert.Contains("(Cmd+A, then type)", text);
        Assert.Contains("\"cmd+s\"", text);
    }

    [Fact]
    public async Task On_a_Mac_FlowDesk_selects_with_Command_and_refuses_only_system_shortcuts()
    {
        var computer = new FakeComputer();
        var tools = MacTools(computer).Create().OfType<AIFunction>().ToDictionary(t => t.Name);

        await tools["type_text"].InvokeAsync(new AIFunctionArguments { ["text"] = "42", ["clearFirst"] = true });
        var saved = await tools["press_keys"].InvokeAsync(new AIFunctionArguments { ["keys"] = "cmd+s" });
        var spotlight = await tools["press_keys"].InvokeAsync(new AIFunctionArguments { ["keys"] = "cmd+space" });

        Assert.Contains("keys LeftWindows+A", computer.Actions);
        Assert.DoesNotContain("keys Control+A", computer.Actions);
        Assert.Contains("keys LeftWindows+S", computer.Actions);
        Assert.Contains("system shortcut", spotlight?.ToString());
        Assert.DoesNotContain("keys LeftWindows+Space", computer.Actions);
        Assert.DoesNotContain("not allowed", saved?.ToString());
    }

    [Fact]
    public async Task On_Windows_FlowDesk_still_selects_with_Ctrl_and_refuses_every_Windows_key_shortcut()
    {
        var computer = new FakeComputer();
        var tools = MacTools(computer, DesktopPlatform.Windows).Create().OfType<AIFunction>().ToDictionary(t => t.Name);

        await tools["type_text"].InvokeAsync(new AIFunctionArguments { ["text"] = "42", ["clearFirst"] = true });
        var refused = await tools["press_keys"].InvokeAsync(new AIFunctionArguments { ["keys"] = "win+s" });

        Assert.Contains("keys Control+A", computer.Actions);
        Assert.Contains("Windows-key shortcuts are not allowed", refused?.ToString());
        Assert.DoesNotContain("keys LeftWindows+S", computer.Actions);
    }

    private static ComputerTools MacTools(FakeComputer computer, DesktopPlatform platform = DesktopPlatform.MacOS)
    {
        var options = new ComputerUseOptions { Platform = platform, SettleDelay = TimeSpan.Zero, TypingDelay = TimeSpan.Zero };
        var launcher = new FakeLauncher();
        return new ComputerTools(computer, new ScreenScaler(new ScreenSize(1280, 800), 1280, 800), launcher, options,
            (_, _) => { }, guard: new FakeWindowGuard());
    }

    private static void Bundle(string folder, string bundle, string program)
    {
        var contents = Directory.CreateDirectory(Path.Combine(folder, bundle, "Contents")).FullName;
        Directory.CreateDirectory(Path.Combine(contents, "MacOS"));
        File.WriteAllText(Path.Combine(contents, "MacOS", program), "");
        File.WriteAllText(Path.Combine(contents, "Info.plist"), $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0"><dict>
              <key>CFBundleName</key><string>{program}</string>
              <key>CFBundleExecutable</key><string>{program}</string>
            </dict></plist>
            """);
    }
}
