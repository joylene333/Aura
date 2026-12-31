using FlowDesk.Contracts;

namespace FlowDesk.Agent;

/// <summary>
/// Values written to a file under names given as text, so the file reads the same when FlowDesk's own code is
/// obfuscated for an installer. Values that are missing are left out.
/// </summary>
internal static class NamedValues
{
    public static Dictionary<string, object> Of(params (string Name, object? Value)[] values)
    {
        var named = new Dictionary<string, object>();
        foreach (var (name, value) in values)
            if (value is not null) named[name] = value;
        return named;
    }

    /// <summary>Which model a run used; never the key.</summary>
    public static Dictionary<string, object>? Of(LlmSettings? llm) =>
        llm is null ? null : Of(("provider", llm.Provider), ("model", llm.Model), ("endpoint", llm.Endpoint));
}
