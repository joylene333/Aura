using System.IO.Compression;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Extensions.AI;
using FlowDesk.Contracts;
using FlowDesk.Agent.Linux;
using static FlowDesk.Agent.Tests.LinuxDesktopTests;

namespace FlowDesk.Agent.Tests;

/// <summary>
/// Opening applications, the window list and the window limit on a real X11 desktop (see <see cref="LinuxDesktopFactAttribute"/>).
/// They use Mousepad, LibreOffice Calc and xterm, as installed on the test machine.
/// </summary>
[Collection("X11 desktop")]
[SupportedOSPlatform("linux")]
public class LinuxWindowTests
{
    /// <summary>
    /// LibreOffice Calc as listed in FlowDesk's settings: its menu entry, with --norestore so that a test killing it
    /// does not make the next one start with LibreOffice's document recovery.
    /// </summary>
    internal static readonly AllowedApplication Calc = new("LibreOffice Calc", "/usr/share/applications/libreoffice-calc.desktop", "--norestore");

    internal static ComputerUseOptions Options => new()
    {
        Platform = DesktopPlatform.Linux,
        ApplicationStartTimeout = TimeSpan.FromSeconds(40),
        ApplicationPollInterval = TimeSpan.FromMilliseconds(300),
    };

    [LinuxDesktopFact]
    public void Lists_installed_applications_without_terminals_and_script_runners()
    {
        var apps = new LinuxInstalledApplications().List();
        var names = apps.Select(a => a.Name).ToList();

        Assert.Contains("Mousepad", names);
        Assert.Contains("LibreOffice Calc", names);
        Assert.DoesNotContain(names, n => n.Contains("XTerm", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(names, n => n.StartsWith("Python", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(names, n => n.Equals("Vim", StringComparison.OrdinalIgnoreCase)); // Terminal=true
        var calc = apps.Single(a => a.Name == "LibreOffice Calc");
        Assert.EndsWith(".desktop", calc.Target);
        Assert.NotNull(calc.ExecutablePath);
        Assert.StartsWith("/", calc.ExecutablePath);
    }

    [LinuxDesktopFact]
    public async Task Opens_an_application_by_name_brings_it_forward_and_limits_actions_to_it()
    {
        using var other = Start("xterm", "-title", "not-allowed");
        var opened = new TaskApplications();
        var launcher = new ApplicationLauncher([], new LinuxInstalledApplications());
        var windows = new LinuxApplicationWindows();
        var switcher = new ApplicationSwitcher(new ApplicationCatalog(launcher), launcher, windows, Options, opened);
        var guard = new LinuxWindowGuard([]);
        guard.BeginTask(opened);
        try
        {
            var xterm = WaitForWindow(other.Id);
            Assert.True(xterm.Width > 0, "xterm did not open");

            var (ok, message, wasOpen) = await switcher.OpenWithStateAsync("mousepad", CancellationToken.None);
            Assert.True(ok, message);
            Assert.False(wasOpen);
            Assert.Contains("Its window is in front", message);

            // The new window is listed first, and the focus is in it.
            var mousepad = windows.List()[0];
            Assert.Equal("mousepad", Path.GetFileName(mousepad.ExecutablePath));
            Assert.Null(guard.CheckForeground());

            var size = X11.Shared.Run(x => x.PrimaryMonitor());
            var editor = X11.Shared.Run(x => { x.TryGetBounds((nuint)mousepad.Handle, out var b, out _, out _); return b; });
            Assert.Null(guard.CheckPoint(new ScreenPoint(editor.X - size.X + editor.Width / 2, editor.Y - size.Y + editor.Height / 2)));

            // xterm was not opened for the task: actions on it are refused, and nothing outside a window either.
            var xtermWindow = windows.List().First(w => w.ProcessId == other.Id);
            Assert.True(windows.BringToFront(xtermWindow));
            var refusal = guard.CheckForeground();
            Assert.NotNull(refusal);
            Assert.Contains("xterm", refusal);
            Assert.Contains("Mousepad", refusal);
            Assert.NotNull(guard.CheckProcess(other.Id));

            // Switching back brings it forward again.
            var (switched, switchMessage) = switcher.SwitchTo("Mousepad");
            Assert.True(switched, switchMessage);
            Assert.Null(guard.CheckForeground());
        }
        finally
        {
            other.Kill(entireProcessTree: true);
            foreach (var w in SafeList()) if (Path.GetFileName(w.ExecutablePath) == "mousepad") KillProcess(w.ProcessId);
        }
    }

    [LinuxDesktopFact]
    public async Task Opens_a_program_that_starts_through_a_launcher_script()
    {
        // LibreOffice starts from a script that runs oosplash, which starts soffice.bin, which shows the window.
        var opened = new TaskApplications();
        var launcher = new ApplicationLauncher([Calc], new LinuxInstalledApplications());
        var windows = new LinuxApplicationWindows();
        var switcher = new ApplicationSwitcher(new ApplicationCatalog(launcher), launcher, windows, Options, opened);
        var guard = new LinuxWindowGuard([]);
        guard.BeginTask(opened);
        try
        {
            var (ok, message, _) = await switcher.OpenWithStateAsync("calc", CancellationToken.None);
            Assert.True(ok, message);
            Assert.Contains("Its window is in front", message);
            Assert.Null(guard.CheckForeground());
            Assert.Contains("open", switcher.Status());
        }
        finally
        {
            foreach (var w in SafeList()) if (Path.GetFileName(w.ExecutablePath)?.StartsWith("soffice") == true) KillProcess(w.ProcessId);
        }
    }

    [LinuxDesktopFact]
    public async Task Enters_data_into_LibreOffice_Calc_and_saves_it_through_its_dialog_end_to_end()
    {
        // The real agent loop with the real desktop pieces; only the model is scripted.
        var file = Path.Combine(Path.GetTempPath(), $"flowdesk-e2e-{Guid.NewGuid():N}.ods");
        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("open_application", new() { ["name"] = "LibreOffice Calc" }),
            ScriptedChatClient.Call("wait", new() { ["seconds"] = 3 }),
            ScriptedChatClient.Call("type_text", new() { ["text"] = "Ada Lovelace" }),
            ScriptedChatClient.Call("press_keys", new() { ["keys"] = "tab" }),
            ScriptedChatClient.Call("type_text", new() { ["text"] = "1234.5" }),
            ScriptedChatClient.Call("press_keys", new() { ["keys"] = "enter" }),
            ScriptedChatClient.Call("press_keys", new() { ["keys"] = "ctrl+s" }),
            ScriptedChatClient.Call("wait", new() { ["seconds"] = 3 }),
            ScriptedChatClient.Call("type_text", new() { ["text"] = file, ["clearFirst"] = true }),
            ScriptedChatClient.Call("press_keys", new() { ["keys"] = "enter" }),
            ScriptedChatClient.Call("wait", new() { ["seconds"] = 3 }),
            ScriptedChatClient.Call("task_complete", new() { ["summary"] = "Entered Ada Lovelace, 1234.5 and saved." }));
        var options = Options;
        options.SettleDelay = TimeSpan.FromMilliseconds(400);
        options.TypingDelay = TimeSpan.FromMilliseconds(5);
        var launcher = new ApplicationLauncher([Calc], new LinuxInstalledApplications());
        var agent = new ComputerUseAgent(new LinuxComputer(), new FakeAgentFactory(model), launcher, options,
            windowGuard: new LinuxWindowGuard([Calc]), applicationWindows: new LinuxApplicationWindows());
        var progress = new List<TaskProgress>();
        try
        {
            var result = await agent.RunAsync(new ComputerUseTaskRequest
            {
                TaskId = "linux-e2e",
                Instructions = "Open LibreOffice Calc, enter the name and amount in the first row and save the file.",
                Data = JsonDocument.Parse("{\"name\":\"Ada Lovelace\",\"amount\":1234.5}").RootElement,
                Llm = new LlmSettings { Provider = LlmProviders.OpenAICompatible, Model = "test-model", ApiKey = "" },
            }, new SyncProgress<TaskProgress>(progress.Add));

            Assert.True(result.Outcome == TaskOutcome.Succeeded,
                $"{result.Outcome}: {result.Summary}\n{string.Join("\n", progress.Select(p => $"{p.Kind}: {p.Message}"))}");
            Assert.DoesNotContain(progress, p => p.Message.Contains("No action was taken"));
            var saved = WaitFor(() => File.Exists(file) ? ReadContent(file) : "", c => c.Contains("Ada Lovelace"), seconds: 20);
            Assert.Contains("Ada Lovelace", saved);
            Assert.Contains("1234.5", saved);
        }
        finally
        {
            foreach (var w in SafeList()) if (Path.GetFileName(w.ExecutablePath)?.StartsWith("soffice") == true) KillProcess(w.ProcessId);
            File.Delete(file);
        }
    }

    [LinuxDesktopFact]
    public async Task Following_the_spreadsheet_rules_puts_each_value_in_the_exact_cell_as_typed()
    {
        // What the instructions ask: go to a cell through the Name Box (at its place in a maximised Calc window),
        // keep leading zeros with an apostrophe, and enter calculated values as formulas.
        var file = Path.Combine(Path.GetTempPath(), $"flowdesk-cells-{Guid.NewGuid():N}.ods");
        // The Name Box's place on the screen, in the screenshot pixels the model answers in.
        var (boxX, boxY) = ScreenshotPixels.Point(new LinuxComputer().GetScreenSize(), 60, 111, Options);
        var nameBox = new Dictionary<string, object?> { ["x"] = boxX, ["y"] = boxY, ["clearFirst"] = true };
        Func<ChatResponse> GoTo(string cell) => ScriptedChatClient.Call("type_text", new(nameBox) { ["text"] = cell });
        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("open_application", new() { ["name"] = "LibreOffice Calc" }),
            ScriptedChatClient.Call("wait", new() { ["seconds"] = 3 }),
            GoTo("B3"),
            ScriptedChatClient.Call("press_keys", new() { ["keys"] = "enter" }),
            ScriptedChatClient.Call("type_text", new() { ["text"] = "Hello" }),
            ScriptedChatClient.Call("press_keys", new() { ["keys"] = "tab" }),
            ScriptedChatClient.Call("type_text", new() { ["text"] = "'00123" }),
            ScriptedChatClient.Call("press_keys", new() { ["keys"] = "tab" }),
            ScriptedChatClient.Call("type_text", new() { ["text"] = "'1234567890123456789" }),
            ScriptedChatClient.Call("press_keys", new() { ["keys"] = "enter" }),
            GoTo("A5"),
            ScriptedChatClient.Call("press_keys", new() { ["keys"] = "enter" }),
            ScriptedChatClient.Call("type_text", new() { ["text"] = "=10+20" }),
            ScriptedChatClient.Call("press_keys", new() { ["keys"] = "enter" }),
            ScriptedChatClient.Call("press_keys", new() { ["keys"] = "ctrl+s" }),
            ScriptedChatClient.Call("wait", new() { ["seconds"] = 3 }),
            ScriptedChatClient.Call("type_text", new() { ["text"] = file, ["clearFirst"] = true }),
            ScriptedChatClient.Call("press_keys", new() { ["keys"] = "enter" }),
            ScriptedChatClient.Call("wait", new() { ["seconds"] = 3 }),
            ScriptedChatClient.Call("task_complete", new() { ["summary"] = "Entered the values and saved." }));
        var options = Options;
        options.SettleDelay = TimeSpan.FromMilliseconds(400);
        options.TypingDelay = TimeSpan.FromMilliseconds(5);
        var launcher = new ApplicationLauncher([Calc], new LinuxInstalledApplications());
        var agent = new ComputerUseAgent(new LinuxComputer(), new FakeAgentFactory(model), launcher, options,
            windowGuard: new LinuxWindowGuard([Calc]), applicationWindows: new LinuxApplicationWindows());
        // The Name Box position is that of LibreOffice's own X11 look; its GTK look, when installed, lays the window out differently.
        var plugin = Environment.GetEnvironmentVariable("SAL_USE_VCLPLUGIN");
        Environment.SetEnvironmentVariable("SAL_USE_VCLPLUGIN", "gen");
        try
        {
            var result = await agent.RunAsync(new ComputerUseTaskRequest
            {
                TaskId = "linux-cells",
                Instructions = "In a new sheet put Hello in B3, the code 00123 in C3, the ID 1234567890123456789 in D3 and 10+20 in A5, then save.",
                Llm = new LlmSettings { Provider = LlmProviders.OpenAICompatible, Model = "test-model", ApiKey = "" },
            });
            Assert.True(result.Outcome == TaskOutcome.Succeeded, $"{result.Outcome}: {result.Summary}");

            WaitFor(() => File.Exists(file) ? ReadContent(file) : "", c => c.Contains("Hello"), seconds: 20);
            var cells = ReadCells(file);
            Assert.Equal("Hello", cells.GetValueOrDefault("B3").Text);
            Assert.Equal("00123", cells.GetValueOrDefault("C3").Text);                // leading zeros kept
            Assert.Equal("1234567890123456789", cells.GetValueOrDefault("D3").Text);  // all digits kept
            Assert.Equal("30", cells.GetValueOrDefault("A5").Text);                   // calculated by the sheet...
            Assert.Equal("of:=10+20", cells.GetValueOrDefault("A5").Formula);         // ...from a formula
            Assert.Equal(4, cells.Count);                                             // and nothing anywhere else
        }
        finally
        {
            Environment.SetEnvironmentVariable("SAL_USE_VCLPLUGIN", plugin);
            foreach (var w in SafeList()) if (Path.GetFileName(w.ExecutablePath)?.StartsWith("soffice") == true) KillProcess(w.ProcessId);
            File.Delete(file);
        }
    }

    /// <summary>The non-empty cells of an .ods file's first sheet, by address: their text and formula.</summary>
    internal static Dictionary<string, (string Text, string? Formula)> ReadCells(string ods)
    {
        XNamespace table = "urn:oasis:names:tc:opendocument:xmlns:table:1.0", text = "urn:oasis:names:tc:opendocument:xmlns:text:1.0";
        var cells = new Dictionary<string, (string, string?)>();
        var sheet = XDocument.Parse(ReadContent(ods)).Descendants(table + "table").First();
        var row = 0;
        foreach (var r in sheet.Descendants(table + "table-row"))
        {
            var rows = (int?)r.Attribute(table + "number-rows-repeated") ?? 1;
            var column = 0;
            foreach (var c in r.Elements().Where(e => e.Name == table + "table-cell" || e.Name == table + "covered-table-cell"))
            {
                var repeat = (int?)c.Attribute(table + "number-columns-repeated") ?? 1;
                var value = string.Join("\n", c.Elements(text + "p").Select(p => p.Value));
                if (value.Length > 0)
                    cells[$"{(char)('A' + column)}{row + 1}"] = (value, (string?)c.Attribute(table + "formula"));
                column += repeat;
            }
            row += rows;
        }
        return cells;
    }

    internal static string ReadContent(string ods)
    {
        try
        {
            using var zip = ZipFile.OpenRead(ods);
            using var reader = new StreamReader(zip.GetEntry("content.xml")!.Open());
            return reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or NullReferenceException) { return ""; }
    }

    internal static IReadOnlyList<AppWindow> SafeList()
    {
        try { return new LinuxApplicationWindows().List(); } catch (InvalidOperationException) { return []; }
    }

    internal static void KillProcess(int pid)
    {
        try { System.Diagnostics.Process.GetProcessById(pid).Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { }
    }
}
