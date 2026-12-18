namespace FlowDesk.Agent.Linux;

/// <summary>
/// Programs built on Chromium (Chrome, Edge, Brave, Vivaldi, Opera, Chromium itself) and on Electron. On Linux they
/// describe their web content to AT-SPI only while Orca runs or when started with <see cref="AccessibilityFlag"/>:
/// unlike on Windows and macOS, a program asking does not turn it on. So when FlowDesk starts one, it adds the flag,
/// and FlowDesk's control list then holds the page's fields with their labels. A browser that was already running
/// keeps its own setting, and FlowDesk works from the screenshot there.
/// </summary>
public static class ChromiumPrograms
{
    public const string AccessibilityFlag = "--force-renderer-accessibility";

    /// <summary>
    /// Whether the program (a path, or a name looked up on PATH) is Chromium-based: its real folder holds Chromium's
    /// engine files. Recognised by the engine, not by the application's name.
    /// </summary>
    public static bool Is(string program, string? path = null)
    {
        try
        {
            var file = program.Contains('/') ? program : FindOnPath(program, path ?? Environment.GetEnvironmentVariable("PATH"));
            if (file is null || !File.Exists(file)) return false;
            var real = new FileInfo(file).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? Path.GetFullPath(file);
            return Path.GetDirectoryName(real) is { } folder && HasEngine(folder);
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    internal static bool HasEngine(string folder) =>
        File.Exists(Path.Combine(folder, "icudtl.dat")) &&
        (File.Exists(Path.Combine(folder, "resources.pak")) || File.Exists(Path.Combine(folder, "chrome_100_percent.pak"))) &&
        (File.Exists(Path.Combine(folder, "v8_context_snapshot.bin")) || File.Exists(Path.Combine(folder, "snapshot_blob.bin")));

    private static string? FindOnPath(string name, string? path) =>
        (path ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries).Select(dir => Path.Combine(dir, name)).FirstOrDefault(File.Exists);
}
