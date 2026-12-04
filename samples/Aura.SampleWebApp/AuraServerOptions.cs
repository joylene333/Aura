using Aura.Contracts;

namespace Aura.SampleWebApp;

public sealed class AuraServerOptions
{
    public const string Section = "Aura";

    /// <summary>
    /// Paired desktops. In your app these live in the database: the user clicks "Pair a computer",
    /// you generate a random token, show it once, and store only its hash.
    /// </summary>
    public List<DeviceRegistration> Devices { get; set; } = [];

    /// <summary>The LLM the desktop agent should use. Keep the key in user secrets or Key Vault.</summary>
    public LlmOptions Llm { get; set; } = new();
}

public sealed class DeviceRegistration
{
    public string DeviceId { get; set; } = "";
    public string Token { get; set; } = "";
    public string Owner { get; set; } = "";
}

public sealed class LlmOptions
{
    public string Provider { get; set; } = LlmProviders.Anthropic;
    public string Model { get; set; } = "claude-opus-5-5";
    public string ApiKey { get; set; } = "";
    public string? Endpoint { get; set; }
    public int? MaxOutputTokens { get; set; }

    public LlmSettings ToSettings() => new()
    {
        Provider = Provider,
        Model = Model,
        ApiKey = ApiKey,
        Endpoint = Endpoint,
        MaxOutputTokens = MaxOutputTokens,
    };
}
