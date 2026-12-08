namespace FlowDesk.Agent.Linux;

/// <summary>Reads processes from /proc.</summary>
public static class LinuxProcesses
{
    /// <summary>The program a process runs (its /proc/&lt;pid&gt;/exe), or null if it is not readable.</summary>
    public static string? ExecutablePath(int processId)
    {
        if (processId <= 0) return null;
        try
        {
            var target = new FileInfo($"/proc/{processId}/exe").LinkTarget;
            if (string.IsNullOrEmpty(target)) return null;
            const string deleted = " (deleted)"; // the program was updated while running
            return target.EndsWith(deleted, StringComparison.Ordinal) ? target[..^deleted.Length] : target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The process that started this one, or 0.</summary>
    public static int ParentProcessId(int processId)
    {
        if (processId <= 0) return 0;
        try { return ParseParent(File.ReadAllText($"/proc/{processId}/stat")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }

    /// <summary>The parent from a /proc/&lt;pid&gt;/stat line: "pid (name) state ppid ...", where the name may hold spaces and brackets.</summary>
    internal static int ParseParent(string stat)
    {
        var end = stat.LastIndexOf(')');
        if (end < 0) return 0;
        var fields = stat[(end + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return fields.Length > 1 && int.TryParse(fields[1], out var parent) ? parent : 0;
    }
}
