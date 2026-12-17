using System.Text.Json;
using System.Text.Json.Serialization;

namespace FlowDesk.Contracts;

/// <summary>
/// The WebSocket protocol between FlowDesk and the server that hands it tasks (the FlowDesk server,
/// <c>integrations/server</c>). Each WebSocket text frame holds one JSON <see cref="SocketMessage"/>
/// in camelCase, with enums as strings.
/// </summary>
/// <remarks>
/// FlowDesk dials out to <c>wss://server/flowdesk/ws?machine=NAME</c> with
/// <c>Authorization: Bearer &lt;device token&gt;</c>. The server answers 401/403 to a bad token.
/// </remarks>
public static class AgentSocketProtocol
{
    /// <summary>Path used when the pairing URL has none.</summary>
    public const string DefaultPath = "/flowdesk/ws";

    /// <summary>Query-string key the agent sends its machine name in (display only).</summary>
    public const string MachineNameQueryKey = "machine";

    /// <summary>Protocol version, sent in <see cref="MessageTypes.Hello"/>.</summary>
    public const int Version = 1;

    public static class MessageTypes
    {
        // FlowDesk -> server
        public const string Hello = "hello";
        public const string Status = "status";
        public const string Progress = "task.progress";
        public const string InputRequest = "task.input_request";
        public const string Result = "task.result";
        public const string SearchResult = "search.result";

        // server -> FlowDesk
        public const string Start = "task.start";
        public const string Cancel = "task.cancel";
        public const string Reply = "task.reply";
        public const string SearchStart = "search.start";
    }

    /// <summary>What a FlowDesk can do besides running tasks, listed in <see cref="AgentStatus.Features"/>.</summary>
    public static class Features
    {
        /// <summary>It answers <see cref="MessageTypes.SearchStart"/>.</summary>
        public const string WebSearch = "webSearch";
    }

    public static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }
}

/// <summary>One frame of <see cref="AgentSocketProtocol"/>. Only the fields for its <see cref="Type"/> are set.</summary>
public sealed class SocketMessage
{
    public required string Type { get; init; }

    /// <summary>For hello and status.</summary>
    public AgentStatus? Status { get; init; }

    /// <summary>For task.start.</summary>
    public ComputerUseTaskRequest? Task { get; init; }

    /// <summary>For task.cancel.</summary>
    public string? TaskId { get; init; }

    public TaskProgress? Progress { get; init; }
    public UserInputRequest? Request { get; init; }
    public UserInputReply? Reply { get; init; }
    public TaskResult? Result { get; init; }

    /// <summary>For search.start.</summary>
    public WebSearchRequest? Search { get; init; }

    /// <summary>For search.result.</summary>
    public WebSearchResult? SearchResult { get; init; }
}
