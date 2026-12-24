using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net.Sockets;
using System.Text.Json;
using FlowDesk.Contracts;

namespace FlowDesk.Agent;

/// <summary>
/// What each model call is for ("step 3", "data check", ...), so that a model gateway can record the calls of one run
/// under the caller's trace. Set around a call with <see cref="Use"/>; it flows with the call into the HTTP request.
/// </summary>
public static class ModelCallLabel
{
    private static readonly AsyncLocal<string?> current = new();

    public static string? Current => current.Value;

    public static IDisposable Use(string label)
    {
        var before = current.Value;
        current.Value = label;
        return new Restore(before);
    }

    private sealed class Restore(string? before) : IDisposable
    {
        public void Dispose() => current.Value = before;
    }
}

/// <summary>
/// A run's model through the caller's model gateway (<see cref="LlmSettings.ModelGateway"/>): its key is a token for that
/// one run, and each call says what it is for in two headers the gateway can record. Nothing else changes: the gateway is
/// an OpenAI-compatible server.
/// </summary>
internal static class ModelGateway
{
    public const string AgentHeader = "X-FlowDesk-Agent";
    public const string StepHeader = "X-FlowDesk-Step";

    public static bool Uses(LlmSettings? llm) => llm?.ModelGateway == true;

    /// <summary>A header value: printable ASCII only, at most 64 characters.</summary>
    internal static string Clean(string? value, string fallback)
    {
        var text = new string((value ?? "").Where(c => c is >= ' ' and <= '~').ToArray()).Trim();
        if (text.Length > 64) text = text[..64];
        return text.Length == 0 ? fallback : text;
    }

    /// <summary>Adds the two headers to every request of a gateway run's client.</summary>
    internal sealed class Headers(string? agentKind) : PipelinePolicy
    {
        private readonly string agent = Clean(agentKind, "flowdesk");

        public override void Process(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
        {
            Add(message);
            ProcessNext(message, pipeline, currentIndex);
        }

        public override async ValueTask ProcessAsync(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
        {
            Add(message);
            await ProcessNextAsync(message, pipeline, currentIndex).ConfigureAwait(false);
        }

        private void Add(PipelineMessage message)
        {
            message.Request.Headers.Set(AgentHeader, agent);
            message.Request.Headers.Set(StepHeader, Clean(ModelCallLabel.Current, "call"));
        }
    }

    /// <summary>
    /// What a run says when its gateway refuses or cannot be reached, or null for any other error. A gateway run never
    /// falls back to another model: these end it.
    /// </summary>
    public static string? Problem(Exception exception, LlmSettings? llm)
    {
        if (!Uses(llm)) return null;
        for (var ex = exception; ex is not null; ex = ex.InnerException)
        {
            if (ex is ClientResultException { Status: 401 or 403 } refused)
                return $"Model access for this run has ended, or the model gateway refused it (HTTP {refused.Status}). " +
                       "Start the work again from the flow to get new access.";
            if (ex is HttpRequestException { StatusCode: null, HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError }
                or SocketException)
                return $"The model gateway at {Where(llm!.Endpoint)} cannot be reached. Check FLOWDESK_MODEL_GATEWAY_URL on the " +
                       "FlowDesk server, and that the gateway is running and reachable from this computer.";
        }
        return null;
    }

    /// <summary>The gateway's own message for a failed call ({"error": {"message": …}}), on one line of at most 300 characters.</summary>
    public static string Words(Exception exception)
    {
        for (var ex = exception; ex is not null; ex = ex.InnerException)
        {
            if (ex is not ClientResultException { Status: > 0 } failed) continue;
            try
            {
                using var body = JsonDocument.Parse(failed.GetRawResponse()?.Content ?? BinaryData.FromString("{}"));
                if (body.RootElement.TryGetProperty("error", out var error) && error.TryGetProperty("message", out var message) &&
                    message.GetString() is { } said && string.Join(' ', said.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) is { Length: > 0 } words)
                    return words.Length <= 300 ? words : words[..300] + "…";
            }
            catch (Exception unread) when (unread is JsonException or InvalidOperationException) { }
            return $"the model gateway answered HTTP {failed.Status}.";
        }
        return "it did not answer.";
    }

    private static string Where(string? endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ? $"{uri.Scheme}://{uri.Authority}" : "the address set on the server";
}

/// <summary>A run's model gateway refused it or could not be reached; the message is for the person.</summary>
internal sealed class ModelGatewayException(string message, Exception inner) : Exception(message, inner);
