namespace FlowDesk.Agent.MacOS;

/// <summary>
/// The Mac's own system shortcuts, which act outside the application in front. Command is a Mac's ordinary
/// shortcut key (Cmd+S, Cmd+N), so FlowDesk refuses only these while the window limit is on.
/// Command is <see cref="VirtualKey.LeftWindows"/> and Option is <see cref="VirtualKey.Alt"/>.
/// </summary>
public static class MacShortcuts
{
    public static bool IsSystemShortcut(IReadOnlyList<VirtualKey> chord)
    {
        var command = chord.Contains(VirtualKey.LeftWindows);
        var option = chord.Contains(VirtualKey.Alt);
        var control = chord.Contains(VirtualKey.Control);
        var shift = chord.Contains(VirtualKey.Shift);
        bool Has(VirtualKey key) => chord.Contains(key);

        // Spotlight, Finder search, input sources.
        if (Has(VirtualKey.Space) && (command || control)) return true;
        // Switching applications.
        if (command && Has(VirtualKey.Tab)) return true;
        // Force quit, lock screen, log out.
        if (command && option && Has(VirtualKey.Escape)) return true;
        if (Has(VirtualKey.Q) && ((command && control) || (command && shift))) return true;
        // Hide the other applications, show or hide the Dock.
        if (command && option && (Has(VirtualKey.H) || Has(VirtualKey.D))) return true;
        // Mission Control and switching desktops.
        if (control && !command && (Has(VirtualKey.Left) || Has(VirtualKey.Right) || Has(VirtualKey.Up) || Has(VirtualKey.Down))) return true;
        // Screenshots and screen recording, which save files outside the task.
        if (command && shift && (Has(VirtualKey.D3) || Has(VirtualKey.D4) || Has(VirtualKey.D5) || Has(VirtualKey.D6))) return true;
        return false;
    }
}
