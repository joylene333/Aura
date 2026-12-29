using FlowDesk.Contracts;

namespace FlowDesk.Agent.Tests;

public class OpenAICompatibleProviderTests
{
    [Theory]
    [InlineData("http://model-server:11434/v1", "http://model-server:11434/v1/")]
    [InlineData("https://openrouter.ai/api/v1/", "https://openrouter.ai/api/v1/")]
    [InlineData("https://api.example.com/v1/chat/completions", "https://api.example.com/v1/")]
    [InlineData(" https://api.example.com/v1?x=1 ", "https://api.example.com/v1/")]
    public void Normalises_base_urls(string input, string expected) =>
        Assert.Equal(expected, AgentFactory.ToCompatibleEndpoint(input));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("model-server:11434")]
    [InlineData("ftp://example.com/v1")]
    public void Requires_an_http_base_url(string? endpoint) =>
        Assert.Throws<ArgumentException>(() => new AgentFactory().Create(
            new LlmSettings { Provider = LlmProviders.OpenAICompatible, Model = "m", ApiKey = "k", Endpoint = endpoint }, new()));

    [Fact]
    public void Works_without_a_key()
    {
        var agent = new AgentFactory().Create(
            new LlmSettings { Provider = LlmProviders.OpenAICompatible, Model = "qwen2.5-vl", ApiKey = "", Endpoint = "http://model-server:11434/v1" },
            new Microsoft.Agents.AI.ChatClientAgentOptions { Name = "FlowDesk" });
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
            Llm = new LlmSettings { Provider = LlmProviders.OpenAICompatible, Model = "m", ApiKey = "", Endpoint = "http://model-server:1234/v1" },
        });

        Assert.Null(factory.Options!.ChatOptions!.MaxOutputTokens);
    }
}
