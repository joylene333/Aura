using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Aura.Contracts;

namespace Aura.SampleWebApp;

/// <summary>A model entered on the web page, for one user.</summary>
public sealed class UserLlmSettings
{
    public required string Provider { get; init; }
    public required string Endpoint { get; init; }
    public required string Model { get; init; }
    public string ApiKey { get; init; } = "";
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;

    public LlmSettings ToSettings() => new()
    {
        Provider = Provider,
        Model = Model,
        ApiKey = ApiKey,
        Endpoint = Endpoint,
    };

    /// <summary>Never shows the key.</summary>
    public override string ToString() => $"{Provider} {Model} at {Endpoint}";
}

/// <summary>
/// The model each user entered on the test console, used for that user's tasks instead of the
/// server's <c>Aura:Llm</c> configuration.
/// </summary>
/// <remarks>
/// Held in this process's memory only: never written to disk, never logged, and never sent back to
/// the browser (the page only learns whether a key is set). A restart forgets it. In your app, keep
/// it in a secret store such as Key Vault, encrypted per user, if it must survive restarts.
/// </remarks>
public sealed class LlmSettingsStore
{
    /// <summary>The providers the page offers. For now only OpenAI-compatible servers.</summary>
    public static readonly IReadOnlyList<string> Providers = [LlmProviders.OpenAICompatible];

    private readonly ConcurrentDictionary<string, UserLlmSettings> _byUser = new(StringComparer.OrdinalIgnoreCase);

    public UserLlmSettings? Get(string user) => _byUser.GetValueOrDefault(user);

    public void Set(string user, UserLlmSettings settings) => _byUser[user] = settings;

    public bool Remove(string user) => _byUser.TryRemove(user, out _);

    /// <summary>
    /// Checks what the page sent. Returns the settings to save, or an error for the user. A blank key
    /// keeps the key already saved, so the user can change the model without typing the key again.
    /// </summary>
    public static (UserLlmSettings? Settings, string? Error) Validate(LlmSettingsBody body, UserLlmSettings? current)
    {
        var provider = (body.Provider ?? LlmProviders.OpenAICompatible).Trim().ToLowerInvariant();
        if (!Providers.Contains(provider))
            return (null, $"Choose one of: {string.Join(", ", Providers)}.");

        var model = body.Model?.Trim() ?? "";
        if (model.Length is 0 or > 200)
            return (null, "Enter the model name, for example gpt-4.1 or qwen2.5-vl:7b.");

        var endpoint = body.Endpoint?.Trim() ?? "";
        if (endpoint.Length > 500 || !Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return (null, "Enter the server's base URL, for example https://openrouter.ai/api/v1 or http://localhost:11434/v1.");
        if (!string.IsNullOrEmpty(uri.UserInfo))
            return (null, "Put the key in the API key box, not in the URL.");
        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            return (null, "The base URL cannot contain ? or #.");
        // The key and every screenshot travel to this address: only a server on the same PC or the
        // local network may use plain http.
        if (uri.Scheme == "http" && !IsLocal(uri))
            return (null, "Use https for a server on the internet. Plain http is allowed only for localhost or the local network.");

        var key = body.ApiKey?.Trim() ?? "";
        if (key.Length > 1000) return (null, "The API key is too long.");
        if (key.Length == 0 && body.KeepKey != false && current is not null) key = current.ApiKey;

        return (new UserLlmSettings
        {
            Provider = provider,
            Endpoint = uri.GetLeftPart(UriPartial.Path).TrimEnd('/'),
            Model = model,
            ApiKey = key,
        }, null);
    }

    /// <summary>localhost, a loopback or private address, or a single-label or .local host name.</summary>
    internal static bool IsLocal(Uri uri)
    {
        var host = uri.IdnHost;
        if (uri.IsLoopback || host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
        if (IPAddress.TryParse(host.Trim('[', ']'), out var ip))
        {
            if (ip.AddressFamily == AddressFamily.InterNetworkV6)
                return ip.IsIPv6LinkLocal || ip.IsIPv6UniqueLocal || ip.IsIPv6SiteLocal;
            var b = ip.GetAddressBytes();
            return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254);
        }
        return !host.Contains('.') || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
                                   || host.EndsWith(".lan", StringComparison.OrdinalIgnoreCase)
                                   || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>What the page sends. A blank <see cref="ApiKey"/> keeps the saved key unless <see cref="KeepKey"/> is false.</summary>
public sealed record LlmSettingsBody(string? Provider, string? Endpoint, string? Model, string? ApiKey, bool? KeepKey);
