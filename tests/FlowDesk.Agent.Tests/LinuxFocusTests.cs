using System.Runtime.Versioning;
using FlowDesk.Agent.Linux;
using FlowDesk.Contracts;
using static FlowDesk.Agent.Tests.LinuxDesktopTests;
using static FlowDesk.Agent.Tests.LinuxWindowTests;

namespace FlowDesk.Agent.Tests;

/// <summary>
/// Runs on an X11 desktop with the accessibility bus (AT-SPI) of a D-Bus session: set FLOWDESK_ATSPI_TESTS=1 as well
/// as FLOWDESK_X11_TESTS=1 and DISPLAY, and run the tests under dbus-run-session.
/// </summary>
public sealed class LinuxAccessibilityFactAttribute : FactAttribute
{
    public LinuxAccessibilityFactAttribute()
    {
        if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("FLOWDESK_X11_TESTS") != "1" ||
            Environment.GetEnvironmentVariable("FLOWDESK_ATSPI_TESTS") != "1" ||
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS")))
            Skip = "Set FLOWDESK_X11_TESTS=1, FLOWDESK_ATSPI_TESTS=1 and DISPLAY, and run under dbus-run-session, to read the focus through AT-SPI.";
    }

    /// <summary>LibreOffice describes its controls on Linux only with its GTK plugin (the libreoffice-gtk3 package).</summary>
    public bool NeedsLibreOfficeGtk
    {
        get => _needsGtk;
        set
        {
            _needsGtk = value;
            if (value && Skip is null && !File.Exists("/usr/lib/libreoffice/program/libvclplug_gtk3lo.so"))
                Skip = "LibreOffice describes its controls on Linux only with its GTK plugin (install libreoffice-gtk3).";
        }
    }

    private bool _needsGtk;
}

/// <summary>Reading the keyboard focus through AT-SPI in real applications (Mousepad and LibreOffice Calc).</summary>
[Collection("X11 desktop")]
[SupportedOSPlatform("linux")]
public class LinuxFocusTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

    [LinuxAccessibilityFact]
    public void Reports_the_text_field_with_the_focus_and_what_it_holds()
    {
        var reader = LinuxFocusReader.Create();
        reader.Read(Timeout); // starts the reader, and turns on accessibility for the applications started after it
        using var editor = Start("mousepad", "--disable-server");
        try
        {
            WaitForWindow(editor.Id);
            var computer = new LinuxComputer();
            Thread.Sleep(1500);
            computer.TypeText("Hello focus 00123", TimeSpan.FromMilliseconds(5));

            var focus = WaitFor(() => reader.Read(Timeout), f => f?.Value?.Contains("Hello focus 00123") == true, seconds: 15);
            Assert.NotNull(focus);
            Assert.Equal(editor.Id, focus.ProcessId);
            Assert.False(focus.IsPassword);
            Assert.Contains("text", focus.Role);
            Assert.NotNull(focus.Bounds);
            var screen = computer.GetScreenSize();
            Assert.InRange(focus.Bounds!.Value.Center.X, 0, screen.Width);
            Assert.InRange(focus.Bounds.Value.Center.Y, 0, screen.Height);

            var line = FocusDescription.Format(focus, new ScreenScaler(screen, 1280, 800), DesktopPlatform.Linux);
            Assert.StartsWith("Keyboard focus (from the desktop, not the screenshot): ", line);
            Assert.Contains("value \"Hello focus 00123\"", line);
        }
        finally
        {
            editor.Kill(entireProcessTree: true);
        }
    }

    [LinuxAccessibilityFact]
    public async Task Leaves_an_open_document_alone_and_does_not_type_the_same_text_twice()
    {
        var reader = LinuxFocusReader.Create();
        reader.Read(Timeout);
        var file = Path.Combine(Path.GetTempPath(), $"flowdesk-theirs-{Guid.NewGuid():N}.txt");
        const string theirs = "Meeting notes\nCall Bob about the invoice\n";
        File.WriteAllText(file, theirs);
        using var editor = Start("mousepad", "--disable-server", file);
        try
        {
            WaitForWindow(editor.Id);
            WaitFor(() => reader.Read(Timeout), f => f?.Value?.Contains("Meeting notes") == true, seconds: 15);

            var model = new ScriptedChatClient(
                ScriptedChatClient.Call("type_text", new() { ["text"] = "Hello Jenifa!" }),
                ScriptedChatClient.Call("press_keys", new() { ["keys"] = "ctrl+n" }),
                ScriptedChatClient.Call("wait", new() { ["seconds"] = 2 }),
                ScriptedChatClient.Call("type_text", new() { ["text"] = "Hello Jenifa!" }),
                ScriptedChatClient.Call("type_text", new() { ["text"] = "Hello Jenifa!" }),
                ScriptedChatClient.Call("task_failed", new() { ["reason"] = "stop" }));
            var options = new ComputerUseOptions
            {
                Platform = DesktopPlatform.Linux, SettleDelay = TimeSpan.FromMilliseconds(400),
                TypingDelay = TimeSpan.FromMilliseconds(5), FocusReadTimeout = Timeout,
            };
            var agent = new ComputerUseAgent(new LinuxComputer(), new FakeAgentFactory(model), new NoAppsLauncher(), options, focusReader: reader);
            await agent.RunAsync(new ComputerUseTaskRequest
            {
                TaskId = "linux-typing", Instructions = "Type Hello Jenifa! in Mousepad.",
                Llm = new LlmSettings { Provider = LlmProviders.OpenAICompatible, Model = "test-model", ApiKey = "" },
            });

            var answers = model.Requests[^1].SelectMany(m => m.Contents.OfType<Microsoft.Extensions.AI.FunctionResultContent>())
                .Select(c => c.Result?.ToString() ?? "").ToList();
            Assert.StartsWith("Nothing was typed: this field already holds text FlowDesk did not type: \"Meeting notes", answers[0]);
            Assert.Contains("Start a new document for this task first (File > New or Ctrl+N)", answers[0]);
            Assert.StartsWith("Typed \"Hello Jenifa!\"", answers[3]);
            Assert.StartsWith("Nothing was typed: this field already has \"Hello Jenifa!\"", answers[4]);

            var typed = WaitFor(() => reader.Read(Timeout), f => f?.Value is not null, seconds: 5);
            Assert.Equal("Hello Jenifa!", typed?.Value); // in the new document, once
            Assert.Equal(theirs, File.ReadAllText(file)); // their file is as it was
        }
        finally
        {
            editor.Kill(entireProcessTree: true);
            File.Delete(file);
        }
    }

    [LinuxAccessibilityFact]
    public async Task Reads_back_what_it_typed_and_needs_no_final_check_once_proven()
    {
        var reader = LinuxFocusReader.Create();
        reader.Read(Timeout);
        using var editor = Start("mousepad", "--disable-server");
        try
        {
            WaitForWindow(editor.Id);
            WaitFor(() => reader.Read(Timeout), f => f?.ProcessId == editor.Id && f.Value is not null, seconds: 15);

            var model = new ScriptedChatClient(
                ScriptedChatClient.Call("type_text", new() { ["text"] = "Invoice 00123 for Ada Lovelace" }),
                ScriptedChatClient.Call("note_saved", new() { ["what"] = "The text is in the editor" }),
                ScriptedChatClient.Call("task_complete", new() { ["summary"] = "Typed it." }));
            var checker = new ScriptedChatClient(ScriptedChatClient.Say("NOT CONFIRMED: should not be asked"));
            var options = new ComputerUseOptions
            {
                Platform = DesktopPlatform.Linux, TypingDelay = TimeSpan.FromMilliseconds(5), FocusReadTimeout = Timeout,
            };
            var agent = new ComputerUseAgent(new LinuxComputer(), new FakeAgentFactory(model, checker), new NoAppsLauncher(), options,
                focusReader: reader);
            var result = await agent.RunAsync(new ComputerUseTaskRequest
            {
                TaskId = "linux-readback", Instructions = "Type the invoice line in Mousepad.",
                Llm = new LlmSettings { Provider = LlmProviders.OpenAICompatible, Model = "test-model", ApiKey = "" },
            });

            var answers = model.Requests[^1].SelectMany(m => m.Contents.OfType<Microsoft.Extensions.AI.FunctionResultContent>())
                .Select(c => c.Result?.ToString() ?? "").ToList();
            Assert.StartsWith("Typed \"Invoice 00123 for Ada Lovelace\". It reads back \"Invoice 00123 for Ada Lovelace\".", answers[0]);
            Assert.Equal(TaskOutcome.Succeeded, result.Outcome);
            Assert.Empty(checker.Requests);
            Assert.True(result.Timing!.ReadingScreen > TimeSpan.Zero);
        }
        finally
        {
            editor.Kill(entireProcessTree: true);
        }
    }

    [LinuxAccessibilityFact(NeedsLibreOfficeGtk = true)]
    public void Reports_the_current_spreadsheet_cell_its_address_and_its_value()
    {
        var reader = LinuxFocusReader.Create();
        reader.Read(Timeout);
        var profile = Path.Combine(Path.GetTempPath(), $"flowdesk-lo-{Guid.NewGuid():N}");
        using var calc = Start("soffice", $"-env:UserInstallation=file://{profile}", "--norestore", "--nologo", "--calc");
        try
        {
            var computer = new LinuxComputer();
            // soffice hands over to soffice.bin: wait until the focus is in the sheet. Until the cursor moves, Calc
            // names no current cell, so the sheet itself is reported.
            var start = WaitFor(() => reader.Read(Timeout), f => f?.Role == "table", seconds: 60);
            Assert.True(start?.Role == "table", $"The focus was not in the sheet: {start}");
            Assert.Contains("Sheet1", start.Name);

            // Go to B3 the keyboard way (Ctrl+Home, then right once and down twice), and type a value.
            computer.PressKeys([VirtualKey.Control, VirtualKey.Home]);
            Thread.Sleep(300);
            computer.PressKeys([VirtualKey.Right]);
            computer.PressKeys([VirtualKey.Down]);
            computer.PressKeys([VirtualKey.Down]);
            Thread.Sleep(300);
            computer.TypeText("'00123", TimeSpan.FromMilliseconds(5));
            computer.PressKeys([VirtualKey.Enter]);
            computer.PressKeys([VirtualKey.Up]);

            var focus = WaitFor(() => reader.Read(Timeout), f => f is { Row: 2, Column: 1 } && f.Value == "00123", seconds: 15);
            Assert.NotNull(focus);
            Assert.Equal(2, focus.Row);
            Assert.Equal(1, focus.Column);
            Assert.Equal("00123", focus.Value);
            Assert.Contains("B3", focus.Name);

            var line = FocusDescription.Format(focus, new ScreenScaler(computer.GetScreenSize(), 1280, 800), DesktopPlatform.Linux);
            Assert.Contains("(row 3, column 2, B in a spreadsheet)", line);
            Assert.Contains("value \"00123\"", line);

            // Through the Name Box, as the instructions say. LibreOffice's GTK Name Box is not in its accessibility
            // tree, so nothing is reported while it has the focus: what matters is that the old cell is not.
            computer.PressKeys([VirtualKey.Control, VirtualKey.Shift, VirtualKey.F5]);
            var box = WaitFor(() => reader.Read(Timeout), f => f is not { Row: 2, Column: 1 }, seconds: 10);
            Assert.False(box is { Row: 2, Column: 1 }, $"Still reported in B3: {box}");
            computer.TypeText("D7", TimeSpan.FromMilliseconds(5));
            computer.PressKeys([VirtualKey.Enter]);
            var moved = WaitFor(() => reader.Read(Timeout), f => f is { Row: 6, Column: 3 }, seconds: 10);
            Assert.True(moved is { Row: 6, Column: 3 }, $"Not in D7: {moved}");
            Assert.Contains("D7", moved.Name);
            Assert.Equal("", moved.Value);
        }
        finally
        {
            calc.Kill(entireProcessTree: true);
            foreach (var p in System.Diagnostics.Process.GetProcessesByName("soffice.bin"))
                try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            try { Directory.Delete(profile, recursive: true); } catch (IOException) { }
        }
    }

    [LinuxAccessibilityFact(NeedsLibreOfficeGtk = true)]
    public async Task Type_rows_fills_a_block_from_the_current_cell_checked_row_by_row()
    {
        var file = Path.Combine(Path.GetTempPath(), $"flowdesk-rows-{Guid.NewGuid():N}.ods");
        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("open_application", new() { ["name"] = "LibreOffice Calc" }),
            ScriptedChatClient.Call("wait", new() { ["seconds"] = 3 }),
            ScriptedChatClient.Call("press_keys", new() { ["keys"] = "ctrl+home" }),
            ScriptedChatClient.Call("press_keys", new() { ["keys"] = "right" }),
            ScriptedChatClient.Call("press_keys", new() { ["keys"] = "down", ["repeat"] = 2 }),
            ScriptedChatClient.Call("type_rows", new()
            {
                ["rows"] = new[]
                {
                    new[] { "Name", "Code", "Qty" },
                    new[] { "Apple", "'00123", "5" },
                    new[] { "Pear", "'00456", "=2+5" },
                },
            }),
            ScriptedChatClient.Call("press_keys", new() { ["keys"] = "ctrl+s" }),
            ScriptedChatClient.Call("wait", new() { ["seconds"] = 3 }),
            ScriptedChatClient.Call("type_text", new() { ["text"] = file, ["clearFirst"] = true }),
            ScriptedChatClient.Call("press_keys", new() { ["keys"] = "enter" }),
            ScriptedChatClient.Call("wait", new() { ["seconds"] = 3 }),
            ScriptedChatClient.Call("task_complete", new() { ["summary"] = "Entered the block and saved." }));
        var options = Options;
        options.SettleDelay = TimeSpan.FromMilliseconds(400);
        options.TypingDelay = TimeSpan.FromMilliseconds(5);
        var launcher = new ApplicationLauncher([Calc], new LinuxInstalledApplications());
        var agent = new ComputerUseAgent(new LinuxComputer(), new FakeAgentFactory(model), launcher, options,
            windowGuard: new LinuxWindowGuard([Calc]), applicationWindows: new LinuxApplicationWindows(), focusReader: LinuxFocusReader.Create());
        try
        {
            var result = await agent.RunAsync(new ComputerUseTaskRequest
            {
                TaskId = "linux-rows",
                Instructions = "From B3, enter the table Name/Code/Qty with Apple 00123 5 and Pear 00456 =2+5, then save.",
                Llm = new LlmSettings { Provider = LlmProviders.OpenAICompatible, Model = "test-model", ApiKey = "" },
            });
            Assert.True(result.Outcome == TaskOutcome.Succeeded, $"{result.Outcome}: {result.Summary}");

            var answer = model.Requests[^1].SelectMany(m => m.Contents.OfType<Microsoft.Extensions.AI.FunctionResultContent>())
                .Select(c => c.Result?.ToString() ?? "").Single(t => t.StartsWith("Typed ") && t.Contains(" of 3 rows"));
            Assert.StartsWith("Typed 3 of 3 rows (9 cells).", answer);

            WaitFor(() => File.Exists(file) ? ReadContent(file) : "", c => c.Contains("Pear"), seconds: 20);
            var cells = ReadCells(file);
            Assert.Equal("Name", cells.GetValueOrDefault("B3").Text);
            Assert.Equal("Qty", cells.GetValueOrDefault("D3").Text);
            Assert.Equal("Apple", cells.GetValueOrDefault("B4").Text);
            Assert.Equal("00123", cells.GetValueOrDefault("C4").Text);
            Assert.Equal("5", cells.GetValueOrDefault("D4").Text);
            Assert.Equal("Pear", cells.GetValueOrDefault("B5").Text);
            Assert.Equal("00456", cells.GetValueOrDefault("C5").Text);
            Assert.Equal("7", cells.GetValueOrDefault("D5").Text);
            Assert.Equal("of:=2+5", cells.GetValueOrDefault("D5").Formula);
            Assert.Equal(9, cells.Count);
        }
        finally
        {
            foreach (var w in SafeList()) if (Path.GetFileName(w.ExecutablePath)?.StartsWith("soffice") == true) KillProcess(w.ProcessId);
            foreach (var p in System.Diagnostics.Process.GetProcessesByName("soffice.bin"))
                try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            File.Delete(file);
        }
    }
}
