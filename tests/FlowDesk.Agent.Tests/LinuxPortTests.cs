using FlowDesk.Agent.Linux;
using FlowDesk.Agent.Tools;
using Microsoft.Extensions.AI;

namespace FlowDesk.Agent.Tests;

/// <summary>The Linux parts that run on any system: app-menu entries, shortcuts, sessions, keys, wording and program paths.</summary>
public sealed class LinuxPortTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("flowdesk-linux-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static IReadOnlyList<VirtualKey> Chord(string keys)
    {
        Assert.True(KeyChordParser.TryParse(keys, out var chord, out var error), error);
        return chord;
    }

    // ---- .desktop files ---------------------------------------------------------------------

    [Fact]
    public void A_desktop_entry_is_read_from_its_own_group_without_translations()
    {
        var entry = DesktopEntry.Parse("/usr/share/applications/calc.desktop", """
            # comment
            [Desktop Entry]
            Type=Application
            Name=LibreOffice Calc
            Name[de]=LibreOffice Tabellendokument
            Comment=Line one\nline two
            Exec=libreoffice --calc %U
            Path=/tmp
            Categories=Office;Spreadsheet;

            [Desktop Action NewDocument]
            Name=New Spreadsheet
            Exec=evil --other
            """);

        Assert.Equal("LibreOffice Calc", entry.Name);
        Assert.Equal("libreoffice --calc %U", entry.Exec);
        Assert.Equal("Line one\nline two", entry.Get("Comment"));
        Assert.Equal("/tmp", entry.WorkingDirectory);
        Assert.Equal(["Office", "Spreadsheet"], entry.Categories);
        Assert.True(entry.IsShownApplication);
        Assert.False(entry.Terminal);
        Assert.Equal(["libreoffice", "--calc"], entry.Command());
    }

    [Theory]
    [InlineData("Type=Application\nNoDisplay=true")]
    [InlineData("Type=Application\nHidden=true")]
    [InlineData("Type=Link")]
    [InlineData("Type=Application\nExec=")]
    public void Hidden_entries_and_links_are_not_shown_applications(string lines)
    {
        var text = "[Desktop Entry]\nName=X\n" + (lines.Contains("Exec=") ? "" : "Exec=x\n") + lines + "\n";
        Assert.False(DesktopEntry.Parse("/x.desktop", text).IsShownApplication);
    }

    [Fact]
    public void Exec_is_split_into_words_with_quotes_escapes_and_field_codes()
    {
        Assert.Equal(["/opt/My App/app", "--name", "a \"b\" $c", "%%"],
            DesktopEntry.Tokenize("\"/opt/My App/app\" --name \"a \\\"b\\\" \\$c\" %%"));

        var entry = DesktopEntry.Parse("/apps/viewer.desktop",
            "[Desktop Entry]\nType=Application\nName=Viewer\nExec=viewer --title %c --desktop-file %k %f %F %u %U --pct 50%%\n");
        Assert.Equal(["viewer", "--title", "Viewer", "--desktop-file", "/apps/viewer.desktop", "--pct", "50%"], entry.Command());
    }

    [Fact]
    public void The_program_looks_through_env_and_flatpak_and_snap_are_launchers()
    {
        var entry = DesktopEntry.Parse("/x.desktop", "[Desktop Entry]\nType=Application\nName=X\nExec=env GDK_BACKEND=x11 -u FOO billing --x\n");
        Assert.Equal("/found/billing", entry.Program(p => "/found/" + p));

        Assert.True(DesktopEntry.IsLauncher("/usr/bin/flatpak"));
        Assert.True(DesktopEntry.IsLauncher("/usr/bin/snap"));
        Assert.False(DesktopEntry.IsLauncher("/usr/bin/mousepad"));
        Assert.False(DesktopEntry.IsLauncher(null));
    }

    // ---- installed applications ----------------------------------------------------------------

    private string Folder(string name) => Directory.CreateDirectory(Path.Combine(_root, name)).FullName;

    private static void Entry(string folder, string file, string body) =>
        File.WriteAllText(Path.Combine(folder, file), "[Desktop Entry]\nType=Application\n" + body + "\n");

    [Fact]
    public void Installed_applications_come_from_the_app_menu_without_terminals_and_system_tools()
    {
        var user = Folder("user");
        var system = Folder("system");
        var flatpak = Folder("flatpak");
        Entry(system, "mousepad.desktop", "Name=Mousepad\nExec=mousepad %U\nCategories=Utility;TextEditor;");
        Entry(system, "calc.desktop", "Name=LibreOffice Calc\nExec=libreoffice --calc %U");
        Entry(system, "billing.desktop", "Name=Billing\nExec=/opt/billing/run");
        Entry(user, "billing.desktop", "Name=Billing (mine)\nExec=/opt/billing/run --user");     // same id: the user's file wins
        Entry(system, "hidden.desktop", "Name=Hidden\nExec=hidden\nNoDisplay=true");
        Entry(system, "vim.desktop", "Name=Vim\nExec=vim %F\nTerminal=true");
        Entry(system, "xterm.desktop", "Name=XTerm\nExec=xterm");
        Entry(system, "term.desktop", "Name=Console\nExec=konsole");
        Entry(system, "py.desktop", "Name=Python (v3.12)\nExec=python3.12");
        Entry(system, "settings.desktop", "Name=Display\nExec=display-settings\nCategories=Settings;HardwareSettings;");
        Entry(system, "gone.desktop", "Name=Gone\nExec=gone\nTryExec=gone");
        Entry(system, "missing.desktop", "Name=Missing\nExec=not-installed");
        Entry(system, "sudo.desktop", "Name=Admin Mousepad\nExec=pkexec mousepad");
        Entry(flatpak, "org.gimp.GIMP.desktop", "Name=GNU Image Manipulation Program\nExec=/usr/bin/flatpak run --branch=stable org.gimp.GIMP @@u %U @@");
        var installed = new[] { "mousepad", "libreoffice", "/opt/billing/run", "xterm", "konsole", "python3.12", "display-settings", "pkexec", "/usr/bin/flatpak", "hidden", "vim" };
        string? Find(string program) => installed.Contains(program) ? (program.StartsWith('/') ? program : "/usr/bin/" + program) : null;

        var apps = new LinuxInstalledApplications(folders: [user, system, flatpak], findOnPath: Find).List();

        Assert.Equal(["Billing (mine)", "GNU Image Manipulation Program", "LibreOffice Calc", "Mousepad"], apps.Select(a => a.Name));
        var mousepad = apps.Single(a => a.Name == "Mousepad");
        Assert.Equal(Path.Combine(system, "mousepad.desktop"), mousepad.Target);
        Assert.Equal("/usr/bin/mousepad", mousepad.ExecutablePath);
        Assert.Equal(ApplicationSource.Installed, mousepad.Source);
        // A Flatpak app runs flatpak, which says nothing about whose windows are whose.
        Assert.Null(apps.Single(a => a.Name.StartsWith("GNU")).ExecutablePath);
    }

    [Fact]
    public void The_app_menu_folders_follow_the_XDG_variables()
    {
        var folders = LinuxInstalledApplications.DefaultFolders(name => name switch
        {
            "HOME" => "/home/ada",
            "XDG_DATA_DIRS" => "/usr/share/:/usr/local/share",
            _ => null,
        });
        Assert.Equal("/home/ada/.local/share/applications", folders[0]);
        Assert.Contains("/usr/share/applications", folders);
        Assert.Contains("/usr/local/share/applications", folders);
        Assert.Contains("/home/ada/.local/share/flatpak/exports/share/applications", folders);
        Assert.Contains("/var/lib/flatpak/exports/share/applications", folders);
        Assert.Contains("/var/lib/snapd/desktop/applications", folders);
    }

    // ---- program paths from the admin page --------------------------------------------------------

    [Fact]
    public void Linux_program_paths_from_the_admin_page_are_programs_or_app_menu_entries()
    {
        var calc = Path.Combine(_root, "calc.desktop");
        File.WriteAllText(calc, "[Desktop Entry]\nType=Application\nName=LibreOffice Calc\nExec=/bin/true --calc\n");
        var terminal = Path.Combine(_root, "terminal.desktop");
        File.WriteAllText(terminal, "[Desktop Entry]\nType=Application\nName=Terminal\nExec=/bin/true\n");
        var broken = Path.Combine(_root, "broken.desktop");
        File.WriteAllText(broken, "nothing here");
        var names = new Dictionary<string, string>
        {
            ["Billing"] = "/opt/billing/billing",
            ["Sheets"] = calc,
            ["Shell"] = "/bin/bash",
            ["Term"] = terminal,
            ["Broken"] = broken,
            ["Away"] = "/opt/missing/app",
            ["Escape"] = "/opt/../bin/app",
        };
        var catalog = new ApplicationCatalog(new FakeLauncher(), names, path => !path.Contains("missing"), DesktopPlatform.Linux);

        Assert.Equal("/opt/billing/billing", catalog.Find("Billing").Match?.Target);
        var sheets = catalog.Find("Sheets").Match;
        Assert.Equal(calc, sheets?.Target);
        Assert.Equal(ApplicationSource.AdminPage, sheets?.Source);
        Assert.Contains("terminal or system tool", catalog.Find("Shell").Problem);
        Assert.Contains("terminal or system tool", catalog.Find("Term").Problem);
        Assert.Contains("not an application's .desktop file", catalog.Find("Broken").Problem);
        Assert.Contains("not on this computer", catalog.Find("Away").Problem);
        Assert.Contains("not the full path", catalog.Find("Escape").Problem);
    }

    [Theory]
    [InlineData("Terminal", "/usr/bin/gnome-terminal", true)]
    [InlineData("Files", "/usr/bin/x-terminal-emulator", true)]
    [InlineData("Ptyxis", "/usr/bin/ptyxis", true)]
    [InlineData("Settings", "/usr/bin/gnome-control-center", true)]
    [InlineData("Run as root", "/usr/bin/pkexec", true)]
    [InlineData("Script", "/usr/bin/python3.12", true)]
    [InlineData("Mousepad", "/usr/bin/mousepad", false)]
    [InlineData("LibreOffice Calc", "/usr/lib/libreoffice/program/soffice", false)]
    public void Linux_terminals_and_system_tools_are_blocked(string name, string program, bool blocked) =>
        Assert.Equal(blocked, ApplicationCatalog.IsBlocked(name, program, "/usr/share/applications/x.desktop"));

    // ---- shortcuts, sessions, keys, processes ----------------------------------------------------

    [Theory]
    [InlineData("win", true)]
    [InlineData("win+e", true)]
    [InlineData("alt+tab", true)]
    [InlineData("alt+shift+tab", true)]
    [InlineData("alt+f2", true)]
    [InlineData("alt+f1", true)]
    [InlineData("ctrl+alt+t", true)]
    [InlineData("ctrl+alt+delete", true)]
    [InlineData("ctrl+alt+backspace", true)]
    [InlineData("ctrl+alt+l", true)]
    [InlineData("ctrl+alt+f3", true)]
    [InlineData("ctrl+alt+right", true)]
    [InlineData("ctrl+escape", true)]
    [InlineData("ctrl+s", false)]
    [InlineData("ctrl+n", false)]
    [InlineData("ctrl+shift+s", false)]
    [InlineData("alt+f4", false)]
    [InlineData("alt+f", false)]
    [InlineData("ctrl+left", false)]
    [InlineData("f2", false)]
    [InlineData("enter", false)]
    public void Only_desktop_shortcuts_are_refused_on_Linux(string keys, bool refused) =>
        Assert.Equal(refused, LinuxShortcuts.IsSystemShortcut(Chord(keys)));

    [Fact]
    public void A_Wayland_session_is_refused_with_how_to_switch_to_X11()
    {
        Func<string, string?> Env(params (string Key, string Value)[] values) => key => values.FirstOrDefault(v => v.Key == key).Value;

        Assert.Null(LinuxSession.Problem(Env(("XDG_SESSION_TYPE", "x11"), ("DISPLAY", ":0"))));
        Assert.Equal(LinuxSession.WaylandMessage, LinuxSession.Problem(Env(("XDG_SESSION_TYPE", "wayland"), ("DISPLAY", ":0"))));
        Assert.Equal(LinuxSession.WaylandMessage, LinuxSession.Problem(Env(("WAYLAND_DISPLAY", "wayland-0"), ("DISPLAY", ":0"))));
        Assert.Null(LinuxSession.Problem(Env(("XDG_SESSION_TYPE", "wayland"), ("DISPLAY", ":0"), ("FLOWDESK_ALLOW_XWAYLAND", "1"))));
        Assert.Equal(LinuxSession.NoDisplayMessage, LinuxSession.Problem(Env(("XDG_SESSION_TYPE", "tty"))));
        Assert.Contains("Ubuntu on Xorg", LinuxSession.WaylandMessage);
    }

    [Fact]
    public void Keys_and_characters_map_to_X11_key_symbols()
    {
        Assert.True(LinuxKeys.TryGet(VirtualKey.Enter, out var enter));
        Assert.Equal(0xff0du, enter);
        Assert.True(LinuxKeys.TryGet(VirtualKey.LeftWindows, out var super));
        Assert.Equal(0xffebu, super);
        Assert.True(LinuxKeys.TryGet(VirtualKey.A, out var a));
        Assert.Equal((uint)'a', a);
        Assert.Equal((uint)'A', LinuxKeys.ForCharacter('A'));
        Assert.Equal(0xe9u, LinuxKeys.ForCharacter('é'));
        Assert.Equal(0x010020ACu, LinuxKeys.ForCharacter('€'));
        Assert.Equal(0xff0du, LinuxKeys.ForCharacter('\n'));
        Assert.Equal(0xff09u, LinuxKeys.ForCharacter('\t'));
    }

    [Fact]
    public void The_parent_process_is_read_after_the_name_which_may_hold_spaces_and_brackets()
    {
        Assert.Equal(1234, LinuxProcesses.ParseParent("4321 (Web Content (x)) S 1234 4321 4321 0 -1"));
        Assert.Equal(1, LinuxProcesses.ParseParent("77 (bash) S 1 77 77"));
        Assert.Equal(0, LinuxProcesses.ParseParent("garbage"));
    }

    // ---- wording and tools --------------------------------------------------------------------------

    [Fact]
    public void The_Linux_instructions_speak_of_a_Linux_desktop()
    {
        var prompt = SystemPrompt.Build(new ScreenSize(1280, 800), new ApplicationCatalog(new FakeLauncher()), canAskUser: true,
            windowLimit: ["LibreOffice Calc"], canSwitch: true, platform: DesktopPlatform.Linux);

        Assert.Contains("operates a Linux computer", prompt);
        Assert.Contains("applications menu", prompt);
        Assert.Contains("\"LibreOffice Calc\"", prompt);
        Assert.Contains("panel or dock", prompt);
        Assert.Contains("Ctrl+N", prompt);
        Assert.Contains("Super key", prompt);
        Assert.DoesNotContain("Windows computer", prompt);
        Assert.DoesNotContain("Start menu", prompt);
        Assert.DoesNotContain("taskbar", prompt);
        Assert.DoesNotContain("Windows-key", prompt);
        Assert.DoesNotContain("Cmd", prompt);
    }

    [Fact]
    public void The_Linux_tool_descriptions_use_Linux_wording()
    {
        var text = WindowsTextUnchangedTests.Render(new ComputerUseOptions { Platform = DesktopPlatform.Linux });
        Assert.DoesNotContain("Start menu", text);
        Assert.DoesNotContain("taskbar", text);
        Assert.DoesNotContain("Windows computer", text);
        Assert.DoesNotContain("cmd+", text);
        Assert.Contains("Ctrl+A", text);
    }

    [Fact]
    public async Task On_Linux_FlowDesk_selects_with_Ctrl_and_refuses_only_desktop_shortcuts()
    {
        var computer = new FakeComputer();
        var options = new ComputerUseOptions { Platform = DesktopPlatform.Linux, SettleDelay = TimeSpan.Zero, TypingDelay = TimeSpan.Zero };
        var tools = new ComputerTools(computer, new ScreenScaler(new ScreenSize(1280, 800), 1280, 800), new FakeLauncher(), options,
            (_, _) => { }, guard: new FakeWindowGuard()).Create().OfType<AIFunction>().ToDictionary(t => t.Name);

        await tools["type_text"].InvokeAsync(new AIFunctionArguments { ["text"] = "42", ["clearFirst"] = true });
        var saved = await tools["press_keys"].InvokeAsync(new AIFunctionArguments { ["keys"] = "ctrl+s" });
        var switching = await tools["press_keys"].InvokeAsync(new AIFunctionArguments { ["keys"] = "alt+tab" });
        var super = await tools["press_keys"].InvokeAsync(new AIFunctionArguments { ["keys"] = "win" });

        Assert.Contains("keys Control+A", computer.Actions);
        Assert.Contains("keys Control+S", computer.Actions);
        Assert.DoesNotContain("desktop shortcut", saved?.ToString());
        Assert.Contains("desktop shortcut", switching?.ToString());
        Assert.Contains("desktop shortcut", super?.ToString());
        Assert.DoesNotContain("keys Alt+Tab", computer.Actions);
        Assert.DoesNotContain("keys LeftWindows", computer.Actions);
    }
}
