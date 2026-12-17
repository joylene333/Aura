using System.Text.Json;
using Microsoft.Extensions.AI;

namespace FlowDesk.Agent.Tools;

/// <summary>
/// Checks a tool call's arguments against the tool's schema, and words what the model is told when they don't fit.
/// Smaller models in particular sometimes leave out an argument or name it differently ("id" for "control").
/// </summary>
internal static class ToolCalls
{
    /// <summary>The required arguments the call leaves out (or gives as null).</summary>
    public static List<string> Missing(JsonElement schema, AIFunctionArguments arguments)
    {
        var missing = new List<string>();
        if (schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("required", out var required) ||
            required.ValueKind != JsonValueKind.Array)
            return missing;
        foreach (var name in required.EnumerateArray().Select(r => r.GetString()).OfType<string>())
            if (!arguments.TryGetValue(name, out var value) || value is null || value is JsonElement { ValueKind: JsonValueKind.Null })
                missing.Add(name);
        return missing;
    }

    /// <summary>The binding of the arguments failed: a value of the wrong kind, or one the tool cannot read.</summary>
    public static bool IsUnreadable(Exception ex) =>
        ex is ArgumentException or JsonException or FormatException or InvalidCastException or OverflowException ||
        (ex is NotSupportedException && ex.Message.Contains("JSON", StringComparison.OrdinalIgnoreCase));

    public static string MissingMessage(string tool, JsonElement schema, IReadOnlyList<string> missing, AIFunctionArguments arguments)
    {
        var given = arguments.Keys.Where(k => !missing.Contains(k)).ToList();
        return $"Nothing was done: {tool} needs {string.Join(" and ", missing.Select(m => $"\"{m}\""))}, which the call did not give" +
               (given.Count > 0 ? $" (it gave {string.Join(", ", given.Select(g => $"\"{g}\""))})" : "") + ". " +
               $"{Parameters(tool, schema)} A new screenshot follows; call it again with every argument it needs, or use another tool.";
    }

    public static string UnreadableMessage(string tool, JsonElement schema, Exception ex) =>
        $"Nothing was done: the arguments of {tool} could not be read ({ComputerTools.Abbreviate(ex.Message, 160)}). " +
        $"{Parameters(tool, schema)} A new screenshot follows; call it again with values of the right kind, or use another tool.";

    /// <summary>"press_control takes: control (required, a whole number): The control's number in the latest control list."</summary>
    internal static string Parameters(string tool, JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("properties", out var properties) ||
            properties.ValueKind != JsonValueKind.Object)
            return "";
        var required = schema.TryGetProperty("required", out var r) && r.ValueKind == JsonValueKind.Array
            ? r.EnumerateArray().Select(e => e.GetString()).OfType<string>().ToHashSet()
            : [];
        var parts = properties.EnumerateObject().Select(p =>
        {
            var kind = Kind(p.Value);
            var notes = string.Join(", ", new[] { required.Contains(p.Name) ? "required" : null, kind }.OfType<string>());
            var description = p.Value.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String ? $": {d.GetString()}" : "";
            return $"{p.Name}{(notes.Length > 0 ? $" ({notes})" : "")}{description}";
        }).ToList();
        return parts.Count == 0 ? "" : $"{tool} takes: {string.Join("; ", parts)}.";
    }

    private static string? Kind(JsonElement property)
    {
        if (!property.TryGetProperty("type", out var type)) return null;
        var names = type.ValueKind == JsonValueKind.Array
            ? type.EnumerateArray().Select(t => t.GetString()).Where(t => t is not null && t != "null").ToList()
            : [type.GetString()];
        return names.FirstOrDefault() switch
        {
            "integer" => "a whole number",
            "number" => "a number",
            "string" => "text",
            "boolean" => "true or false",
            "array" => "a list",
            "object" => "an object",
            _ => null,
        };
    }
}
