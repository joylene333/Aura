using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Aura.SampleWebApp;

/// <summary>A computer a user has paired. Only a hash of its token is ever stored.</summary>
public sealed record PairedDevice(
    string DeviceId,
    string Name,
    string Owner,
    string TokenHash,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastConnectedAt = null);

/// <summary>
/// Issues, checks and revokes pairing tokens. This sample keeps them in a JSON file; in your app,
/// put the same fields in a database table with a unique index on <see cref="PairedDevice.TokenHash"/>.
/// </summary>
/// <remarks>
/// Tokens are 256 random bits, so a plain SHA-256 is the right hash: unlike passwords they cannot
/// be guessed, and a fast hash keeps every connection check cheap.
/// </remarks>
public sealed class DeviceStore
{
    private const string TokenPrefix = "aura_dt_";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerOptions.Web) { WriteIndented = true };

    private readonly Lock _gate = new();
    private readonly string _path;
    private readonly Dictionary<string, PairedDevice> _byId;
    private readonly HashSet<string> _seedIds = [];

    public DeviceStore(IOptions<AuraServerOptions> options, IHostEnvironment environment)
    {
        var configured = options.Value.DeviceStorePath;
        _path = string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(environment.ContentRootPath, "App_Data", "paired-devices.json")
            : configured;

        _byId = Load(_path).ToDictionary(d => d.DeviceId);

        // Development convenience: devices listed in configuration are paired while the app runs.
        // They are never written to the file, so deleting them from configuration unpairs them.
        foreach (var seed in options.Value.Devices.Where(d => !string.IsNullOrWhiteSpace(d.Token)))
        {
            if (_byId.TryAdd(seed.DeviceId, new PairedDevice(seed.DeviceId, seed.DeviceId, seed.Owner, Hash(seed.Token), DateTimeOffset.UtcNow)))
                _seedIds.Add(seed.DeviceId);
        }
    }

    /// <summary>Pairs a new computer. The returned token is shown to the user once and never again.</summary>
    public (PairedDevice Device, string Token) Pair(string name, string owner)
    {
        var token = TokenPrefix + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var device = new PairedDevice(
            DeviceId: "dev_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6)),
            Name: string.IsNullOrWhiteSpace(name) ? "My computer" : name.Trim(),
            Owner: owner,
            TokenHash: Hash(token),
            CreatedAt: DateTimeOffset.UtcNow);

        lock (_gate)
        {
            _byId[device.DeviceId] = device;
            Save();
        }
        return (device, token);
    }

    public PairedDevice? FindByToken(string token)
    {
        if (string.IsNullOrEmpty(token)) return null;
        var hash = Hash(token);
        lock (_gate)
        {
            return _byId.Values.FirstOrDefault(d =>
                CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(d.TokenHash), Encoding.ASCII.GetBytes(hash)));
        }
    }

    public PairedDevice? Get(string deviceId)
    {
        lock (_gate) return _byId.GetValueOrDefault(deviceId);
    }

    public IReadOnlyList<PairedDevice> ListFor(string owner)
    {
        lock (_gate) return _byId.Values.Where(d => d.Owner == owner).OrderBy(d => d.CreatedAt).ToList();
    }

    /// <summary>Removes the device so its token stops working. Only the owner may revoke it.</summary>
    public bool Revoke(string deviceId, string owner)
    {
        lock (_gate)
        {
            if (!_byId.TryGetValue(deviceId, out var device) || device.Owner != owner) return false;
            _byId.Remove(deviceId);
            Save();
            return true;
        }
    }

    public void MarkConnected(string deviceId)
    {
        lock (_gate)
        {
            if (_byId.TryGetValue(deviceId, out var device))
            {
                _byId[deviceId] = device with { LastConnectedAt = DateTimeOffset.UtcNow };
                Save();
            }
        }
    }

    internal static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temp = _path + ".tmp";
        var persisted = _byId.Values.Where(d => !_seedIds.Contains(d.DeviceId)).OrderBy(d => d.CreatedAt);
        File.WriteAllText(temp, JsonSerializer.Serialize(persisted, Json));
        File.Move(temp, _path, overwrite: true);
    }

    private static List<PairedDevice> Load(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<List<PairedDevice>>(File.ReadAllText(path), Json) ?? [] : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
