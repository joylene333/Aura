using System.ComponentModel;
using System.Text.Json;
using Aura.Contracts;
using Microsoft.Extensions.AI;

namespace Aura.SampleWebApp;

/// <summary>
/// How your existing chatbot can decide on its own to use the desktop: give its agent this tool.
/// After your scraper has the data, the chatbot model calls run_on_desktop with step-by-step
/// instructions and the data; the tool waits for Aura to finish and returns the outcome.
/// </summary>
/// <example>
/// <code>
/// var tool = new ChatbotComputerUseTool(dispatcher, tasks, deviceIdForCurrentUser);
/// AIAgent chatbot = chatClient.AsAIAgent(new ChatClientAgentOptions
/// {
///     ChatOptions = new() { Instructions = "...", Tools = [scrapeTool, tool.AsAIFunction()] },
/// });
/// </code>
/// </example>
public sealed class ChatbotComputerUseTool(ComputerUseDispatcher dispatcher, TaskStore tasks, string deviceId)
{
    public AIFunction AsAIFunction() => AIFunctionFactory.Create(RunOnDesktopAsync, "run_on_desktop");

    [Description("Operates the user's own Windows computer to enter data into a desktop application that has no API, " +
                 "such as their legacy ERP. Use it after you have collected the data. Returns what happened.")]
    private async Task<string> RunOnDesktopAsync(
        [Description("Numbered, step-by-step instructions: which application, which screen, which field gets which value, how to save.")] string instructions,
        [Description("The data to enter, as a JSON object or array.")] JsonElement data,
        [Description("Optional allow-listed application to open first, for example \"ERP\".")] string? application = null,
        CancellationToken cancellationToken = default)
    {
        var dispatch = await dispatcher.DispatchAsync(deviceId, instructions, data, application);
        if (!dispatch.Accepted)
            return $"Could not start: {dispatch.Error}";

        var result = await tasks.WaitAsync(dispatch.TaskId!, TimeSpan.FromMinutes(20), cancellationToken);
        return result is null
            ? $"Task {dispatch.TaskId} is still running on the desktop. Its progress is visible in the task view."
            : $"{result.Outcome}: {result.Summary} ({result.StepsTaken} steps, {result.Duration:mm\\:ss}).";
    }
}
