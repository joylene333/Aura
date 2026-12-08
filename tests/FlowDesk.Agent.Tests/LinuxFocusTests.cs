using System.Runtime.Versioning;
using FlowDesk.Agent.Linux;
using static FlowDesk.Agent.Tests.LinuxDesktopTests;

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
}
