using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Aura.SampleWebApp;

/// <summary>
/// Authenticates desktop agents by their pairing token. Swap this for JWTs issued at pairing time
/// if you prefer; the hub only needs the <see cref="DeviceIdClaim"/> and <see cref="ClaimTypes.Name"/> claims.
/// </summary>
public sealed class DeviceTokenAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IOptionsMonitor<AuraServerOptions> aura)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "AuraDevice";
    public const string DeviceIdClaim = "aura:device";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var token = ReadToken();
        if (string.IsNullOrEmpty(token))
            return Task.FromResult(AuthenticateResult.NoResult());

        var device = aura.CurrentValue.Devices.FirstOrDefault(d => FixedTimeEquals(d.Token, token));
        if (device is null)
            return Task.FromResult(AuthenticateResult.Fail("Unknown device token."));

        var identity = new ClaimsIdentity(
        [
            new Claim(DeviceIdClaim, device.DeviceId),
            new Claim(ClaimTypes.Name, device.Owner),
        ], SchemeName);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }

    private string? ReadToken()
    {
        var header = Request.Headers.Authorization.ToString();
        if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return header["Bearer ".Length..].Trim();

        // WebSocket upgrades from browsers cannot set headers, so SignalR also sends the token here.
        return Request.Path.StartsWithSegments(Aura.Contracts.AgentHubProtocol.DefaultHubPath)
            ? Request.Query["access_token"].ToString()
            : null;
    }

    private static bool FixedTimeEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
}
