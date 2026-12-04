using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Aura.SampleWebApp;

/// <summary>
/// Authenticates desktop agents by their pairing token. The hub only needs the
/// <see cref="DeviceIdClaim"/> and <see cref="ClaimTypes.Name"/> (owner) claims, so you can swap
/// this for JWTs issued at pairing time if you prefer.
/// </summary>
public sealed class DeviceTokenAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    DeviceStore devices)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "AuraDevice";
    public const string DeviceIdClaim = "aura:device";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var token = ReadToken();
        if (string.IsNullOrEmpty(token))
            return Task.FromResult(AuthenticateResult.NoResult());

        var device = devices.FindByToken(token);
        if (device is null)
            return Task.FromResult(AuthenticateResult.Fail("Unknown or revoked device token."));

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
}
