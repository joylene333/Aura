namespace Aura.Contracts;

/// <summary>
/// Names and conventions for the SignalR hub that the web app hosts and
/// the Aura desktop agent connects out to.
/// </summary>
/// <remarks>
/// The desktop agent always dials out (wss://) to the web app, so nothing has to
/// listen on the user's machine and it works behind NAT, proxies and firewalls.
/// It authenticates with a per-device token (sent as a bearer token); the web app
/// maps that token to a device id and an owning user.
/// </remarks>
public static class AgentHubProtocol
{
    /// <summary>Default path the web app maps the hub to.</summary>
    public const string DefaultHubPath = "/hubs/aura-agent";

    /// <summary>Query-string key the agent sends its machine name in (display only).</summary>
    public const string MachineNameQueryKey = "machine";

    /// <summary>Protocol version, bumped on breaking changes to these contracts.</summary>
    public const int Version = 1;

    /// <summary>Hub methods the desktop agent invokes on the server.</summary>
    public static class ServerMethods
    {
        public const string ReportProgress = nameof(IAuraAgentHub.ReportProgress);
        public const string ReportResult = nameof(IAuraAgentHub.ReportResult);
        public const string ReportStatus = nameof(IAuraAgentHub.ReportStatus);
    }

    /// <summary>Methods the server invokes on the desktop agent.</summary>
    public static class ClientMethods
    {
        public const string StartTask = nameof(IAuraAgentClient.StartTask);
        public const string CancelTask = nameof(IAuraAgentClient.CancelTask);
    }
}

/// <summary>
/// What the web app can ask a connected desktop agent to do.
/// Use as the type argument of <c>Hub&lt;IAuraAgentClient&gt;</c> on the server.
/// </summary>
public interface IAuraAgentClient
{
    /// <summary>Starts a computer-use task. The agent answers with progress and a final result.</summary>
    Task StartTask(ComputerUseTaskRequest request);

    /// <summary>Asks the agent to stop a running task as soon as possible.</summary>
    Task CancelTask(string taskId);
}

/// <summary>
/// What the desktop agent reports back. Implement these as public methods on
/// your hub class (the sample web app shows how).
/// </summary>
public interface IAuraAgentHub
{
    Task ReportProgress(TaskProgress progress);
    Task ReportResult(TaskResult result);
    Task ReportStatus(AgentStatus status);
}
