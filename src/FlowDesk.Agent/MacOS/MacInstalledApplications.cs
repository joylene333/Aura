using System.Diagnostics;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowDesk.Agent.MacOS;

/// <summary>
/// Finds the applications installed on a Mac: the <c>.app</c> bundles in the Applications folders (and one folder
/// level below them, where some vendors group their apps), named as Finder shows them. Terminal apps and
/// system tools are left out, as command shells are on Windows (<see cref="ApplicationCatalog.IsBlocked"/>).
/// </summary>
/// <remarks>Plain file-system work, so it is tested on any system with a folder of fake bundles.</remarks>
public sealed class MacInstalledApplications : IInstalledApplications
{
    private readonly IReadOnlyList<string> _roots;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private IReadOnlyList<ApplicationEntry>? _cache;

    public MacInstalledApplications(ILogger<MacInstalledApplications>? logger = null, IReadOnlyList<string>? roots = null)
    {
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _roots = roots ?? DefaultRoots();
    }

    public static IReadOnlyList<string> DefaultRoots()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return ["/Applications", "/System/Applications", Path.Combine(home, "Applications")];
    }

    public IReadOnlyList<ApplicationEntry> List(bool refresh = false)
    {
        lock (_gate)
        {
            if (_cache is not null && !refresh) return _cache;
            var watch = Stopwatch.StartNew();
            var found = new Dictionary<string, ApplicationEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var root in _roots)
            {
                foreach (var bundle in Bundles(root, depth: 2))
                {
                    var name = Path.GetFileNameWithoutExtension(bundle.TrimEnd('/'));
                    var program = MainProgram(bundle);
                    if (ApplicationCatalog.IsBlocked(name, program ?? bundle, bundle)) continue;
                    found.TryAdd(name, new ApplicationEntry(name, bundle, null, program, ApplicationSource.Installed));
                }
            }
            _cache = found.Values.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
            _logger.LogInformation("Found {Count} installed applications in {Ms} ms", _cache.Count, watch.ElapsedMilliseconds);
            return _cache;
        }
    }

    /// <summary>Bundles in a folder and, for folders that are not bundles, in their subfolders.</summary>
    private IEnumerable<string> Bundles(string folder, int depth)
    {
        IEnumerable<string> entries;
        try { entries = Directory.EnumerateDirectories(folder).ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (ex is not DirectoryNotFoundException) _logger.LogDebug(ex, "Could not read {Folder}", folder);
            yield break;
        }
        foreach (var entry in entries)
        {
            if (MacPaths.IsBundle(entry)) yield return entry;
            else if (depth > 1 && !Path.GetFileName(entry).StartsWith('.'))
                foreach (var inner in Bundles(entry, depth - 1)) yield return inner;
        }
    }

    /// <summary>The program a bundle runs (Contents/MacOS/&lt;CFBundleExecutable&gt;), which its windows' process runs.</summary>
    public static string? MainProgram(string bundle)
    {
        var macos = Path.Combine(bundle, "Contents", "MacOS");
        var name = BundleExecutable(Path.Combine(bundle, "Contents", "Info.plist"));
        if (name is not null) return Path.Combine(macos, name);
        try
        {
            // Without a readable Info.plist, a bundle with one program runs that one.
            var programs = Directory.GetFiles(macos);
            return programs.Length == 1 ? programs[0] : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>CFBundleExecutable from an Info.plist: XML read directly, binary converted by the system's plutil.</summary>
    internal static string? BundleExecutable(string infoPlist)
    {
        try
        {
            if (!File.Exists(infoPlist)) return null;
            using (var stream = File.OpenRead(infoPlist))
            {
                var head = new byte[6];
                if (stream.Read(head, 0, head.Length) == head.Length && System.Text.Encoding.ASCII.GetString(head) == "bplist")
                    return OperatingSystem.IsMacOS() ? FromPlutil(infoPlist) : null;
            }
            return FromXml(XDocument.Load(infoPlist));
        }
        catch (Exception) { return null; }
    }

    internal static string? FromXml(XDocument plist)
    {
        var dict = plist.Root?.Element("dict");
        if (dict is null) return null;
        var elements = dict.Elements().ToList();
        for (var i = 0; i + 1 < elements.Count; i++)
        {
            if (elements[i].Name == "key" && elements[i].Value == "CFBundleExecutable" && elements[i + 1].Name == "string")
            {
                var value = elements[i + 1].Value.Trim();
                return value.Length == 0 || value.Contains('/') || value.Contains("..") ? null : value;
            }
        }
        return null;
    }

    private static string? FromPlutil(string infoPlist)
    {
        var start = new ProcessStartInfo("/usr/bin/plutil") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { "-extract", "CFBundleExecutable", "raw", "-o", "-", infoPlist }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start);
        if (process is null) return null;
        var output = process.StandardOutput.ReadToEnd().Trim();
        if (!process.WaitForExit(3000) || process.ExitCode != 0) return null;
        return output.Length == 0 || output.Contains('/') || output.Contains("..") ? null : output;
    }
}
