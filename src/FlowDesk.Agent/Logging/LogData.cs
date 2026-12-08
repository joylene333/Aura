using System.Text.Json;

namespace FlowDesk.Agent.Logging;

/// <summary>
/// The customer data of the task running in this async flow: the values in the task's data, the text
/// FlowDesk types and the answers from the chat. Unless detailed logging is on, the file log replaces
/// these exact values wherever they appear, so a model that writes "Saved Ada Lovelace" does not put
/// the name in the log. Scoped with <see cref="AsyncLocal{T}"/>, so it covers the task's own log lines
/// and is gone when the task ends.
/// </summary>
public static class LogData
{
    private static readonly AsyncLocal<Values?> Current = new();

    /// <summary>Starts collecting values for the task running in this flow.</summary>
    public static IDisposable BeginTask()
    {
        var previous = Current.Value;
        Current.Value = new Values();
        return new Scope(previous);
    }

    /// <summary>Remembers a value for the rest of the task. Very short values are ignored: they would mask ordinary words.</summary>
    public static void Add(string? value)
    {
        if (Current.Value is not { } values || string.IsNullOrWhiteSpace(value)) return;
        var trimmed = value.Trim();
        var minimum = trimmed.All(c => char.IsAsciiDigit(c) || c is ' ' or '-' or '.' or '+') ? 5 : 3;
        if (trimmed.Length >= minimum) values.Add(trimmed);
    }

    /// <summary>Remembers every string and number in the task's data.</summary>
    public static void AddJson(JsonElement? data)
    {
        if (data is not { } element) return;
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                Add(element.GetString());
                break;
            case JsonValueKind.Number:
                Add(element.GetRawText());
                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject()) AddJson(property.Value);
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray()) AddJson(item);
                break;
        }
    }

    /// <summary>Replaces the task's values in <paramref name="text"/> with their length.</summary>
    public static string Mask(string text)
    {
        if (Current.Value is not { } values || string.IsNullOrEmpty(text)) return text;
        foreach (var value in values.Snapshot)
            text = text.Replace(value, LogRedactor.Describe(value), StringComparison.OrdinalIgnoreCase);
        return text;
    }

    private sealed class Values
    {
        private readonly HashSet<string> _set = new(StringComparer.OrdinalIgnoreCase);
        private string[] _snapshot = [];

        public string[] Snapshot => Volatile.Read(ref _snapshot);

        public void Add(string value)
        {
            lock (_set)
            {
                if (_set.Add(value))
                    Volatile.Write(ref _snapshot, _set.OrderByDescending(v => v.Length).ToArray());
            }
        }
    }

    private sealed class Scope(Values? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }
}
