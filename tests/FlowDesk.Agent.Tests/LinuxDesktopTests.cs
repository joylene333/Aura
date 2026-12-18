using System.Diagnostics;
using System.Runtime.Versioning;
using FlowDesk.Agent.Linux;

namespace FlowDesk.Agent.Tests;

/// <summary>
/// A test that drives a real X11 desktop. It moves the mouse and types, so it runs only when asked for:
/// FLOWDESK_X11_TESTS=1 with DISPLAY set, ideally on a virtual screen (Xvfb) with a window manager.
/// </summary>
public sealed class LinuxDesktopFactAttribute : FactAttribute
{
    public LinuxDesktopFactAttribute()
    {
        if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("FLOWDESK_X11_TESTS") != "1" ||
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
            Skip = "Set FLOWDESK_X11_TESTS=1 and DISPLAY to run against an X11 desktop (for example Xvfb with openbox).";
    }
}

[Collection("X11 desktop")]
[SupportedOSPlatform("linux")]
public class LinuxDesktopTests
{
    private static readonly LinuxComputer Computer = OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("FLOWDESK_X11_TESTS") == "1"
        ? new LinuxComputer() : null!;

    [LinuxDesktopFact]
    public void Takes_a_screenshot_of_the_primary_monitor()
    {
        Run("xsetroot", "-solid", "#FF8000");
        var size = Computer.GetScreenSize();
        var shot = Computer.CaptureScreen();

        Assert.Equal(size, shot.Size);
        Assert.Equal(size.Width * size.Height * 4, shot.Bgra.Length);
        // A corner of the desktop background, as BGRA.
        Assert.Equal(new byte[] { 0x00, 0x80, 0xFF, 0xFF }, shot.Bgra[..4]);
    }

    [LinuxDesktopFact]
    public void Lists_the_displays_and_captures_any_part_of_the_desktop()
    {
        Run("xsetroot", "-solid", "#204060");
        var size = Computer.GetScreenSize();
        var displays = Computer.GetDisplays();
        var primary = Assert.Single(displays, d => d.Primary);
        Assert.Equal(1, primary.Number);
        Assert.Equal(new ScreenRect(0, 0, size.Width, size.Height), primary.Bounds);

        // A second display is captured from its place on the desktop: here, as if the right half were one.
        var right = new DisplayInfo(2, new ScreenRect(size.Width / 2, 0, size.Width / 2, size.Height), false);
        var part = Computer.CaptureDisplay(right);
        Assert.Equal(new ScreenSize(size.Width / 2, size.Height), part.Size);
        Assert.Equal(ImageEncoder.Crop(Computer.CaptureScreen(), right.Bounds).Bgra, part.Bgra);
    }

    [LinuxDesktopFact]
    public void Moves_the_mouse()
    {
        Computer.MoveMouse(new ScreenPoint(321, 234));
        Assert.Equal(new ScreenPoint(321, 234), Computer.GetCursorPosition());
    }

    [LinuxDesktopFact]
    public void Types_text_including_characters_the_keyboard_lacks_and_presses_shortcuts()
    {
        var file = Path.Combine(Path.GetTempPath(), $"flowdesk-typing-{Guid.NewGuid():N}.txt");
        File.WriteAllText(file, "");
        using var editor = Start("mousepad", file);
        try
        {
            var window = WaitForWindow(editor.Id);
            Thread.Sleep(1500);
            Computer.Click(new ScreenPoint(window.X + window.Width / 2, window.Y + window.Height / 2), MouseButton.Left, 1);
            Thread.Sleep(300);

            const string text = "Ada Lovelace, 36 Main St. #4 (ÄÖÜ ß é) 12.50€ ✓ Grüße\nSecond line\twith tab";
            Computer.TypeText(text, TimeSpan.FromMilliseconds(5));
            Computer.PressKeys([VirtualKey.Control, VirtualKey.S]);

            var saved = WaitFor(() => File.ReadAllText(file), t => t.TrimEnd('\n') == text);
            Assert.Equal(text, saved.TrimEnd('\n'));
        }
        finally
        {
            editor.Kill(entireProcessTree: true);
            File.Delete(file);
        }
    }

    // ---- helpers ------------------------------------------------------------------------------

    internal static Process Start(string program, params string[] args)
    {
        var start = new ProcessStartInfo(program) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        return Process.Start(start)!;
    }

    internal static void Run(string program, params string[] args)
    {
        using var process = Start(program, args);
        process.WaitForExit(10_000);
    }

    /// <summary>Waits for a window of the process (or its children) to be mapped, and returns its bounds.</summary>
    internal static (int X, int Y, int Width, int Height) WaitForWindow(int processId)
    {
        return WaitFor<(int X, int Y, int Width, int Height)>(() =>
        {
            using var wmctrl = Start("wmctrl", "-lpG");
            var lines = wmctrl.StandardOutput.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            foreach (var line in lines)
            {
                var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (f.Length > 6 && int.TryParse(f[2], out var pid) && (pid == processId || LinuxProcesses.ParentProcessId(pid) == processId))
                    return (int.Parse(f[3]), int.Parse(f[4]), int.Parse(f[5]), int.Parse(f[6]));
            }
            return default;
        }, w => w.Width > 0);
    }

    internal static T WaitFor<T>(Func<T> read, Func<T, bool> done, int seconds = 20)
    {
        var watch = Stopwatch.StartNew();
        T value;
        do
        {
            try { value = read(); } catch (IOException) { value = default!; }
            if (value is not null && done(value)) return value;
            Thread.Sleep(200);
        } while (watch.Elapsed < TimeSpan.FromSeconds(seconds));
        return value;
    }
}
