namespace FlowDesk.Agent.Linux;

/// <summary>
/// Linux desktops' own shortcuts, which act outside the application in front: the Super key (activities, app
/// menus, switching windows), Ctrl+Alt combinations (terminal, logging out, locking the screen, switching
/// workspaces or to a text console) and the Alt shortcuts for the run dialog and switching windows. Ctrl is the
/// ordinary shortcut key, as on Windows, so Ctrl+S or Alt+F4 stay allowed. Super is <see cref="VirtualKey.LeftWindows"/>.
/// </summary>
public static class LinuxShortcuts
{
    public static bool IsSystemShortcut(IReadOnlyList<VirtualKey> chord)
    {
        bool Has(VirtualKey key) => chord.Contains(key);
        var control = Has(VirtualKey.Control);
        var alt = Has(VirtualKey.Alt);
        var functionKey = chord.Any(k => k is >= VirtualKey.F1 and <= VirtualKey.F12);
        var arrow = Has(VirtualKey.Left) || Has(VirtualKey.Right) || Has(VirtualKey.Up) || Has(VirtualKey.Down);

        if (Has(VirtualKey.LeftWindows)) return true;
        // Terminal, log out, lock, show the desktop, text consoles, workspaces.
        if (control && alt && (Has(VirtualKey.T) || Has(VirtualKey.Delete) || Has(VirtualKey.Backspace) || Has(VirtualKey.L) ||
                               Has(VirtualKey.D) || Has(VirtualKey.Escape) || functionKey || arrow)) return true;
        // The applications menu, the run dialog, switching windows.
        if (alt && !control && (Has(VirtualKey.F1) || Has(VirtualKey.F2) || Has(VirtualKey.Tab) || Has(VirtualKey.Escape) || Has(VirtualKey.OemTilde)))
            return true;
        // The menu and the system monitor on some desktops.
        if (control && !alt && Has(VirtualKey.Escape)) return true;
        return false;
    }
}
