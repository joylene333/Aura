using Aura.Contracts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace Aura.SampleWebApp;

/// <summary>The hub Aura desktop agents connect to. Copy this into your web app.</summary>
[Authorize(AuthenticationSchemes = DeviceTokenAuthenticationHandler.SchemeName)]
public sealed class AgentHub(DeviceRegistry devices, DeviceStore pairedDevices, TaskStore tasks, ILogger<AgentHub> logger)
    : Hub<IAuraAgentClient>, IAuraAgentHub
{
    private string DeviceId => Context.User!.FindFirst(DeviceTokenAuthenticationHandler.DeviceIdClaim)!.Value;

    public override Task OnConnectedAsync()
    {
        var machine = Context.GetHttpContext()?.Request.Query[AgentHubProtocol.MachineNameQueryKey].ToString();
        devices.Connected(DeviceId, Context.ConnectionId, string.IsNullOrWhiteSpace(machine) ? DeviceId : machine, Context.Abort);
        pairedDevices.MarkConnected(DeviceId);
        logger.LogInformation("Device {DeviceId} connected", DeviceId);
        return base.OnConnectedAsync();
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        // Running tasks are left alone: Aura reconnects by itself after a network blip and then
        // delivers the rest of the progress and the result. Callers wait with a timeout instead.
        devices.Disconnected(DeviceId, Context.ConnectionId);
        logger.LogInformation("Device {DeviceId} disconnected", DeviceId);
        return base.OnDisconnectedAsync(exception);
    }

    public Task ReportStatus(AgentStatus status)
    {
        devices.UpdateStatus(DeviceId, status);
        return Task.CompletedTask;
    }

    public Task ReportProgress(TaskProgress progress)
    {
        // A device may only report on tasks that were sent to it.
        if (!tasks.AddProgress(DeviceId, progress))
            logger.LogWarning("Device {DeviceId} reported progress for unknown task {TaskId}", DeviceId, progress.TaskId);
        return Task.CompletedTask;
    }

    public Task ReportResult(TaskResult result)
    {
        if (!tasks.Complete(DeviceId, result))
            logger.LogWarning("Device {DeviceId} reported a result for unknown task {TaskId}", DeviceId, result.TaskId);
        return Task.CompletedTask;
    }
}
