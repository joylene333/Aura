using System.Text.Json;
using Microsoft.Extensions.AI;

namespace FlowDesk.Agent.Tools;

/// <summary>
/// What a tool answers, as the model reads it. A tool made with <see cref="AIFunctionFactory"/> that returns text gives
/// it back as a JSON string, and chat clients send that as it is: in quotes, its line breaks written \n and its quotes
/// \". A page view or a step's outcome then reaches the model as one long escaped line, harder for a small model to
/// read and longer than the text. These helpers give the model the text itself; other results are left as they are.
/// </summary>
internal static class ToolResults
{
    /// <summary>The text of a text result; any other result unchanged.</summary>
    public static object? Plain(object? result) =>
        result is JsonElement { ValueKind: JsonValueKind.String } text ? text.GetString() : result;

    /// <summary>The tool, answering with plain text. It works exactly as the original otherwise.</summary>
    public static AITool Plain(AITool tool) => tool is AIFunction function and not PlainFunction ? new PlainFunction(function) : tool;

    private sealed class PlainFunction(AIFunction inner) : DelegatingAIFunction(inner)
    {
        protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken) =>
            Plain(await base.InvokeCoreAsync(arguments, cancellationToken));
    }
}
