using Aura.Contracts;
using Aura.SampleWebApp;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Aura.Agent.Tests;

public class PairingKeyTests
{
    [Theory]
    [InlineData("https://app.example.com")]
    [InlineData("https://app.example.com/")]
    [InlineData("http://localhost:5180")]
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

public class DeviceStoreTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"aura-store-{Guid.NewGuid():N}.json");

    private DeviceStore CreateStore(params DeviceRegistration[] seeds) => new(
        Options.Create(new AuraServerOptions { DeviceStorePath = _path, Devices = [.. seeds] }),
        new FakeEnvironment());

    [Fact]
    public void Issues_strong_tokens_and_stores_only_their_hash()
    {
        var store = CreateStore();
        var (device, token) = store.Pair("Office PC", "ann");

        Assert.StartsWith("aura_dt_", token);
        Assert.True(token.Length >= 50);
        Assert.Equal(device.DeviceId, store.FindByToken(token)?.DeviceId);
        Assert.Null(store.FindByToken(token + "x"));

        var file = File.ReadAllText(_path);
        Assert.DoesNotContain(token, file);
        Assert.Contains(DeviceStore.Hash(token), file);
    }

    [Fact]
    public void Survives_a_restart()
    {
        var (device, token) = CreateStore().Pair("Office PC", "ann");
        Assert.Equal(device.DeviceId, CreateStore().FindByToken(token)?.DeviceId);
    }

    [Fact]
    public void Only_the_owner_can_revoke_and_revoked_tokens_stop_working()
    {
        var store = CreateStore();
        var (device, token) = store.Pair("Office PC", "ann");

        Assert.False(store.Revoke(device.DeviceId, "bob"));
        Assert.NotNull(store.FindByToken(token));

        Assert.True(store.Revoke(device.DeviceId, "ann"));
        Assert.Null(store.FindByToken(token));
        Assert.Null(CreateStore().FindByToken(token));
    }

    [Fact]
    public void Lists_only_the_users_own_devices()
    {
        var store = CreateStore(new DeviceRegistration { DeviceId = "seeded", Token = "t", Owner = "ann" });
        store.Pair("Bob's PC", "bob");

        Assert.Equal(["seeded"], store.ListFor("ann").Select(d => d.DeviceId));
        Assert.Equal(["Bob's PC"], store.ListFor("bob").Select(d => d.Name));
    }

    [Fact]
    public void Configuration_seeds_work_but_are_never_written_to_the_file()
    {
        var store = CreateStore(new DeviceRegistration { DeviceId = "seeded", Token = "seed-token", Owner = "ann" });
        Assert.Equal("seeded", store.FindByToken("seed-token")?.DeviceId);

        store.Pair("Office PC", "ann");
        store.MarkConnected("seeded");

        Assert.DoesNotContain("seeded", File.ReadAllText(_path));
        Assert.Null(CreateStore().FindByToken("seed-token")); // removed from configuration = unpaired
    }

    public void Dispose()
    {
        if (File.Exists(_path)) File.Delete(_path);
    }

    private sealed class FakeEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "Test";
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
