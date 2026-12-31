using System.Reflection;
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
        public const string RoutineResult = "routine.result";
        public const string RoutineProgress = "routine.progress";

        // server -> FlowDesk
        public const string Start = "task.start";
        public const string Cancel = "task.cancel";
        public const string Reply = "task.reply";
        public const string SearchStart = "search.start";
        public const string RoutineStart = "routine.start";
        public const string RoutineCancel = "routine.cancel";
        public const string SettingsApply = "settings.apply";
    }

    /// <summary>What a FlowDesk can do besides running tasks, listed in <see cref="AgentStatus.Features"/>.</summary>
    public static class Features
    {
        /// <summary>It answers <see cref="MessageTypes.SearchStart"/>.</summary>
        public const string WebSearch = "webSearch";

        /// <summary>It answers <see cref="MessageTypes.RoutineStart"/>: replays and learns web routines.</summary>
        public const string WebRoutines = "webRoutines";

        /// <summary>
        /// It also takes a request in plain words (<see cref="WebRoutineRequest.Prompt"/>), sends
        /// <see cref="MessageTypes.RoutineProgress"/> while a routine runs, and stops one on <see cref="MessageTypes.RoutineCancel"/>.
        /// </summary>
        public const string WebRoutinePrompts = "webRoutinePrompts";

        /// <summary>
        /// It takes its settings from the server (<see cref="MessageTypes.SettingsApply"/>). Until it first has, its
        /// hello carries the settings changed on the computer itself, which the server then keeps as that computer's own.
        /// </summary>
        public const string ManagedSettings = "managedSettings";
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
[Obfuscation(Exclude = true, ApplyToMembers = true)]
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

    /// <summary>For routine.start.</summary>
    public WebRoutineRequest? Routine { get; init; }

    /// <summary>For routine.result.</summary>
    public WebRoutineResult? RoutineResult { get; init; }

    /// <summary>For routine.progress.</summary>
    public WebRoutineProgress? RoutineProgress { get; init; }

    /// <summary>For routine.cancel: the run to stop.</summary>
    public string? RunId { get; init; }

    /// <summary>For settings.apply; in a hello, the settings changed on the computer before the server set any
    /// (only what differs from FlowDesk's own defaults).</summary>
    public ComputerSettings? Settings { get; init; }
}
