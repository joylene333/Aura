using System.Text.Json;
using Aura.Contracts;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;

namespace Aura.SampleWebApp;

public sealed record DispatchResult(bool Accepted, string? TaskId, string? Error);

/// <summary>
/// The one call your chatbot backend makes once it decides a request needs computer use:
/// it packages the instructions, the scraped data and the LLM settings, and sends them to the
/// user's desktop agent.
/// </summary>
public sealed class ComputerUseDispatcher(
    IHubContext<AgentHub, IAuraAgentClient> hub,
    DeviceRegistry devices,
    TaskStore tasks,
    IOptionsMonitor<AuraServerOptions> options)
{
    public async Task<DispatchResult> DispatchAsync(
        string deviceId,
        string instructions,
        JsonElement? data,
        string? application = null,
        int? maxSteps = null,
        Dictionary<string, string>? metadata = null)
    {
        var connectionId = devices.GetConnectionId(deviceId);
        if (connectionId is null)
            return new DispatchResult(false, null, $"Device '{deviceId}' is not connected. Is Aura running on that computer?");

        var llm = options.CurrentValue.Llm;
        if (string.IsNullOrWhiteSpace(llm.ApiKey))
            return new DispatchResult(false, null, "No LLM API key is configured on the server (Aura:Llm:ApiKey).");

        var request = new ComputerUseTaskRequest
        {
            TaskId = Guid.NewGuid().ToString("N"),
            Instructions = instructions,
            Data = data,
            Application = application,
            Llm = llm.ToSettings(),
            MaxSteps = maxSteps,
            Metadata = metadata,
        };

        tasks.Add(request.TaskId, deviceId, instructions);
        await hub.Clients.Client(connectionId).StartTask(request);
        return new DispatchResult(true, request.TaskId, null);
    }

    public async Task<bool> CancelAsync(string taskId)
    {
        var record = tasks.Get(taskId);
        var connectionId = record is null ? null : devices.GetConnectionId(record.DeviceId);
        if (connectionId is null) return false;
        await hub.Clients.Client(connectionId).CancelTask(taskId);
        return true;
    }
}
