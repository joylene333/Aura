using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowDesk.Agent.Linux;

/// <summary>
/// The applications in a Linux desktop's app menu: the .desktop files in the XDG application folders (the user's
/// own first, then the system's, Flatpak's and Snap's), by the name the menu shows. Hidden entries, terminal
/// programs, terminals and system tools are left out, as command shells are on Windows.
/// </summary>
public sealed class LinuxInstalledApplications : IInstalledApplications
{
    private readonly IReadOnlyList<string> _folders;
    private readonly Func<string, string?> _findOnPath;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private IReadOnlyList<ApplicationEntry>? _cache;

    public LinuxInstalledApplications(ILogger<LinuxInstalledApplications>? logger = null, IReadOnlyList<string>? folders = null,
        Func<string, string?>? findOnPath = null)
    {
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _folders = folders ?? DefaultFolders(Environment.GetEnvironmentVariable);
        _findOnPath = findOnPath ?? LinuxPaths.FindOnPath;
    }

    /// <summary>Where app menus look for .desktop files, most important first.</summary>
    public static IReadOnlyList<string> DefaultFolders(Func<string, string?> env)
    {
        var home = env("HOME") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var dataHome = env("XDG_DATA_HOME") is { Length: > 0 } h ? h : Path.Combine(home, ".local", "share");
        var dataDirs = (env("XDG_DATA_DIRS") is { Length: > 0 } d ? d : "/usr/local/share:/usr/share")
            .Split(':', StringSplitOptions.RemoveEmptyEntries);
        var folders = new List<string> { Path.Combine(dataHome, "applications") };
        folders.AddRange(dataDirs.Select(dir => Path.Combine(dir, "applications")));
        folders.Add(Path.Combine(dataHome, "flatpak", "exports", "share", "applications"));
        folders.Add("/var/lib/flatpak/exports/share/applications");
        folders.Add("/var/lib/snapd/desktop/applications");
        return folders.Select(f => f.TrimEnd('/')).Distinct(StringComparer.Ordinal).ToList();
    }

    public IReadOnlyList<ApplicationEntry> List(bool refresh = false)
    {
        lock (_gate)
        {
            if (_cache is not null && !refresh) return _cache;
            var watch = Stopwatch.StartNew();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var found = new Dictionary<string, ApplicationEntry>(StringComparer.OrdinalIgnoreCase);
            var left = 0;
            foreach (var folder in _folders)
            {
                foreach (var (id, file) in DesktopFiles(folder, folder, depth: 3))
                {
                    if (!ids.Add(id)) continue; // an earlier folder's file with the same id replaces this one
                    var entry = DesktopEntry.Load(file);
                    if (entry is null || !entry.IsShownApplication || entry.Terminal) continue;
                    if (entry.TryExec is { Length: > 0 } tryExec && _findOnPath(tryExec) is null) continue;
                    var program = entry.Program(_findOnPath);
                    if (program is null) continue;
                    var name = entry.Name!.Trim();
                    if (ApplicationCatalog.IsBlocked(name, program, file) || IsSystemCategory(entry)) { left++; continue; }
                    // A Flatpak or Snap app runs a launcher; its windows are known by its process and the window it shows.
                    found.TryAdd(name, new ApplicationEntry(name, file, null, DesktopEntry.IsLauncher(program) ? null : program, ApplicationSource.Installed));
                }
            }
            _cache = found.Values.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
            _logger.LogInformation("Found {Count} installed applications in the app menu in {Ms} ms ({Left} terminals and system tools left out)",
                _cache.Count, watch.ElapsedMilliseconds, left);
            return _cache;
        }
    }

    /// <summary>Terminals, package managers and settings panels, by the menu category they declare.</summary>
    internal static bool IsSystemCategory(DesktopEntry entry) =>
        entry.Categories.Any(c => c is "TerminalEmulator" or "PackageManager" or "Settings" or "DesktopSettings" or "HardwareSettings");

    /// <summary>.desktop files with their desktop file id (the path below the folder, with / as -).</summary>
    private IEnumerable<(string Id, string File)> DesktopFiles(string root, string folder, int depth)
    {
        IEnumerable<string> files, folders;
        try
        {
            files = Directory.EnumerateFiles(folder, "*.desktop").Order(StringComparer.Ordinal).ToList();
            folders = depth > 1 ? Directory.EnumerateDirectories(folder).Order(StringComparer.Ordinal).ToList() : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (ex is not DirectoryNotFoundException) _logger.LogDebug(ex, "Could not read {Folder}", folder);
            yield break;
        }
        foreach (var file in files) yield return (Path.GetRelativePath(root, file).Replace('/', '-'), file);
        foreach (var sub in folders)
            foreach (var inner in DesktopFiles(root, sub, depth - 1)) yield return inner;
    }
}
