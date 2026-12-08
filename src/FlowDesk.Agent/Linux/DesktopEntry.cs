using System.Text;

namespace FlowDesk.Agent.Linux;

/// <summary>
/// An application's .desktop file (freedesktop.org Desktop Entry), which is what Linux app menus list: its name, the
/// command it runs, and whether it is meant to be shown.
/// </summary>
public sealed class DesktopEntry
{
    private readonly Dictionary<string, string> _values;

    private DesktopEntry(string path, Dictionary<string, string> values)
    {
        Path = path;
        _values = values;
    }

    public string Path { get; }
    public string? Name => Get("Name");
    public string? Exec => Get("Exec");
    public string? TryExec => Get("TryExec");
    public string? WorkingDirectory => Get("Path");
    public bool Terminal => IsTrue("Terminal");
    public IReadOnlyList<string> Categories => (Get("Categories") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>An application meant to appear in the menu: Type=Application, not hidden, with a command.</summary>
    public bool IsShownApplication =>
        string.Equals(Get("Type"), "Application", StringComparison.Ordinal) && !IsTrue("NoDisplay") && !IsTrue("Hidden") &&
        !string.IsNullOrWhiteSpace(Exec) && !string.IsNullOrWhiteSpace(Name);

    public string? Get(string key) => _values.TryGetValue(key, out var value) ? value : null;

    private bool IsTrue(string key) => string.Equals(Get(key), "true", StringComparison.OrdinalIgnoreCase);

    public static DesktopEntry? Load(string path)
    {
        try { return Parse(path, File.ReadAllText(path)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Reads the [Desktop Entry] group. Translated keys (Name[de]) are left out: the plain value is used.</summary>
    public static DesktopEntry Parse(string path, string text)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var inEntry = false;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r').Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            if (line[0] == '[') { inEntry = line == "[Desktop Entry]"; continue; }
            if (!inEntry) continue;
            var equals = line.IndexOf('=');
            if (equals <= 0) continue;
            var key = line[..equals].Trim();
            if (key.Contains('[')) continue;
            values.TryAdd(key, Unescape(line[(equals + 1)..].Trim()));
        }
        return new DesktopEntry(path, values);
    }

    private static string Unescape(string value)
    {
        if (!value.Contains('\\')) return value;
        var result = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\' && i + 1 < value.Length)
            {
                var next = value[++i];
                result.Append(next switch { 's' => ' ', 'n' => '\n', 't' => '\t', 'r' => '\r', _ => next });
                if (next is not ('s' or 'n' or 't' or 'r' or '\\')) result.Insert(result.Length - 1, '\\'); // keep \" etc. for Exec quoting
            }
            else result.Append(value[i]);
        }
        return result.ToString();
    }

    /// <summary>
    /// The command line of Exec as program and arguments, with no files to open: field codes for files and URLs
    /// (%f %F %u %U) are dropped, %c becomes the name, %k this file's path, %% a percent sign.
    /// </summary>
    public IReadOnlyList<string> Command()
    {
        var args = new List<string>();
        foreach (var token in Tokenize(Exec ?? ""))
        {
            if (token is "%f" or "%F" or "%u" or "%U" or "%i" or "%d" or "%D" or "%n" or "%N" or "%v" or "%m") continue;
            var arg = new StringBuilder();
            for (var i = 0; i < token.Length; i++)
            {
                if (token[i] == '%' && i + 1 < token.Length)
                {
                    var code = token[++i];
                    arg.Append(code switch { '%' => "%", 'c' => Name ?? "", 'k' => Path, _ => "" });
                }
                else arg.Append(token[i]);
            }
            if (arg.Length > 0) args.Add(arg.ToString());
        }
        return args;
    }

    /// <summary>Splits Exec into words: spaces separate them, double quotes group them, and inside quotes a backslash escapes " ` $ \.</summary>
    internal static List<string> Tokenize(string exec)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        bool quoted = false, started = false;
        for (var i = 0; i < exec.Length; i++)
        {
            var c = exec[i];
            if (quoted)
            {
                if (c == '\\' && i + 1 < exec.Length && exec[i + 1] is '"' or '`' or '$' or '\\') current.Append(exec[++i]);
                else if (c == '"') quoted = false;
                else current.Append(c);
            }
            else if (c == '"') { quoted = true; started = true; }
            else if (c == ' ' || c == '\t')
            {
                if (started) { tokens.Add(current.ToString()); current.Clear(); started = false; }
            }
            else { current.Append(c); started = true; }
        }
        if (started) tokens.Add(current.ToString());
        return tokens;
    }

    /// <summary>
    /// Programs that start another application rather than being it: every Flatpak app runs flatpak, every Snap
    /// snap. Such a program says nothing about which application's windows are which, so it is not used for that.
    /// </summary>
    public static bool IsLauncher(string? program) => program is not null && Launchers.Contains(System.IO.Path.GetFileName(program));

    private static readonly HashSet<string> Launchers =
        ["flatpak", "snap", "gtk-launch", "gtk4-launch", "xdg-open", "gio", "exo-open", "kde-open", "kde-open5", "kioclient", "kioclient5", "dex"];

    /// <summary>
    /// The program the command runs, found on PATH and with links followed, or null. "env VAR=value program" is
    /// looked through.
    /// </summary>
    public string? Program(Func<string, string?>? findOnPath = null)
    {
        var command = Command().ToList();
        if (command.Count > 0 && System.IO.Path.GetFileName(command[0]) == "env")
        {
            command.RemoveAt(0);
            while (command.Count > 0 && (command[0].Contains('=') || command[0].StartsWith('-')))
            {
                // -u NAME and -C FOLDER take the next word as their value.
                var takesValue = command[0] is "-u" or "--unset" or "-C" or "--chdir";
                command.RemoveAt(0);
                if (takesValue && command.Count > 0) command.RemoveAt(0);
            }
        }
        return command.Count == 0 ? null : (findOnPath ?? LinuxPaths.FindOnPath)(command[0]);
    }
}

/// <summary>Finding programs on a Linux system.</summary>
public static class LinuxPaths
{
    /// <summary>The full path of a program (a name looked up on PATH, or a path), links followed; null when not found or not runnable.</summary>
    public static string? FindOnPath(string program)
    {
        if (string.IsNullOrWhiteSpace(program)) return null;
        if (program.Contains('/')) return Runnable(program) ? Resolve(program) : null;
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "/usr/local/bin:/usr/bin:/bin").Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = System.IO.Path.Combine(folder, program);
            if (Runnable(candidate)) return Resolve(candidate);
        }
        return null;
    }

    /// <summary>A file that exists and may be run.</summary>
    public static bool Runnable(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            if (OperatingSystem.IsWindows()) return true;
            return (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static string Resolve(string path)
    {
        try { return File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? System.IO.Path.GetFullPath(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return System.IO.Path.GetFullPath(path); }
    }
}
