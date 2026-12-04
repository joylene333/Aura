using Aura.Contracts;

namespace Aura.SampleWebApp;

public sealed class AuraServerOptions
{
    public const string Section = "Aura";

    /// <summary>
    /// Development only: computers paired at startup from configuration. Real pairing happens on
    /// the "Pair a computer" page (pair.html), which stores only token hashes.
    /// </summary>
    public List<DeviceRegistration> Devices { get; set; } = [];

    /// <summary>Where <see cref="DeviceStore"/> keeps paired devices. Default: App_Data/paired-devices.json.</summary>
    public string? DeviceStorePath { get; set; }

    /// <summary>
    /// The address Aura should connect to, put into pairing keys. Set it when the app runs behind a
    /// reverse proxy; otherwise the address of the incoming request is used.
    /// </summary>
    public string? PublicUrl { get; set; }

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
