using System.Text;

namespace FlowDesk.Agent;

/// <summary>The result of looking up an application by the name someone used.</summary>
/// <param name="Match">The application, when exactly one fits.</param>
/// <param name="Candidates">Close names, when none or several fit.</param>
/// <param name="Problem">Why the name cannot be opened, when it was set up but cannot be used here.</param>
public sealed record ApplicationLookup(ApplicationEntry? Match, IReadOnlyList<string> Candidates, string? Problem = null);

/// <summary>
/// The applications a task may open: those listed in FlowDesk's settings, the programs given by path on the
/// server's admin page, then those found installed, looked up by the name people use. A name mapped on the
/// admin page leads either to an installed or listed application ("ERP" to "LegacyERP Client") or to a program
/// path ("Billing" to C:\Apps\Billing\billing.exe). A path is used only if it is a local .exe that exists on this
/// computer and is not a command shell or system tool, and never when FlowDesk may open only its listed applications.
/// </summary>
public sealed class ApplicationCatalog
{
    private readonly IApplicationLauncher _launcher;
    private readonly Dictionary<string, string> _names = new(StringComparer.Ordinal);
    private readonly List<ApplicationEntry> _programs = [];
    private readonly Dictionary<string, string> _problems = new(StringComparer.Ordinal);
    private readonly DesktopPlatform _platform;
    private readonly Func<string, bool> _bundleExists;

    /// <param name="programExists">Checks that a program path exists; <see cref="File.Exists"/> by default
    /// (<see cref="Directory.Exists"/> for a Mac application bundle).</param>
    /// <param name="platform">The kind of computer, for which program paths are valid; this computer's by default.</param>
    public ApplicationCatalog(IApplicationLauncher launcher, IReadOnlyDictionary<string, string>? names = null,
        Func<string, bool>? programExists = null, DesktopPlatform? platform = null)
    {
        _launcher = launcher;
        _platform = platform ?? PlatformText.Current;
        _bundleExists = programExists ?? Directory.Exists;
        programExists ??= File.Exists;
        var mapped = new List<(string, string)>();
        foreach (var (rawAlias, rawTarget) in names ?? new Dictionary<string, string>())
        {
            if (string.IsNullOrWhiteSpace(rawAlias) || string.IsNullOrWhiteSpace(rawTarget)) continue;
            var (alias, target) = (rawAlias.Trim(), rawTarget.Trim());
            var key = Normalize(alias);
            if (key.Length == 0) continue;
            if (!LooksLikePath(target))
            {
                _names[key] = target;
                mapped.Add((alias, target));
            }
            else if (CheckProgram(alias, target, programExists, out var path) is { } problem)
                _problems[key] = problem;
            else if (_programs.All(p => Normalize(p.Name) != key))
                _programs.Add(new ApplicationEntry(alias, path, null, ApplicationEntry.ProgramOf(path), ApplicationSource.AdminPage));
        }
        Names = mapped;
    }

    /// <summary>The names mapped to other names on the admin page, for the model's instructions.</summary>
    public IReadOnlyList<(string Alias, string Application)> Names { get; }

    /// <summary>The programs given by path on the admin page that this computer has and FlowDesk may open.</summary>
    public IReadOnlyList<ApplicationEntry> Programs => _programs;

    /// <summary>Why program paths from the admin page were not used, for the log.</summary>
    public IReadOnlyList<string> Problems => _problems.Values.ToList();

    public IReadOnlyList<AllowedApplication> Listed => _launcher.Applications;

    public bool OnlyListed => _launcher.OnlyListed;

    /// <summary>Can this task open anything at all?</summary>
    public bool CanOpen => _launcher.Applications.Count > 0 || _programs.Count > 0 || (!_launcher.OnlyListed && _launcher.Installed().Count > 0);

    public IReadOnlyList<ApplicationEntry> All(bool refresh = false)
    {
        var all = _launcher.Applications.Select(ApplicationEntry.FromListed).ToList();
        var taken = all.Select(a => Normalize(a.Name)).ToHashSet();
        foreach (var program in _programs.Where(p => taken.Add(Normalize(p.Name)))) all.Add(program);
        all.AddRange(_launcher.Installed(refresh).Where(a => !taken.Contains(Normalize(a.Name))));
        return all;
    }

    /// <summary>A target with a backslash, a slash or an .exe ending is a program path, not an application's name.</summary>
    public static bool LooksLikePath(string target)
    {
        var t = target.Trim().Trim('"');
        return t.Contains('\\') || t.Contains('/') || t.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Returns why a program path from the admin page cannot be used, or null with its full path.</summary>
    private string? CheckProgram(string alias, string target, Func<string, bool> programExists, out string path)
    {
        path = Environment.ExpandEnvironmentVariables(target.Trim().Trim('"'));
        if (_launcher.OnlyListed)
            return $"'{alias}' leads to {path}, but FlowDesk may open only the applications listed in its settings.";
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
            return $"'{alias}' leads to a network path ({path}); only programs on this computer can be opened.";
        if (_platform == DesktopPlatform.MacOS && path.StartsWith('/'))
            return CheckBundle(alias, ref path);
        if (_platform == DesktopPlatform.Linux && path.StartsWith('/'))
            return CheckLinuxProgram(alias, path, programExists);
        var isLocalExe = path.Length > 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\' &&
                         path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !path.Contains(@"\..", StringComparison.Ordinal) &&
                         path.IndexOfAny(['"', '<', '>', '|', '?', '*']) < 0;
        if (!isLocalExe)
            return $"'{alias}' leads to {path}, which is not the full path of a program (C:\\...\\program.exe).";
        // Windows' own folder holds system tools, not the applications people use.
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (IsBlocked(alias, path, path) ||
            (windows.Length > 0 && path.StartsWith(windows.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)))
            return $"'{alias}' leads to {ProgramName(path)}, a command shell or system tool, which FlowDesk does not open.";
        if (!programExists(path))
            return $"'{alias}' leads to {path}, which is not on this computer.";
        return null;
    }

    /// <summary>On a Mac a program from the admin page is an application bundle: /Applications/App.app.</summary>
    private string? CheckBundle(string alias, ref string path)
    {
        path = path.TrimEnd('/');
        var isBundle = MacOS.MacPaths.IsBundle(path) && !path.Contains("/..", StringComparison.Ordinal) &&
                       path.IndexOfAny(['"', '<', '>', '|', '?', '*', '\\']) < 0;
        if (!isBundle)
            return $"'{alias}' leads to {path}, which is not the full path of a Mac application (/Applications/App.app).";
        var name = Path.GetFileNameWithoutExtension(path);
        if (IsBlocked(name, MacOS.MacInstalledApplications.MainProgram(path) ?? path, path) ||
            IsBlocked(alias, path, path))
            return $"'{alias}' leads to {name}, a terminal or system tool, which FlowDesk does not open.";
        if (!_bundleExists(path))
            return $"'{alias}' leads to {path}, which is not on this computer.";
        return null;
    }

    /// <summary>On Linux a program from the admin page is a program (/usr/bin/app) or an app-menu entry (a .desktop file).</summary>
    private static string? CheckLinuxProgram(string alias, string path, Func<string, bool> programExists)
    {
        if (path.Contains("/..", StringComparison.Ordinal) || path.EndsWith('/') || path.IndexOfAny(['"', '<', '>', '|', '?', '*', '\\']) >= 0)
            return $"'{alias}' leads to {path}, which is not the full path of a program (/usr/bin/program) or a .desktop file.";
        if (!programExists(path))
            return $"'{alias}' leads to {path}, which is not on this computer.";
        var isEntry = path.EndsWith(".desktop", StringComparison.Ordinal);
        var entry = isEntry ? Linux.DesktopEntry.Load(path) : null;
        if (isEntry && (entry is null || entry.Command().Count == 0))
            return $"'{alias}' leads to {path}, which is not an application's .desktop file.";
        var program = isEntry ? entry!.Program() : path;
        if (entry?.Terminal == true || IsBlocked(alias, program, path) || (entry?.Name is { } name && IsBlocked(name, program, path)))
            return $"'{alias}' leads to {Path.GetFileName(program ?? path)}, a terminal or system tool, which FlowDesk does not open.";
        return null;
    }

    /// <summary>Finds the application for a name, looking again once if it is not found (it may be new).</summary>
    public ApplicationLookup Find(string? name)
    {
        var result = Find(name, All());
        return result.Match is null && !OnlyListed ? Find(name, All(refresh: true)) : result;
    }

    internal ApplicationLookup Find(string? name, IReadOnlyList<ApplicationEntry> all)
    {
        var query = Normalize(name);
        if (query.Length == 0) return new ApplicationLookup(null, []);
        // A program path that cannot be used here: say why, rather than open something with a similar name.
        if (_problems.TryGetValue(query, out var problem)) return new ApplicationLookup(null, [], problem);
        // A mapped name leads to the application it was mapped to; a mapping that finds nothing falls back to the name itself.
        if (_names.TryGetValue(query, out var mapped) && Match(Normalize(mapped), all) is { Match: not null } viaName)
            return viaName;
        return Match(query, all);
    }

    private static ApplicationLookup Match(string query, IReadOnlyList<ApplicationEntry> all)
    {
        if (query.Length == 0) return new ApplicationLookup(null, []);

        // Exact names first; listed applications win over installed ones of the same name.
        var exact = all.FirstOrDefault(a => Normalize(a.Name) == query);
        if (exact is not null) return new ApplicationLookup(exact, []);

        var words = query.Split(' ');
        var scored = all
            .Select(a => (App: a, Score: Score(words, query, Normalize(a.Name))))
            .Where(s => s.Score > 0)
            .OrderByDescending(s => s.Score)
            .ThenBy(s => s.App.Name.Length)
            .ToList();
        if (scored.Count == 0) return new ApplicationLookup(null, []);

        // One best fit wins. Among ties, the shortest wins when the others only add words to it
        // ("Excel 2016" over "Excel 2016 Safe Mode"); otherwise ("office" with ten Office apps) it is a question.
        var tied = scored.Where(s => s.Score == scored[0].Score).Select(s => s.App).ToList();
        var shortest = Normalize(tied[0].Name);
        if (tied.Count == 1 || tied.Skip(1).All(a => Normalize(a.Name).StartsWith(shortest + " ", StringComparison.Ordinal)))
            return new ApplicationLookup(tied[0], []);
        return new ApplicationLookup(null, scored.Take(8).Select(s => s.App.Name).Distinct().ToList());
    }

    /// <summary>4: the name starts with the query's words ("excel" in "Excel 2016"); 3: every query word is a word of the
    /// name; 2: every query word starts a word of the name; 1: the name contains the query.</summary>
    private static int Score(string[] words, string query, string name)
    {
        var nameWords = name.Split(' ');
        if (name.StartsWith(query + " ", StringComparison.Ordinal)) return 4;
        if (words.All(w => nameWords.Contains(w))) return 3;
        if (words.All(w => nameWords.Any(n => n.StartsWith(w, StringComparison.Ordinal)))) return 2;
        return name.Contains(query, StringComparison.Ordinal) ||
               name.Replace(" ", "").Contains(query.Replace(" ", ""), StringComparison.Ordinal) ? 1 : 0;
    }

    /// <summary>The program's file name, from a Windows or any other path.</summary>
    public static string ProgramName(string path)
    {
        var cut = path.LastIndexOfAny(['\\', '/']);
        return cut >= 0 ? path[(cut + 1)..] : path;
    }

    /// <summary>
    /// Lower case, letters and digits only, single spaces: "Outlook (classic)" becomes "outlook classic". A + or #
    /// after a word is part of it, so "Notepad++" and "C#" stay different from "Notepad" and "C".
    /// </summary>
    public static string Normalize(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var sb = new StringBuilder(name.Length);
        var space = false;
        foreach (var c in name.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c))
            {
                if (space && sb.Length > 0) sb.Append(' ');
                sb.Append(c);
                space = false;
            }
            else if (c is '+' or '#' && sb.Length > 0)
            {
                // "Notepad ++" is written "Notepad++" too.
                sb.Append(c);
                space = false;
            }
            else space = true;
        }
        return sb.ToString();
    }

    /// <summary>
    /// Command shells, script hosts and system tools are never opened from the installed list: through
    /// them a misled model could do anything. List one in FlowDesk's settings if a task really needs it.
    /// </summary>
    public static bool IsBlocked(string name, string? executablePath, string target)
    {
        // Mac application bundles have their own terminals and system tools; only bundles are checked against them.
        if (MacOS.MacPaths.IsBundle(target) && IsMacSystemTool(name, executablePath)) return true;
        // Likewise Linux: app-menu entries (.desktop files) and programs given by a Unix path.
        if (IsLinuxTarget(target) && IsLinuxSystemTool(name, executablePath)) return true;
        var exe = Path.GetFileNameWithoutExtension(ProgramName(executablePath ?? "")).ToLowerInvariant();
        if (BlockedPrograms.Contains(exe)) return true;
        var normalized = Normalize(name);
        if (normalized.StartsWith("uninstall", StringComparison.Ordinal) || exe.StartsWith("unins", StringComparison.Ordinal)) return true;
        if (BlockedNames.Any(b => normalized == b || normalized.StartsWith(b + " ", StringComparison.Ordinal))) return true;
        var t = target.ToLowerInvariant();
        return BlockedTargets.Any(t.Contains);
    }

    private static readonly HashSet<string> BlockedPrograms =
    [
        "cmd", "powershell", "powershell_ise", "pwsh", "wt", "windowsterminal", "conhost", "bash", "wsl", "wslhost",
        "wscript", "cscript", "mshta", "rundll32", "regsvr32", "regedit", "regedt32", "mmc", "taskmgr", "msconfig",
        "control", "gpedit", "secpol", "certmgr", "compmgmt", "devmgmt", "diskmgmt", "services", "eventvwr",
        "msiexec", "dism", "bcdedit", "netsh", "sc", "schtasks", "at", "reg", "ftp", "telnet", "ssh",
    ];

    private static readonly string[] BlockedNames =
    [
        "command prompt", "windows powershell", "powershell", "terminal", "windows terminal", "registry editor",
        "run", "task manager", "computer management", "services", "event viewer", "system configuration",
        "windows tools", "administrative tools", "control panel", "group policy",
    ];

    private static readonly string[] BlockedTargets = ["microsoft.windowsterminal", "microsoft.powershell", "windowspowershell"];

    private static bool IsMacSystemTool(string name, string? executablePath)
    {
        var normalized = Normalize(name);
        var program = Normalize(Path.GetFileNameWithoutExtension(ProgramName(executablePath ?? "")));
        return MacBlocked.Contains(normalized) || MacBlocked.Contains(program);
    }

    private static bool IsLinuxTarget(string target) =>
        target.EndsWith(".desktop", StringComparison.Ordinal) || (target.StartsWith('/') && !MacOS.MacPaths.IsBundle(target));

    private static bool IsLinuxSystemTool(string name, string? executablePath)
    {
        var normalized = Normalize(name);
        var program = Path.GetFileName(executablePath ?? "").ToLowerInvariant();
        return LinuxBlockedPrograms.Contains(program) || LinuxBlockedNames.Contains(normalized) ||
               program.StartsWith("python", StringComparison.Ordinal) || program.EndsWith("-terminal", StringComparison.Ordinal);
    }

    /// <summary>Linux terminals, shells, script runners and system tools: what a command shell or system tool is on Windows.</summary>
    private static readonly HashSet<string> LinuxBlockedPrograms =
    [
        "gnome-terminal", "gnome-terminal-server", "gnome-terminal.real", "kgx", "ptyxis", "konsole", "xterm", "uxterm", "koi8rxterm",
        "lxterm", "xfce4-terminal", "terminator", "tilix", "alacritty", "kitty", "wezterm", "wezterm-gui", "foot", "footclient",
        "lxterminal", "mate-terminal", "qterminal", "guake", "tilda", "terminology", "urxvt", "rxvt", "st", "sakura", "yakuake",
        "x-terminal-emulator", "cool-retro-term", "deepin-terminal", "blackbox", "contour", "rio",
        "bash", "sh", "dash", "zsh", "fish", "ksh", "csh", "tcsh", "perl", "ruby", "node", "osascript",
        "sudo", "su", "pkexec", "gksu", "gksudo", "kdesu", "ssh", "telnet",
        "gnome-control-center", "systemsettings", "systemsettings5", "xfce4-settings-manager", "mate-control-center",
        "cinnamon-settings", "lxqt-config", "gnome-system-monitor", "ksysguard", "plasma-systemmonitor", "xfce4-taskmanager",
        "gnome-disks", "gparted", "synaptic", "software-properties-gtk", "dconf-editor", "seahorse", "users-admin",
        "gnome-tweaks", "nm-connection-editor", "gnome-software", "plasma-discover", "update-manager", "mintupdate",
    ];

    private static readonly HashSet<string> LinuxBlockedNames =
    [
        "terminal", "console", "xterm", "uxterm", "settings", "system settings", "system monitor", "task manager", "disks",
        "passwords and keys", "software & updates", "software and updates", "software", "software updater",
        "tweaks", "advanced network configuration", "users and groups", "dconf editor",
    ];

    /// <summary>Mac terminals, script runners and system tools: what a command shell or system tool is on Windows.</summary>
    private static readonly HashSet<string> MacBlocked =
    [
        "terminal", "iterm", "iterm2", "warp", "ghostty", "alacritty", "kitty", "wezterm", "wezterm gui", "hyper", "tabby",
        "script editor", "automator", "shortcuts", "console", "activity monitor", "disk utility", "keychain access",
        "system settings", "system preferences", "directory utility", "boot camp assistant", "migration assistant",
        "screen sharing", "ssh", "bash", "zsh", "sh", "osascript",
    ];
}
