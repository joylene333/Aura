using FlowDesk.Contracts;

namespace FlowDesk.Agent.Tests;

public class PairingKeyTests
{
    [Theory]
    [InlineData("https://app.example.com")]
    [InlineData("https://app.example.com/")]
    [InlineData("http://flowdesk-server:2024")]
    [InlineData("https://example.com/tenant/äöü")]
    public void Round_trips_the_address_and_token(string url)
    {
        var key = PairingKey.Create(url, "flowdesk_dt_abc-DEF_123");

        Assert.StartsWith("flowdesk1.", key);
        Assert.True(PairingKey.TryParse("  " + key + "\n", out var server, out var token));
        Assert.Equal(url.TrimEnd('/'), server);
        Assert.Equal("flowdesk_dt_abc-DEF_123", token);
    }

    [Fact]
    public void Accepts_keys_made_before_the_rename()
    {
        var key = PairingKey.LegacyPrefix + PairingKey.Create("wss://agents.example.com", "aura_dt_abc")[PairingKey.Prefix.Length..];

        Assert.True(PairingKey.TryParse(key, out var server, out var token));
        Assert.Equal("wss://agents.example.com", server);
        Assert.Equal("aura_dt_abc", token);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("CHANGE-ME-dev-laptop-token")]
    [InlineData("flowdesk1.")]
    [InlineData("flowdesk1.onlyonepart")]
    [InlineData("flowdesk1.!!!.token")]
    [InlineData("flowdesk1.Zm9vYmFy.token")]              // "foobar" is not a URL
    [InlineData("flowdesk1.ZmlsZTovLy9jOi93aW4.token")]   // file:///c:/win is not http(s)
    public void Rejects_anything_else(string? value) =>
        Assert.False(PairingKey.TryParse(value, out _, out _));
}
