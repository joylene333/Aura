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
    IOptionsMonitor<AuraServerOptions> options,
    DeviceStore deviceStore,
    LlmSettingsStore llmSettings)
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

        if (ResolveLlm(deviceId) is not { } llm)
            return new DispatchResult(false, null,
                "No model is set up. Enter one under Model on the test console, or configure Aura:Llm on the server.");

        var request = new ComputerUseTaskRequest
        {
            TaskId = Guid.NewGuid().ToString("N"),
            Instructions = instructions,
            Data = data,
            Application = application,
            Llm = llm,
            MaxSteps = maxSteps,
            Metadata = metadata,
        };

        tasks.Add(request.TaskId, deviceId, instructions);
        await hub.Clients.Client(connectionId).StartTask(request);
        return new DispatchResult(true, request.TaskId, null);
    }

    /// <summary>
    /// The model for a task: the one the computer's owner entered on the web page, otherwise the
    /// server's configuration. Null when neither is usable.
    /// </summary>
    private LlmSettings? ResolveLlm(string deviceId)
    {
        if (deviceStore.Get(deviceId)?.Owner is { } owner && llmSettings.Get(owner) is { } mine)
            return mine.ToSettings();

        var configured = options.CurrentValue.Llm;
        var keyOptional = configured.Provider.Trim().Equals(LlmProviders.OpenAICompatible, StringComparison.OrdinalIgnoreCase)
                          && !string.IsNullOrWhiteSpace(configured.Endpoint);
        return string.IsNullOrWhiteSpace(configured.ApiKey) && !keyOptional ? null : configured.ToSettings();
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
