using System.ClientModel;
using System.ClientModel.Primitives;
using Anthropic;
using FlowDesk.Contracts;
using Microsoft.Agents.AI;
using OpenAI;
using OpenAI.Chat;

namespace FlowDesk.Agent;

/// <summary>Builds a Microsoft Agent Framework <see cref="AIAgent"/> for the LLM named in a task.</summary>
public interface IAgentFactory
{
    AIAgent Create(LlmSettings llm, ChatClientAgentOptions options);
}

public sealed class AgentFactory : IAgentFactory
{
    /// <summary>
    /// How long one model call may take. A local model reading a long prompt with screenshots can take minutes, so this
    /// is far above the client libraries' default of 100 seconds. FlowDesk's stop button and the task's time limit still
    /// end a call at once.
    /// </summary>
    public static TimeSpan ModelCallTimeout { get; internal set; } = TimeSpan.FromMinutes(10);

    public AIAgent Create(LlmSettings llm, ChatClientAgentOptions options)
    {
        ArgumentNullException.ThrowIfNull(llm);
        var provider = llm.Provider.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(llm.ApiKey) && provider != LlmProviders.OpenAICompatible)
            throw new ArgumentException("The task did not include an API key.");
        if (string.IsNullOrWhiteSpace(llm.Model)) throw new ArgumentException("The task did not include a model.");
        if (ModelLooksLikeAddress(llm) is { } misplaced) throw new ArgumentException(misplaced);

        options.ChatOptions ??= new();
        options.ChatOptions.ModelId = llm.Model;

        return provider switch
        {
            LlmProviders.OpenAICompatible => CreateOpenAIClient(
                    string.IsNullOrWhiteSpace(llm.ApiKey) ? NoKey : llm.ApiKey, ToCompatibleEndpoint(llm.Endpoint),
                    ModelGateway.Uses(llm) ? new ModelGateway.Headers(llm.AgentKind) : null)
                .GetChatClient(llm.Model).AsAIAgent(options),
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
        // No retries inside the client: FlowDesk retries temporary errors itself (ComputerUseAgent.RunModelAsync), and
        // never resends a call the server is still working on.
        IAnthropicClient client = new AnthropicClient { ApiKey = llm.ApiKey, MaxRetries = 0, Timeout = ModelCallTimeout };
        return string.IsNullOrWhiteSpace(llm.Endpoint)
            ? client
            : client.WithOptions(o => o with { BaseUrl = llm.Endpoint });
    }

    private static OpenAIClient CreateOpenAIClient(string apiKey, string? endpoint, PipelinePolicy? gateway = null)
    {
        // The client library would otherwise give up on a call after 100 seconds and send it again, up to three times,
        // while a local model server goes on working on each copy: every step then takes longer than the last.
        // FlowDesk retries temporary errors itself (ComputerUseAgent.RunModelAsync).
        var clientOptions = new OpenAIClientOptions { NetworkTimeout = ModelCallTimeout, RetryPolicy = new ClientRetryPolicy(maxRetries: 0) };
        if (!string.IsNullOrWhiteSpace(endpoint))
            clientOptions.Endpoint = new Uri(endpoint);
        if (gateway is not null)
            clientOptions.AddPolicy(gateway, PipelinePosition.PerCall);
        return new OpenAIClient(new ApiKeyCredential(apiKey), clientOptions);
    }

    /// <summary>
    /// A model name never contains a scheme, so "http://host:8013/v1" in it is the server's address put in the wrong
    /// box: say so plainly instead of failing on the missing base URL.
    /// </summary>
    internal static string? ModelLooksLikeAddress(LlmSettings llm)
    {
        if (!llm.Model.Contains("://", StringComparison.Ordinal)) return null;
        var shown = Uri.TryCreate(llm.Model.Trim(), UriKind.Absolute, out var uri)
            ? $"{uri.Scheme}://{uri.Authority}{uri.AbsolutePath}".TrimEnd('/')
            : "a web address";
        return string.IsNullOrWhiteSpace(llm.Endpoint)
            ? $"The model name is set to a web address ({shown}) and the base URL is empty. On the server, put the address in " +
              "FLOWDESK_LLM_ENDPOINT and the model's name, as the server's /v1/models lists it, in FLOWDESK_LLM_MODEL."
            : $"The model name is set to a web address ({shown}). On the server, enter the model's name instead, as the server's " +
              "/v1/models lists it, in FLOWDESK_LLM_MODEL.";
    }

    /// <summary>Sent when an OpenAI-compatible server needs no key; the client library requires one.</summary>
    private const string NoKey = "no-key";

    /// <summary>
    /// The base URL of an OpenAI-compatible server, to which the client adds <c>/chat/completions</c>.
    /// A pasted full URL (ending in <c>/chat/completions</c>) is accepted too.
    /// </summary>
    internal static string ToCompatibleEndpoint(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint) ||
            !Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new ArgumentException("An OpenAI-compatible server needs its base URL, such as https://openrouter.ai/api/v1 or http://model-server:11434/v1.");

        var trimmed = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^"/chat/completions".Length];
        return trimmed + "/";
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
