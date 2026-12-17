using System.Text.Json;

namespace FlowDesk.Agent.Search;

/// <summary>
/// Which search engines turned FlowDesk away recently, so the next searches start with one that works instead of waiting
/// for the same captcha again. An engine that asked twice to prove FlowDesk is a person is tried last until its rest
/// ends; one that answers is back in its place at once. Kept in a small file (when given one), so a restart of FlowDesk
/// remembers it.
/// </summary>
public sealed class EngineMemory(string? path = null, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Lock _lock = new();
    private Dictionary<string, DateTimeOffset>? _restUntil;

    /// <summary>When the engine's rest ends, or null if it is not resting.</summary>
    public DateTimeOffset? RestingUntil(string engine)
    {
        lock (_lock)
        {
            return Load().TryGetValue(engine, out var until) && until > _clock.GetUtcNow() ? until : null;
        }
    }

    /// <summary>The engine turned FlowDesk away: try it last for this long.</summary>
    public void Rest(string engine, TimeSpan forHowLong)
    {
        lock (_lock)
        {
            Load()[engine] = _clock.GetUtcNow() + forHowLong;
            Save();
        }
    }

    /// <summary>The engine answered: back in its place.</summary>
    public void Worked(string engine)
    {
        lock (_lock)
        {
            if (Load().Remove(engine)) Save();
        }
    }

    private Dictionary<string, DateTimeOffset> Load()
    {
        if (_restUntil is not null) return _restUntil;
        _restUntil = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        if (path is null || !File.Exists(path)) return _restUntil;
        try
        {
            var saved = JsonSerializer.Deserialize<Dictionary<string, DateTimeOffset>>(File.ReadAllText(path));
            var now = _clock.GetUtcNow();
            foreach (var (engine, until) in saved ?? [])
                if (until > now) _restUntil[engine] = until;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // An unreadable file only costs a captcha: start afresh.
        }
        return _restUntil;
    }

    private void Save()
    {
        if (path is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var now = _clock.GetUtcNow();
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(_restUntil!.Where(e => e.Value > now).ToDictionary()));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not remembered across a restart; still remembered while FlowDesk runs.
        }
    }
}
