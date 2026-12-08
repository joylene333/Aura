namespace FlowDesk.Agent;

/// <summary>
/// Keeps FlowDesk's clicks and typing inside the applications this PC allows. Each check returns null
/// when the action may go ahead, or the reason it may not.
/// </summary>
/// <remarks>
/// This limits the damage a confused model, or text on screen that tries to steer it, can do: FlowDesk
/// cannot click the taskbar, a browser, a terminal or a Windows prompt, or type into them.
/// </remarks>
public interface IWindowGuard
{
    /// <summary>The applications listed in FlowDesk's settings, which are always allowed.</summary>
    IReadOnlyList<string> AllowedNames { get; }

    /// <summary>Is anything limited right now? Without listed applications, the limit starts once the task opens one.</summary>
    bool Active => true;

    /// <summary>Starts a task: from now on the applications it opens are allowed too.</summary>
    void BeginTask(TaskApplications applications) { }

    /// <summary>May FlowDesk click or scroll at this point (physical pixels)?</summary>
    string? CheckPoint(ScreenPoint point);

    /// <summary>May FlowDesk type or press keys into the window that has the focus?</summary>
    string? CheckForeground();

    /// <summary>May FlowDesk operate a control owned by this process?</summary>
    string? CheckProcess(int processId);
}

/// <summary>
/// Decides which executables are allowed, from the PC's application allow-list. An executable is
/// allowed when its full path or its file name matches an entry.
/// </summary>
public sealed class AllowedExecutables
{
    private readonly HashSet<string> _paths = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _fileNames = new(StringComparer.OrdinalIgnoreCase);

    public AllowedExecutables(IEnumerable<AllowedApplication> applications)
    {
        var names = new List<string>();
        foreach (var app in applications)
        {
            names.Add(app.Name);
            var path = Environment.ExpandEnvironmentVariables(app.Path.Trim().Trim('"'));
            if (path.Length == 0) continue;
            _paths.Add(Normalize(path));
            _fileNames.Add(Path.GetFileName(path));
            // A Linux app-menu entry is not a program: allow the program it runs.
            if (path.EndsWith(".desktop", StringComparison.Ordinal) && ApplicationEntry.ProgramOf(path) is var program && program != path)
            {
                _paths.Add(Normalize(program));
                _fileNames.Add(Path.GetFileName(program));
            }
        }
        Names = names;
    }

    public IReadOnlyList<string> Names { get; }

    public bool IsEmpty => _fileNames.Count == 0;

    public bool IsAllowed(string? executablePath) =>
        !string.IsNullOrEmpty(executablePath) &&
        (_paths.Contains(Normalize(executablePath)) || _fileNames.Contains(Path.GetFileName(executablePath)));

    private static string Normalize(string path)
    {
        try { return Path.GetFullPath(path); }
        catch (Exception) { return path; }
    }
}
