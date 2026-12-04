using System.ClientModel;
using Anthropic;
using Aura.Contracts;
using Microsoft.Agents.AI;
using OpenAI;
using OpenAI.Chat;

namespace Aura.Agent;

/// <summary>Builds a Microsoft Agent Framework <see cref="AIAgent"/> for the LLM named in a task.</summary>
public interface IAgentFactory
{
    AIAgent Create(LlmSettings llm, ChatClientAgentOptions options);
}

public sealed class AgentFactory : IAgentFactory
{
    public AIAgent Create(LlmSettings llm, ChatClientAgentOptions options)
    {
        ArgumentNullException.ThrowIfNull(llm);
        if (string.IsNullOrWhiteSpace(llm.ApiKey)) throw new ArgumentException("The task did not include an API key.");
        if (string.IsNullOrWhiteSpace(llm.Model)) throw new ArgumentException("The task did not include a model.");

        options.ChatOptions ??= new();
        options.ChatOptions.ModelId = llm.Model;

        return llm.Provider.Trim().ToLowerInvariant() switch
        {
            LlmProviders.Anthropic => CreateAnthropicClient(llm).AsAIAgent(options),
            LlmProviders.OpenAI => CreateOpenAIClient(llm.ApiKey, llm.Endpoint).GetChatClient(llm.Model).AsAIAgent(options),
            LlmProviders.AzureOpenAI => CreateOpenAIClient(llm.ApiKey, ToAzureV1Endpoint(llm.Endpoint)).GetChatClient(llm.Model).AsAIAgent(options),
            _ => throw new NotSupportedException(
                $"Unknown LLM provider '{llm.Provider}'. Use one of: {string.Join(", ", LlmProviders.All)}."),
        };
    }

    private static IAnthropicClient CreateAnthropicClient(LlmSettings llm)
    {
        // Credentials come only from the task: no environment variables or local profiles.
        IAnthropicClient client = new AnthropicClient { ApiKey = llm.ApiKey };
        return string.IsNullOrWhiteSpace(llm.Endpoint)
            ? client
            : client.WithOptions(o => o with { BaseUrl = llm.Endpoint });
    }

    private static OpenAIClient CreateOpenAIClient(string apiKey, string? endpoint)
    {
        var clientOptions = new OpenAIClientOptions();
        if (!string.IsNullOrWhiteSpace(endpoint))
            clientOptions.Endpoint = new Uri(endpoint);
        return new OpenAIClient(new ApiKeyCredential(apiKey), clientOptions);
    }

    /// <summary>
    /// Azure OpenAI's v1 API is OpenAI-compatible: the same client works against
    /// https://{resource}.openai.azure.com/openai/v1/, with the deployment name as the model.
    /// </summary>
    internal static string ToAzureV1Endpoint(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
            throw new ArgumentException("Azure OpenAI needs an endpoint such as https://my-resource.openai.azure.com.");

        var trimmed = endpoint.Trim().TrimEnd('/');
        if (trimmed.EndsWith("/openai/v1", StringComparison.OrdinalIgnoreCase))
            return trimmed + "/";
        if (trimmed.EndsWith("/openai", StringComparison.OrdinalIgnoreCase))
            return trimmed + "/v1/";
        return trimmed + "/openai/v1/";
    }
}
