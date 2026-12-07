using Aura.Contracts;

namespace Aura.Agent.Tests;

public class PairingKeyTests
{
    [Theory]
    [InlineData("https://app.example.com")]
    [InlineData("https://app.example.com/")]
    [InlineData("http://localhost:2024")]
    [InlineData("https://example.com/tenant/äöü")]
    public void Round_trips_the_address_and_token(string url)
    {
        var key = PairingKey.Create(url, "aura_dt_abc-DEF_123");

        Assert.StartsWith("aura1.", key);
        Assert.True(PairingKey.TryParse("  " + key + "\n", out var server, out var token));
        Assert.Equal(url.TrimEnd('/'), server);
        Assert.Equal("aura_dt_abc-DEF_123", token);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("CHANGE-ME-dev-laptop-token")]
    [InlineData("aura1.")]
    [InlineData("aura1.onlyonepart")]
    [InlineData("aura1.!!!.token")]
    [InlineData("aura1.Zm9vYmFy.token")]              // "foobar" is not a URL
    [InlineData("aura1.ZmlsZTovLy9jOi93aW4.token")]   // file:///c:/win is not http(s)
    public void Rejects_anything_else(string? value) =>
        Assert.False(PairingKey.TryParse(value, out _, out _));
}
