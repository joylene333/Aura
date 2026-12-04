using Aura.Contracts;

namespace Aura.Agent.Hosting;

/// <summary>
/// A connection from this computer to a web app that hands Aura tasks. Two transports exist:
/// <see cref="AuraAgentHost"/> (SignalR, for ASP.NET Core web apps) and
/// <see cref="SocketAgentHost"/> (plain WebSocket, for any server, such as a LangGraph server).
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
