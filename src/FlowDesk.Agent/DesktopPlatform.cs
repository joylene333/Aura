namespace FlowDesk.Agent;

/// <summary>The kind of computer FlowDesk operates. It decides the wording the model reads and the shortcuts it uses.</summary>
public enum DesktopPlatform
{
    Windows,
    MacOS,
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

    public static string For(DesktopPlatform platform, string text)
    {
        if (platform == DesktopPlatform.Windows || string.IsNullOrEmpty(text)) return text;
        foreach (var (windows, mac) in MacWording) text = text.Replace(windows, mac, StringComparison.Ordinal);
        return text;
    }

    /// <summary>The key that selects everything in a field: Ctrl+A on Windows, Command+A on a Mac.</summary>
    public static VirtualKey[] SelectAll(DesktopPlatform platform) =>
        platform == DesktopPlatform.MacOS ? [VirtualKey.LeftWindows, VirtualKey.A] : [VirtualKey.Control, VirtualKey.A];
}
