using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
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

    /// <summary>
    /// Fits the call's arguments to the schema where the meaning is plain, so a small slip does not cost a round trip:
    /// a number or true/false where text is asked becomes that text ("value": 12345 for a ZIP code), text holding a
    /// whole number where a number is asked becomes the number ("x": "442"), and an object's property given under a
    /// common other name becomes the one the schema asks for ("text" for "value", "id" for "control"). Everything else
    /// is left as it is, for the tool's own checks.
    /// </summary>
    public static void Coerce(JsonElement schema, AIFunctionArguments arguments)
    {
        if (schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("properties", out var properties) ||
            properties.ValueKind != JsonValueKind.Object)
            return;
        foreach (var property in properties.EnumerateObject())
        {
            if (!arguments.TryGetValue(property.Name, out var value) || value is null) continue;
            JsonNode? node;
            try
            {
                // A model's call comes as JSON; arguments built in code are turned into it the same way.
                node = value is JsonElement element ? JsonNode.Parse(element.GetRawText()) : JsonSerializer.SerializeToNode(value);
            }
            catch (Exception ex) when (ex is NotSupportedException or JsonException or InvalidOperationException)
            {
                continue;
            }
            Changed = false;
            var fitted = Fit(property.Value, node);
            if (!ReferenceEquals(fitted, node) || Changed)
                arguments[property.Name] = fitted is null ? null : JsonSerializer.SerializeToElement(fitted);
        }
    }

    [ThreadStatic] private static bool Changed;

    /// <summary>Other names models use for an object's properties.</summary>
    private static readonly Dictionary<string, string[]> Aliases = new(StringComparer.Ordinal)
    {
        ["value"] = ["text", "content", "input", "val"],
        ["control"] = ["id", "controlId", "control_id", "number"],
        ["option"] = ["choice", "entry"],
        ["checked"] = ["check", "tick", "ticked"],
    };

    private static JsonNode? Fit(JsonElement schema, JsonNode? node)
    {
        if (node is null || schema.ValueKind != JsonValueKind.Object) return node;
        var types = Types(schema);
        switch (node)
        {
            case JsonValue value when types.Contains("string") && !types.Contains("number") && !types.Contains("integer"):
                if (value.GetValueKind() is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
                {
                    Changed = true;
                    return JsonValue.Create(value.GetValueKind() switch
                    {
                        JsonValueKind.True => "true",
                        JsonValueKind.False => "false",
                        _ => value.ToJsonString(),
                    });
                }
                return node;
            case JsonValue value when (types.Contains("integer") || types.Contains("number")) && value.GetValueKind() == JsonValueKind.String:
                var text = value.GetValue<string>().Trim();
                if (types.Contains("integer") && long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var whole))
                {
                    Changed = true;
                    return JsonValue.Create(whole);
                }
                if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) &&
                    (!types.Contains("integer") || number == Math.Floor(number)))
                {
                    Changed = true;
                    return types.Contains("integer") ? JsonValue.Create((long)number) : JsonValue.Create(number);
                }
                return node;
            case JsonValue value when types.Contains("boolean") && value.GetValueKind() == JsonValueKind.String:
                var flag = value.GetValue<string>().Trim().ToLowerInvariant();
                if (flag is "true" or "yes" or "on" or "checked" or "false" or "no" or "off" or "unchecked")
                {
                    Changed = true;
                    return JsonValue.Create(flag is "true" or "yes" or "on" or "checked");
                }
                return node;
            case JsonArray array when schema.TryGetProperty("items", out var items):
                for (var i = 0; i < array.Count; i++)
                {
                    var item = array[i];
                    var fitted = Fit(items, item);
                    if (!ReferenceEquals(fitted, item))
                    {
                        array[i] = null;
                        array[i] = fitted;
                    }
                }
                return array;
            case JsonObject obj when schema.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object:
                foreach (var (name, others) in Aliases)
                {
                    if (!props.TryGetProperty(name, out _) || obj.ContainsKey(name)) continue;
                    var alias = others.FirstOrDefault(a => obj.ContainsKey(a) && !props.TryGetProperty(a, out _));
                    if (alias is null) continue;
                    var moved = obj[alias];
                    obj.Remove(alias);
                    obj[name] = moved;
                    Changed = true;
                }
                foreach (var prop in props.EnumerateObject())
                {
                    if (!obj.TryGetPropertyValue(prop.Name, out var child)) continue;
                    var fitted = Fit(prop.Value, child);
                    if (!ReferenceEquals(fitted, child))
                    {
                        obj.Remove(prop.Name);
                        obj[prop.Name] = fitted;
                    }
                }
                return obj;
            default:
                return node;
        }
    }

    private static HashSet<string> Types(JsonElement schema)
    {
        if (!schema.TryGetProperty("type", out var type)) return [];
        return type.ValueKind == JsonValueKind.Array
            ? type.EnumerateArray().Select(t => t.GetString()).OfType<string>().ToHashSet()
            : type.GetString() is { } one ? [one] : [];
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
