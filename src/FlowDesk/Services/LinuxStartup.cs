using Microsoft.Extensions.Logging;

namespace FlowDesk.Services;

/// <summary>
/// Starts FlowDesk when the user logs in to their Linux desktop, with an XDG autostart entry in
/// ~/.config/autostart (the Linux counterpart of the Windows Run entry in <see cref="WindowsStartup"/>), which
/// GNOME, KDE, Xfce, Cinnamon, MATE and LXQt all honour.
/// </summary>
public static class LinuxStartup
{
    public static string EntryPath => Path.Combine(ConfigHome(Environment.GetEnvironmentVariable), "autostart", "flowdesk.desktop");

    public static void Apply(bool enabled)
    {
        if (!OperatingSystem.IsLinux()) return;
        if (enabled && Command() is { Count: > 0 } command)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(EntryPath)!);
            File.WriteAllText(EntryPath, Entry(command));
        }
        else if (File.Exists(EntryPath))
        {
            File.Delete(EntryPath);
        }
        AppLogging.For(nameof(LinuxStartup)).LogInformation(
            enabled ? "FlowDesk will start when this user logs in to the desktop" : "FlowDesk will not start at login");
    }

    internal static string ConfigHome(Func<string, string?> env) =>
        env("XDG_CONFIG_HOME") is { Length: > 0 } config && Path.IsPathRooted(config)
            ? config
            : Path.Combine(env("HOME") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");

    /// <summary>This program, or "dotnet FlowDesk.dll" when it runs through the dotnet host.</summary>
    private static List<string> Command()
    {
        var program = Environment.ProcessPath;
        if (program is null) return [];
        if (Path.GetFileNameWithoutExtension(program) == "dotnet" && System.Reflection.Assembly.GetEntryAssembly()?.Location is { Length: > 0 } dll)
            return [program, dll];
        return [program];
    }

    /// <summary>The autostart entry: run FlowDesk quietly in the tray at login.</summary>
    internal static string Entry(IReadOnlyList<string> command) => $"""
        [Desktop Entry]
        Type=Application
        Name=FlowDesk
        Comment=Runs desktop tasks for your FlowDesk server
        Exec={string.Join(' ', command.Select(Quote))} {WindowsStartup.BackgroundFlag}
        Terminal=false
        X-GNOME-Autostart-enabled=true

        """;

    /// <summary>Quotes an Exec argument as the Desktop Entry specification says: in double quotes, with " ` $ \ escaped, and % doubled.</summary>
    internal static string Quote(string argument)
    {
        var escaped = argument.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("`", "\\`").Replace("$", "\\$").Replace("%", "%%");
        // The file format itself unescapes backslashes once more.
        return "\"" + escaped.Replace("\\", "\\\\") + "\"";
    }
}
