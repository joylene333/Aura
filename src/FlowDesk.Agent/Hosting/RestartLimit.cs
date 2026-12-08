using System.Globalization;

namespace FlowDesk.Agent.Hosting;

/// <summary>
/// Counts automatic restarts in a small file, so a fault that crashes FlowDesk at every start cannot make it
/// restart forever.
/// </summary>
public static class RestartLimit
{
    /// <summary>Records a restart at <paramref name="now"/> and returns true, unless <paramref name="max"/> restarts
    /// already happened within <paramref name="window"/>.</summary>
    public static bool TryRecord(string historyFile, DateTimeOffset now, int max, TimeSpan window)
    {
        var recent = new List<DateTimeOffset>();
        try
        {
            if (File.Exists(historyFile))
                foreach (var line in File.ReadAllLines(historyFile))
                    if (DateTimeOffset.TryParse(line, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) &&
                        at <= now && now - at < window)
                        recent.Add(at);
        }
        catch (Exception) { /* an unreadable history allows the restart */ }

        if (recent.Count >= max) return false;
        recent.Add(now);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(historyFile)!);
            File.WriteAllLines(historyFile, recent.Select(t => t.ToString("O", CultureInfo.InvariantCulture)));
        }
        catch (Exception) { /* not recorded: still restart */ }
        return true;
    }
}
