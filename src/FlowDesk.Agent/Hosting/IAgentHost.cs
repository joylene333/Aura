using System.Reflection;
using FlowDesk.Contracts;

namespace FlowDesk.Agent.Hosting;

public enum ConnectionState { Disconnected, Connecting, Connected, Reconnecting }

/// <summary>A task as shown in the UI: the request without its credentials.</summary>
public sealed record RunningTask(string TaskId, string Instructions, string? Application, string Model, DateTimeOffset StartedAt);

public static class AgentInfo
{
    /// <summary>FlowDesk's version, as reported to the server and shown in the window.</summary>
    public static string Version { get; } =
        typeof(AgentInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
}

/// <summary>
/// The connection from this computer to the server that hands FlowDesk tasks (the LangGraph server):
/// <see cref="SocketAgentHost"/>, over a WebSocket.
/// </summary>
public interface IAgentHost : IAsyncDisposable
{
    ConnectionState State { get; }
    string? StateMessage { get; }
    RunningTask? CurrentTask { get; }

    event Action<ConnectionState, string?>? ConnectionStateChanged;
    event Action<RunningTask>? TaskStarted;
    event Action<TaskProgress>? ProgressReported;
    event Action<TaskResult>? TaskFinished;

    /// <summary>Starts connecting in the background; retries until the server is reachable.</summary>
    Task StartAsync();

    /// <summary>Stops the running task (from the tray menu, the window, or a hotkey).</summary>
    void CancelCurrentTask();

    /// <summary>Waits for the running task, if any, to finish. Mainly for tests.</summary>
    Task WhenIdleAsync();
}
