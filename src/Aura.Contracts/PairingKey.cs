using System.Text;

namespace Aura.Contracts;

/// <summary>
/// One string the user copies from the web app's pairing page into Aura. It carries both the
/// web app's address and the device token, so there is nothing else to type:
/// <c>aura1.&lt;base64url(server url)&gt;.&lt;token&gt;</c>.
/// </summary>
public static class PairingKey
{
    public const string Prefix = "aura1.";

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
        if (!text.StartsWith(Prefix, StringComparison.Ordinal)) return false;

        var parts = text[Prefix.Length..].Split('.');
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
    /// http(s) addresses use the SignalR hub; ws(s) addresses use the plain WebSocket protocol
    /// (<see cref="AgentSocketProtocol"/>), for example a LangGraph server.
    /// </summary>
    public static bool IsSupportedScheme(string scheme) => scheme is "https" or "http" or "wss" or "ws";

    public static bool IsWebSocketUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "wss" or "ws";

    private static string ToBase64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string text)
    {
        var s = text.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
    }
}
