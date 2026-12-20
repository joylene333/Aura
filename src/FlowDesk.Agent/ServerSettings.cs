using FlowDesk.Contracts;

namespace FlowDesk.Agent;

/// <summary>
/// Checks on the settings the server sends (<see cref="ComputerSettings"/>) before FlowDesk uses them. The server checks
/// too, but only this computer knows its real folders, so these checks decide.
/// </summary>
public static class ServerSettings
{
    /// <summary>
    /// The listed applications FlowDesk may open, without command shells and system tools (which it never opens), and the
    /// names of those it left out.
    /// </summary>
    public static (List<AllowedApplication> Allowed, List<string> Refused) Applications(IEnumerable<ListedApplication> listed)
    {
        var allowed = new List<AllowedApplication>();
        var refused = new List<string>();
        foreach (var app in listed)
        {
            var name = (app.Name ?? "").Trim();
            var path = (app.Path ?? "").Trim().Trim('"');
            if (name.Length == 0 || path.Length == 0) continue;
            if (ApplicationCatalog.IsBlocked(name, path, path)) refused.Add(name);
            else allowed.Add(new AllowedApplication(name, path, string.IsNullOrWhiteSpace(app.Arguments) ? null : app.Arguments.Trim()));
        }
        return (allowed, refused);
    }

    /// <summary>
    /// The folder web routines may save into, as a full path, or why not: it must be a folder on this computer (not a
    /// network folder), and not a system, program or start-up folder, a whole drive, or a hidden folder. Empty means
    /// FlowDesk's default (Downloads/FlowDesk), and is always fine.
    /// </summary>
    public static (string Folder, string? Problem) DownloadFolder(string? folder) =>
        DownloadFolder(folder, PlatformText.Current, Home(), RefusedFolders(PlatformText.Current));

    internal static (string Folder, string? Problem) DownloadFolder(string? folder, DesktopPlatform platform, string home,
        IReadOnlyList<string> refused)
    {
        var value = (folder ?? "").Trim().Trim('"').Trim();
        if (value.Length == 0) return ("", null);
        if (value.Length > 260 || value.Any(char.IsControl)) return ("", "it is not a valid folder");

        var windows = platform == DesktopPlatform.Windows;
        if (value.StartsWith("~/", StringComparison.Ordinal) || value == "~") value = home.TrimEnd('/', '\\') + value[1..];
        if (windows) value = Environment.ExpandEnvironmentVariables(value);
        if (value.StartsWith(@"\\", StringComparison.Ordinal) || value.StartsWith("//", StringComparison.Ordinal))
            return ("", "network folders are not allowed");
        var rooted = windows
            ? value.Length >= 3 && char.IsAsciiLetter(value[0]) && value[1] == ':' && value[2] is '\\' or '/'
            : value.StartsWith('/');
        if (!rooted) return ("", "it is not the full path of a folder on this computer");

        var parts = Segments(value);
        if (parts.Any(p => p is "." or "..")) return ("", "it may not contain '.' or '..'");
        if (parts.Count <= (windows ? 1 : 0)) return ("", "it is a whole drive");
        if (!windows && parts.Any(p => p.StartsWith('.'))) return ("", "it is a hidden folder");

        var comparison = platform == DesktopPlatform.Linux ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        bool Inside(List<string> outer, List<string> inner) =>
            outer.Count > 0 && outer.Count <= inner.Count && outer.Select((p, i) => string.Equals(p, inner[i], comparison)).All(same => same);
        var homeParts = Segments(home);
        foreach (var root in refused)
        {
            var rootParts = Segments(root);
            // The user's own folder is theirs even where it lies inside a refused one (root's home is /root on Linux).
            if (homeParts.Count > 0 && Inside(rootParts, homeParts) && Inside(homeParts, parts)) continue;
            if (Inside(rootParts, parts)) return ("", "it is a system, program or start-up folder");
        }
        var full = windows ? string.Join('\\', parts) : "/" + string.Join('/', parts);
        return (windows && parts.Count == 1 ? full + "\\" : full, null);
    }

    private static List<string> Segments(string path) =>
        [.. path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).Select(p => p.Trim())];

    private static string Home() => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>Folders no download may go into, on this kind of computer.</summary>
    internal static IReadOnlyList<string> RefusedFolders(DesktopPlatform platform)
    {
        var home = Home();
        if (platform == DesktopPlatform.Windows)
        {
            Environment.SpecialFolder[] special =
            [
                Environment.SpecialFolder.Windows, Environment.SpecialFolder.System, Environment.SpecialFolder.SystemX86,
                Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
                Environment.SpecialFolder.CommonProgramFiles, Environment.SpecialFolder.CommonProgramFilesX86,
                Environment.SpecialFolder.CommonApplicationData, Environment.SpecialFolder.ApplicationData,
                Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.Startup,
                Environment.SpecialFolder.CommonStartup, Environment.SpecialFolder.StartMenu,
                Environment.SpecialFolder.CommonStartMenu, Environment.SpecialFolder.Programs,
            ];
            var folders = special.Select(Environment.GetFolderPath).Where(f => f.Length > 0).ToList();
            if (home.Length > 0) folders.Add(Path.Combine(home, "AppData"));
            return folders;
        }
        string[] system = platform == DesktopPlatform.MacOS
            ? ["/System", "/Library", "/Applications", "/bin", "/sbin", "/usr", "/etc", "/private", "/var", "/opt", "/cores", "/dev"]
            : ["/bin", "/boot", "/dev", "/etc", "/lib", "/lib32", "/lib64", "/libx32", "/proc", "/run", "/sbin", "/sys", "/usr",
               "/var", "/opt", "/srv", "/root", "/snap"];
        var refused = system.ToList();
        if (home.Length > 0 && platform == DesktopPlatform.MacOS) refused.Add(Path.Combine(home, "Library"));
        return refused;
    }
}
