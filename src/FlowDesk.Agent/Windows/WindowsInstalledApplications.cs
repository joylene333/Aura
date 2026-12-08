using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowDesk.Agent.Windows;

/// <summary>
/// The applications in the Start menu, the same "All apps" list a person sees: the shortcuts in the Start
/// menu folders (for everyone and for this user), then the shell's Apps folder, which adds Store apps.
/// Command shells, script hosts and system tools are left out (<see cref="ApplicationCatalog.IsBlocked"/>).
/// The list is kept for 10 minutes.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsInstalledApplications(ILogger<WindowsInstalledApplications>? logger = null) : IInstalledApplications
{
    private static readonly TimeSpan KeepFor = TimeSpan.FromMinutes(10);
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;
    private readonly Lock _gate = new();
    private IReadOnlyList<ApplicationEntry> _cached = [];
    private DateTime _scannedAt = DateTime.MinValue;

    public IReadOnlyList<ApplicationEntry> List(bool refresh = false)
    {
        lock (_gate)
        {
            if (!refresh && DateTime.UtcNow - _scannedAt < KeepFor) return _cached;
            // A refresh asked for within a few seconds of the last scan returns the same list.
            if (refresh && DateTime.UtcNow - _scannedAt < TimeSpan.FromSeconds(15)) return _cached;
            _cached = RunOnStaThread(Scan) ?? _cached;
            _scannedAt = DateTime.UtcNow;
            return _cached;
        }
    }

    private List<ApplicationEntry> Scan()
    {
        var found = new Dictionary<string, ApplicationEntry>(StringComparer.OrdinalIgnoreCase);
        var blocked = 0;

        dynamic? wsh = null;
        try { wsh = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!); }
        catch (Exception ex) { _logger.LogDebug(ex, "Shortcut targets cannot be read"); }

        foreach (var folder in new[] { Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), Environment.GetFolderPath(Environment.SpecialFolder.Programs) })
        {
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) continue;
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(folder, "*.*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
                    .Where(f => f.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".appref-ms", StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not read the Start menu folder {Folder}", folder);
                continue;
            }

            foreach (var file in files)
            {
                var name = Path.GetFileNameWithoutExtension(file).Trim();
                if (name.Length == 0 || found.ContainsKey(name)) continue;
                string? exe = null;
                if (wsh is not null && file.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        string target = wsh.CreateShortcut(file).TargetPath;
                        if (target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) exe = target;
                        // A folder, document, script or web link is not an application. (Installer-managed
                        // shortcuts, such as Office's, have no target here and are kept.)
                        else if (target.Length > 0) continue;
                    }
                    catch (Exception) { /* unreadable shortcut: still openable */ }
                }
                if (ApplicationCatalog.IsBlocked(name, exe, file)) { blocked++; continue; }
                found[name] = new ApplicationEntry(name, file, null, exe, ApplicationSource.Installed);
            }
        }

        try
        {
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!)!;
            dynamic apps = shell.NameSpace("shell:AppsFolder");
            foreach (dynamic item in apps.Items())
            {
                string name = ((string)item.Name ?? "").Trim();
                string id = ((string)item.Path ?? "").Trim();
                if (name.Length == 0 || id.Length == 0 || found.ContainsKey(name)) continue;
                if (id.StartsWith("http", StringComparison.OrdinalIgnoreCase)) continue;
                var exe = ExpandKnownFolder(id);
                exe = exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(exe) ? exe : null;
                if (ApplicationCatalog.IsBlocked(name, exe, id)) { blocked++; continue; }
                found[name] = new ApplicationEntry(name, "shell:AppsFolder\\" + id, null, exe, ApplicationSource.Installed);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read the Apps folder; using the Start menu shortcuts only");
        }

        var list = found.Values.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
        _logger.LogInformation("Found {Count} installed applications in the Start menu ({Blocked} command shells and system tools left out)",
            list.Count, blocked);
        return list;
    }

    /// <summary>The Apps folder writes desktop programs as {known folder GUID}\rest\of\path.exe.</summary>
    private static string ExpandKnownFolder(string id)
    {
        if (!id.StartsWith('{') || id.IndexOf('}') is not (> 0 and var close) || !Guid.TryParse(id[1..close], out var folder)) return id;
        return SHGetKnownFolderPath(folder, 0, IntPtr.Zero, out var path) == 0 ? path + id[(close + 1)..] : id;
    }

    /// <summary>Shell objects want a single-threaded apartment.</summary>
    private T? RunOnStaThread<T>(Func<T> work) where T : class
    {
        T? result = null;
        var thread = new Thread(() =>
        {
            try { result = work(); }
            catch (Exception ex) { _logger.LogWarning(ex, "Could not list the installed applications"); }
        }) { IsBackground = true, Name = "FlowDesk app list" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(30))) _logger.LogWarning("Listing the installed applications took too long");
        return result;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, IntPtr token, out string path);
}
