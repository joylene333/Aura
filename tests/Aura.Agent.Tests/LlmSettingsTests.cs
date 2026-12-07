using System.Text.Json;
using Aura.Contracts;
using Aura.SampleWebApp;
using Microsoft.Extensions.AI;

namespace Aura.Agent.Tests;

public class OpenAICompatibleProviderTests
{
    [Theory]
    [InlineData("http://localhost:11434/v1", "http://localhost:11434/v1/")]
    [InlineData("https://openrouter.ai/api/v1/", "https://openrouter.ai/api/v1/")]
    [InlineData("https://api.example.com/v1/chat/completions", "https://api.example.com/v1/")]
    [InlineData(" https://api.example.com/v1?x=1 ", "https://api.example.com/v1/")]
    public void Normalises_base_urls(string input, string expected) =>
        Assert.Equal(expected, AgentFactory.ToCompatibleEndpoint(input));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("localhost:11434")]
    [InlineData("ftp://example.com/v1")]
    public void Requires_an_http_base_url(string? endpoint) =>
        Assert.Throws<ArgumentException>(() => new AgentFactory().Create(
            new LlmSettings { Provider = LlmProviders.OpenAICompatible, Model = "m", ApiKey = "k", Endpoint = endpoint }, new()));

    [Fact]
    public void Works_without_a_key()
    {
        var agent = new AgentFactory().Create(
            new LlmSettings { Provider = LlmProviders.OpenAICompatible, Model = "qwen2.5-vl", ApiKey = "", Endpoint = "http://localhost:11434/v1" },
            new Microsoft.Agents.AI.ChatClientAgentOptions { Name = "Aura" });
        Assert.NotNull(agent);
    }

    [Fact]
    public void Other_providers_still_need_a_key() =>
        Assert.Throws<ArgumentException>(() => new AgentFactory().Create(
            new LlmSettings { Provider = LlmProviders.OpenAI, Model = "m", ApiKey = "" }, new()));

    [Fact]
    public async Task Leaves_the_output_limit_to_the_server_unless_the_task_sets_one()
    {
        var model = new ScriptedChatClient(ScriptedChatClient.Call("task_complete", new() { ["summary"] = "ok" }));
        var factory = new FakeAgentFactory(model);
        var agent = new ComputerUseAgent(new FakeComputer(), factory, new NoAppsLauncher(),
            new ComputerUseOptions { SettleDelay = TimeSpan.Zero, VerifyCompletion = false });

        await agent.RunAsync(new ComputerUseTaskRequest
        {
            TaskId = "t1",
            Instructions = "x",
            Llm = new LlmSettings { Provider = LlmProviders.OpenAICompatible, Model = "m", ApiKey = "", Endpoint = "http://localhost:1234/v1" },
        });

        Assert.Null(factory.Options!.ChatOptions!.MaxOutputTokens);
    }
}

public class LlmSettingsValidationTests
{
    private static LlmSettingsBody Body(string endpoint = "https://openrouter.ai/api/v1", string model = "gpt-4.1", string? key = "sk-abc",
        string? provider = "openai-compatible", bool? keepKey = null) => new(provider, endpoint, model, key, keepKey);

    [Theory]
    [InlineData("https://openrouter.ai/api/v1")]
    [InlineData("http://localhost:11434/v1")]
    [InlineData("http://127.0.0.1:1234/v1")]
    [InlineData("http://192.168.1.20:8000/v1")]
    [InlineData("http://10.0.0.5/v1")]
    [InlineData("http://172.20.1.1/v1")]
    [InlineData("http://gpu-box:8000/v1")]
    [InlineData("http://llm.local/v1")]
    [InlineData("http://[::1]:8000/v1")]
    public void Accepts_https_anywhere_and_http_on_the_local_network(string endpoint)
    {
        var (settings, error) = LlmSettingsStore.Validate(Body(endpoint), null);
        Assert.Null(error);
        Assert.Equal(endpoint.TrimEnd('/'), settings!.Endpoint);
    }

    [Theory]
    [InlineData("http://api.openai.com/v1", "https")]
    [InlineData("http://8.8.8.8/v1", "https")]
    [InlineData("http://172.32.0.1/v1", "https")]
    [InlineData("https://user:pass@example.com/v1", "API key box")]
    [InlineData("https://example.com/v1?key=1", "?")]
    [InlineData("example.com/v1", "base URL")]
    [InlineData("file:///etc/passwd", "base URL")]
    public void Rejects_unsafe_or_malformed_urls(string endpoint, string message)
    {
        var (settings, error) = LlmSettingsStore.Validate(Body(endpoint), null);
        Assert.Null(settings);
        Assert.Contains(message, error);
    }

    [Fact]
    public void Requires_a_model_and_a_supported_provider()
    {
        Assert.Contains("model", LlmSettingsStore.Validate(Body(model: " "), null).Error);
        Assert.Contains("Choose one of", LlmSettingsStore.Validate(Body(provider: "anthropic"), null).Error);
    }

    [Fact]
    public void A_blank_key_keeps_the_saved_one_unless_told_otherwise()
    {
        var saved = LlmSettingsStore.Validate(Body(key: "sk-saved"), null).Settings!;

        Assert.Equal("sk-saved", LlmSettingsStore.Validate(Body(model: "other", key: ""), saved).Settings!.ApiKey);
        Assert.Equal("", LlmSettingsStore.Validate(Body(key: "", keepKey: false), saved).Settings!.ApiKey);
        Assert.Equal("sk-new", LlmSettingsStore.Validate(Body(key: "sk-new"), saved).Settings!.ApiKey);
    }

    [Fact]
    public void Settings_never_print_the_key() =>
        Assert.DoesNotContain("sk-abc", LlmSettingsStore.Validate(Body(), null).Settings!.ToString());
}
