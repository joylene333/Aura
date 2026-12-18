using FlowDesk.Contracts;
using System.Text.Json;

namespace FlowDesk.Agent.Tests;

public class ScreenScalerTests
{
    [Theory]
    [InlineData(1920, 1080, 1280, 720)]
    [InlineData(2560, 1600, 1280, 800)]
    [InlineData(1280, 800, 1280, 800)]
    [InlineData(1024, 768, 1024, 768)]   // never scaled up
    [InlineData(3840, 2160, 1280, 720)]
    [InlineData(1280, 1024, 1000, 800)]
    public void Fits_inside_the_box_and_keeps_aspect_ratio(int w, int h, int sw, int sh)
    {
        var scaler = new ScreenScaler(new ScreenSize(w, h), 1280, 800);
        Assert.Equal(new ScreenSize(sw, sh), scaler.Scaled);
    }

    [Fact]
    public void Maps_back_to_physical_pixels_and_clamps()
    {
        var scaler = new ScreenScaler(new ScreenSize(1920, 1080), 1280, 800);
        Assert.Equal(new ScreenPoint(960, 540), scaler.ToPhysical(640, 360));
        Assert.Equal(new ScreenPoint(1919, 1079), scaler.ToPhysical(1280, 720));
        Assert.False(scaler.IsInScaledBounds(1280, 10));
        Assert.True(scaler.IsInScaledBounds(1279, 719));
    }
}

public class KeyChordParserTests
{
    [Theory]
    [InlineData("ctrl+s", new[] { VirtualKey.Control, VirtualKey.S })]
    [InlineData("S+Ctrl", new[] { VirtualKey.Control, VirtualKey.S })]
    [InlineData("alt+F4", new[] { VirtualKey.Alt, VirtualKey.F4 })]
    [InlineData("shift+tab", new[] { VirtualKey.Shift, VirtualKey.Tab })]
    [InlineData("Enter", new[] { VirtualKey.Enter })]
    [InlineData("f12", new[] { VirtualKey.F12 })]
    [InlineData("PageDown", new[] { VirtualKey.PageDown })]
    [InlineData("ctrl+shift+esc", new[] { VirtualKey.Control, VirtualKey.Shift, VirtualKey.Escape })]
    [InlineData("7", new[] { VirtualKey.D7 })]
    public void Parses_chords(string chord, VirtualKey[] expected)
    {
        Assert.True(KeyChordParser.TryParse(chord, out var keys, out _));
        Assert.Equal(expected, keys);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ctrl+banana")]
    [InlineData("f13")]
    public void Rejects_unknown_keys(string chord) => Assert.False(KeyChordParser.TryParse(chord, out _, out _));
}

public class ImageEncoderTests
{
    [Fact]
    public void Produces_a_png_of_the_requested_size()
    {
        var shot = new RawScreenshot(new ScreenSize(200, 100), new byte[200 * 100 * 4]);
        var png = ImageEncoder.ToPng(shot, new ScreenSize(100, 50));

        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, png[..4]);
        using var decoded = SkiaSharp.SKBitmap.Decode(png);
        Assert.Equal(100, decoded.Width);
        Assert.Equal(50, decoded.Height);
    }
}

public class AgentFactoryTests
{
    [Fact]
    public void A_server_address_in_the_model_name_is_named_as_the_problem()
    {
        var error = Assert.Throws<ArgumentException>(() => new AgentFactory().Create(
            new LlmSettings { Provider = LlmProviders.OpenAICompatible, Model = "http://user:" + "secret@10.136.0.220:8013/v1", ApiKey = "" },
            new Microsoft.Agents.AI.ChatClientAgentOptions { Name = "FlowDesk" }));
        Assert.Contains("model name is set to a web address (http://10.136.0.220:8013/v1)", error.Message);
        Assert.Contains("base URL is empty", error.Message);
        Assert.DoesNotContain("secret", error.Message);
    }

    [Fact]
    public void A_server_address_in_the_model_name_is_refused_even_with_a_base_url()
    {
        var error = Assert.Throws<ArgumentException>(() => new AgentFactory().Create(
            new LlmSettings { Provider = LlmProviders.OpenAICompatible, Model = "http://10.136.0.220:8013/v1", Endpoint = "http://10.136.0.220:8013/v1", ApiKey = "" },
            new Microsoft.Agents.AI.ChatClientAgentOptions { Name = "FlowDesk" }));
        Assert.Contains("enter the model's name instead", error.Message);
    }

    [Fact]
    public void A_model_name_with_slashes_but_no_scheme_is_fine()
    {
        Assert.Null(AgentFactory.ModelLooksLikeAddress(new LlmSettings { Provider = LlmProviders.OpenAICompatible, Model = "Qwen/Qwen2.5-VL-7B-Instruct", ApiKey = "" }));
    }

    [Theory]
    [InlineData("https://r.openai.azure.com", "https://r.openai.azure.com/openai/v1/")]
    [InlineData("https://r.openai.azure.com/", "https://r.openai.azure.com/openai/v1/")]
    [InlineData("https://r.openai.azure.com/openai", "https://r.openai.azure.com/openai/v1/")]
    [InlineData("https://r.openai.azure.com/openai/v1/", "https://r.openai.azure.com/openai/v1/")]
    public void Normalises_azure_endpoints(string input, string expected) =>
        Assert.Equal(expected, AgentFactory.ToAzureV1Endpoint(input));

    [Theory]
    [InlineData(LlmProviders.Anthropic, null)]
    [InlineData(LlmProviders.OpenAI, null)]
    [InlineData(LlmProviders.AzureOpenAI, "https://r.openai.azure.com")]
    public void Creates_an_agent_for_each_provider(string provider, string? endpoint)
    {
        var agent = new AgentFactory().Create(
            new LlmSettings { Provider = provider, Model = "m", ApiKey = "k", Endpoint = endpoint },
            new Microsoft.Agents.AI.ChatClientAgentOptions { Name = "FlowDesk" });
        Assert.NotNull(agent);
    }

    [Fact]
    public void Rejects_unknown_providers() =>
        Assert.Throws<NotSupportedException>(() => new AgentFactory().Create(
            new LlmSettings { Provider = "acme", Model = "m", ApiKey = "k" }, new()));

    [Fact]
    public void Llm_settings_never_print_the_key() =>
        Assert.DoesNotContain("k3y", new LlmSettings { Provider = "openai", Model = "m", ApiKey = "k3y" }.ToString());
}

public class ContractTests
{
    [Fact]
    public void Task_request_round_trips_through_json_with_web_defaults()
    {
        var json = """
            {"taskId":"1","instructions":"do it","application":"ERP",
             "data":{"name":"Ada"},"llm":{"provider":"openai","model":"gpt","apiKey":"k"}}
            """;
        var request = JsonSerializer.Deserialize<ComputerUseTaskRequest>(json, JsonSerializerOptions.Web)!;
        Assert.Equal("ERP", request.Application);
        Assert.Equal("Ada", request.Data!.Value.GetProperty("name").GetString());
        Assert.Equal("openai", request.Llm.Provider);
    }
}
