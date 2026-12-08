using System.Text;

namespace FlowDesk.Contracts;

/// <summary>
/// One string the user copies from the web app's pairing page into FlowDesk. It carries both the
/// web app's address and the device token, so there is nothing else to type:
/// <c>flowdesk1.&lt;base64url(server url)&gt;.&lt;token&gt;</c>.
/// </summary>
public static class PairingKey
{
    public const string Prefix = "flowdesk1.";

    /// <summary>The prefix of keys made before the app was renamed to FlowDesk; still accepted.</summary>
    public const string LegacyPrefix = "aura1.";

    public static string Create(string serverUrl, string token)
    {
        if (string.IsNullOrWhiteSpace(serverUrl)) throw new ArgumentException("A server URL is required.", nameof(serverUrl));
        if (string.IsNullOrWhiteSpace(token) || token.Contains('.')) throw new ArgumentException("The token must be non-empty and contain no '.'.", nameof(token));

        return Prefix + ToBase64Url(Encoding.UTF8.GetBytes(serverUrl.Trim().TrimEnd('/'))) + "." + token.Trim();
    }

    public static bool TryParse(string? value, out string serverUrl, out string token)
    {
        serverUrl = token = "";
        if (string.IsNullOrWhiteSpace(value)) return false;

        var text = value.Trim();
        var prefix = text.StartsWith(Prefix, StringComparison.Ordinal) ? Prefix
            : text.StartsWith(LegacyPrefix, StringComparison.Ordinal) ? LegacyPrefix : null;
        if (prefix is null) return false;

        var parts = text[prefix.Length..].Split('.');
        if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0) return false;

        try
        {
            var url = Encoding.UTF8.GetString(FromBase64Url(parts[0]));
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !IsSupportedScheme(uri.Scheme)) return false;
            serverUrl = url;
            token = parts[1];
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>
    /// FlowDesk connects over a WebSocket (<see cref="AgentSocketProtocol"/>). Pairing keys carry a ws(s)
    /// address; an http(s) address typed in by hand is accepted and connected to as ws(s).
    /// </summary>
    public static bool IsSupportedScheme(string scheme) => scheme is "https" or "http" or "wss" or "ws";

    /// <summary>https → wss and http → ws; ws(s) addresses are returned as they are.</summary>
    public static string ToWebSocketUrl(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return url;
        if (uri.Scheme is not ("http" or "https")) return uri.ToString().TrimEnd('/');
        var builder = new UriBuilder(uri) { Scheme = uri.Scheme == "https" ? "wss" : "ws" };
        if (uri.IsDefaultPort) builder.Port = -1;
        return builder.Uri.ToString().TrimEnd('/');
    }

    private static string ToBase64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string text)
    {
        var s = text.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
    }
}
