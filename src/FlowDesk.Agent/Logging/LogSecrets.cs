using System.Collections.Concurrent;

namespace FlowDesk.Agent.Logging;

/// <summary>
/// The exact secret values in use right now: the pairing token and the running task's LLM API key.
/// The file log replaces any of them with [secret] wherever they appear, including inside exception
/// messages from other libraries. A value is forgotten when its registration is disposed, so an API
/// key is held here no longer than the task that brought it.
/// </summary>
public static class LogSecrets
{
    /// <summary>Shorter values would mask ordinary words, and no real key is this short.</summary>
    public const int MinimumLength = 8;

    private static readonly ConcurrentDictionary<string, int> Values = new(StringComparer.Ordinal);
    private static volatile string[] _snapshot = [];

    public static IDisposable Register(string? secret)
    {
        if (string.IsNullOrWhiteSpace(secret) || secret.Trim().Length < MinimumLength) return Registration.None;
        var value = secret.Trim();
        Values.AddOrUpdate(value, 1, (_, count) => count + 1);
        Refresh();
        return new Registration(value);
    }

    /// <summary>Longest first, so a secret that contains another is masked whole.</summary>
    internal static string[] Current => _snapshot;

    private static void Refresh() =>
        _snapshot = Values.Keys.OrderByDescending(v => v.Length).ToArray();

    private sealed class Registration(string? value) : IDisposable
    {
        public static readonly Registration None = new(null);
        private int _disposed;

        public void Dispose()
        {
            if (value is null || Interlocked.Exchange(ref _disposed, 1) == 1) return;
            while (true)
            {
                if (!Values.TryGetValue(value, out var count)) break;
                if (count <= 1 ? Values.TryRemove(new KeyValuePair<string, int>(value, count)) : Values.TryUpdate(value, count - 1, count))
                    break;
            }
            Refresh();
        }
    }
}
