using System.Reflection;

namespace FlowDesk.Agent;

/// <summary>The kind of computer FlowDesk operates. It decides the wording the model reads and the shortcuts it uses.</summary>
[Obfuscation(Exclude = true, ApplyToMembers = true)]
public enum DesktopPlatform
{
    Windows,
    MacOS,
    Linux,
}

/// <summary>
/// Turns the Windows wording the model reads (shortcuts, the Start menu, the taskbar) into the wording for another
/// platform. On Windows the text is returned as it is.
/// </summary>
internal static class PlatformText
{
    private static readonly (string Windows, string Mac)[] MacWording =
    [
        ("\"ctrl+s\", \"alt+f4\"", "\"cmd+s\", \"cmd+w\""),
        ("Ctrl+", "Cmd+"),
        ("ctrl+", "cmd+"),
        ("its Start menu entry", "its Applications folder"),
        ("in the Start menu", "in the Applications folder or with Spotlight"),
        ("clicking the taskbar", "clicking the Dock"),
        ("Windows did not let", "macOS did not let"),
        ("(from Windows, not the screenshot)", "(from macOS, not the screenshot)"),
        ("operated a Windows computer", "operated a Mac"),
    ];

    /// <summary>On Linux the shortcuts are the same as on Windows (Ctrl); the desktop around the apps differs.</summary>
    private static readonly (string Windows, string Linux)[] LinuxWording =
    [
        ("its Start menu entry", "its applications menu entry"),
        ("in the Start menu", "in the applications menu"),
        ("clicking the taskbar", "clicking the panel or dock"),
        ("Windows did not let", "The desktop did not let"),
        ("(from Windows, not the screenshot)", "(from the desktop, not the screenshot)"),
        ("operated a Windows computer", "operated a Linux computer"),
    ];

    public static string For(DesktopPlatform platform, string text)
    {
        if (platform == DesktopPlatform.Windows || string.IsNullOrEmpty(text)) return text;
        var wording = platform == DesktopPlatform.MacOS ? MacWording : LinuxWording;
        foreach (var (windows, other) in wording) text = text.Replace(windows, other, StringComparison.Ordinal);
        return text;
    }

    /// <summary>The platform of the computer FlowDesk runs on.</summary>
    public static DesktopPlatform Current =>
        OperatingSystem.IsMacOS() ? DesktopPlatform.MacOS : OperatingSystem.IsLinux() ? DesktopPlatform.Linux : DesktopPlatform.Windows;

    /// <summary>The key that selects everything in a field: Ctrl+A on Windows, Command+A on a Mac.</summary>
    public static VirtualKey[] SelectAll(DesktopPlatform platform) =>
        platform == DesktopPlatform.MacOS ? [VirtualKey.LeftWindows, VirtualKey.A] : [VirtualKey.Control, VirtualKey.A];
}
