using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace FlowDesk.Agent;

/// <summary>
/// Tells a temporary failure of the model provider (rate limit, overload, server error, dropped
/// connection) from a permanent one (bad key, unknown model, invalid request) and from a call that took too long,
/// which is not sent again.
/// Provider SDKs wrap HTTP errors in their own exception types, so the status code is looked for on
/// any exception in the chain that exposes one.
/// </summary>
internal static class TransientErrors
{
    private static readonly HashSet<int> TransientStatus = [408, 409, 425, 429, 500, 502, 503, 504, 520, 522, 524, 529];

    public static bool IsTransient(Exception exception, CancellationToken token)
    {
        if (token.IsCancellationRequested) return false;
        // Some servers answer "this model does not take images" with a server error: asking again changes nothing.
        if (ModelErrors.RefusesImages(exception)) return false;

        for (var ex = exception; ex is not null; ex = ex.InnerException)
        {
            if (StatusOf(ex) is { } status) return TransientStatus.Contains(status);
            if (ex is HttpRequestException { StatusCode: null } http)
            {
                if (http.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError
                    or HttpRequestError.ResponseEnded or HttpRequestError.ProxyTunnelError) return true;
                continue; // look at what it wraps
            }
            if (ex is SocketException or IOException) return true;
            // The HTTP client's own timeout, not ours: the model took longer than FlowDesk waits for one call. Sending the
            // same call again would only add to the work of a server that is still busy with the first one.
            if (ex is TaskCanceledException or TimeoutException) return false;
        }

        var text = exception.Message;
        return text.Contains("overloaded", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("rate limit", StringComparison.OrdinalIgnoreCase);
    }

    private static int? StatusOf(Exception ex)
    {
        if (ex is HttpRequestException { StatusCode: { } code }) return (int)code;
        foreach (var name in new[] { "Status", "StatusCode" })
        {
            var value = ex.GetType().GetProperty(name)?.GetValue(ex);
            switch (value)
            {
                case int i when i >= 100: return i;
                case HttpStatusCode c: return (int)c;
                case Enum e when Convert.ToInt32(e) >= 100: return Convert.ToInt32(e);
            }
        }
        return null;
    }

    /// <summary>2 s, 4 s, 8 s ... (from <paramref name="first"/>) with some jitter, capped at 30 s.</summary>
    public static TimeSpan Delay(int attempt, TimeSpan? first = null) =>
        TimeSpan.FromMilliseconds(Math.Min(30_000, (first ?? TimeSpan.FromSeconds(2)).TotalMilliseconds * Math.Pow(2, attempt - 1))
                                  * (0.8 + RandomNumberGenerator.GetInt32(0, 401) / 1000.0));
}
