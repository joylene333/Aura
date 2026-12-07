using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Aura.Agent;

namespace Aura.Services;

public sealed class AuraSettings
{
    public string ServerUrl { get; set; } = "";
    public string DeviceToken { get; set; } = "";
    public List<AllowedApplication> Applications { get; set; } = [];
    public bool StartWithWindows { get; set; } = true;

    /// <summary>Draw a coloured frame around the screen while Aura controls it.</summary>
    public bool ShowOverlay { get; set; } = true;
    public OverlayColor OverlayColor { get; set; } = OverlayColor.Green;

    public bool IsPaired => !string.IsNullOrWhiteSpace(ServerUrl) && !string.IsNullOrWhiteSpace(DeviceToken);
}

/// <summary>
/// Saves settings to %AppData%\Aura\settings.json. The pairing token is encrypted with Windows
/// DPAPI so that only this Windows user on this machine can read it.
/// </summary>
public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static readonly byte[] Entropy = "Aura.DeviceToken.v1"u8.ToArray();

    public SettingsStore(string? directory = null)
    {
        Directory = directory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Aura");
    }

    public string Directory { get; }
    public string FilePath => Path.Combine(Directory, "settings.json");

    public AuraSettings Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new AuraSettings();
            var stored = JsonSerializer.Deserialize<StoredSettings>(File.ReadAllText(FilePath), Json) ?? new StoredSettings();
            return new AuraSettings
            {
                ServerUrl = stored.ServerUrl,
                DeviceToken = Unprotect(stored.ProtectedDeviceToken),
                Applications = stored.Applications,
                StartWithWindows = stored.StartWithWindows,
                ShowOverlay = stored.ShowOverlay,
                OverlayColor = Enum.TryParse<OverlayColor>(stored.OverlayColor, ignoreCase: true, out var color) ? color : OverlayColor.Green,
            };
        }
        catch
        {
            return new AuraSettings();
        }
    }

    public void Save(AuraSettings settings)
    {
        System.IO.Directory.CreateDirectory(Directory);
        var stored = new StoredSettings
        {
            ServerUrl = settings.ServerUrl.Trim(),
            ProtectedDeviceToken = Protect(settings.DeviceToken.Trim()),
            Applications = settings.Applications,
            StartWithWindows = settings.StartWithWindows,
            ShowOverlay = settings.ShowOverlay,
            OverlayColor = settings.OverlayColor.ToString().ToLowerInvariant(),
        };
        File.WriteAllText(FilePath, JsonSerializer.Serialize(stored, Json));
    }

    private static string Protect(string value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var bytes = Encoding.UTF8.GetBytes(value);
        return OperatingSystem.IsWindows()
            ? "dpapi:" + Convert.ToBase64String(ProtectedData.Protect(bytes, Entropy, DataProtectionScope.CurrentUser))
            : "plain:" + Convert.ToBase64String(bytes); // development on macOS/Linux only
    }

    private static string Unprotect(string value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        if (value.StartsWith("dpapi:") && OperatingSystem.IsWindows())
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(value[6..]), Entropy, DataProtectionScope.CurrentUser));
        if (value.StartsWith("plain:"))
            return Encoding.UTF8.GetString(Convert.FromBase64String(value[6..]));
        return "";
    }

    private sealed class StoredSettings
    {
        public string ServerUrl { get; set; } = "";
        public string ProtectedDeviceToken { get; set; } = "";
        public List<AllowedApplication> Applications { get; set; } = [];
        public bool StartWithWindows { get; set; } = true;
        public bool ShowOverlay { get; set; } = true;
        public string OverlayColor { get; set; } = "green";
    }
}
