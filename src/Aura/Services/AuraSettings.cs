using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Aura.Agent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aura.Services;

public sealed class AuraSettings
{
    public string ServerUrl { get; set; } = "";
    public string DeviceToken { get; set; } = "";
    public List<AllowedApplication> Applications { get; set; } = [];

    /// <summary>Open only the listed applications, not everything in the Start menu.</summary>
    public bool OnlyListedApplications { get; set; }

    public bool StartWithWindows { get; set; } = true;

    /// <summary>Draw a coloured frame around the screen while Aura controls it.</summary>
    public bool ShowOverlay { get; set; } = true;
    public OverlayColor OverlayColor { get; set; } = OverlayColor.Green;

    /// <summary>Write customer data to the log files in full. Secrets are masked either way.</summary>
    public bool DetailedLogging { get; set; }

    /// <summary>Keep each task's screenshots and steps on this PC for 7 days, for audits and debugging.</summary>
    public bool RecordSessions { get; set; }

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

    private readonly ILogger _logger;

    public SettingsStore(string? directory = null, ILogger<SettingsStore>? logger = null)
    {
        Directory = directory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Aura");
        _logger = (ILogger?)logger ?? NullLogger.Instance;
    }

    public string Directory { get; }
    public string FilePath => Path.Combine(Directory, "settings.json");

    public AuraSettings Load()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                _logger.LogInformation("No settings yet ({Path}); starting unpaired", FilePath);
                return new AuraSettings();
            }
            var stored = JsonSerializer.Deserialize<StoredSettings>(File.ReadAllText(FilePath), Json) ?? new StoredSettings();
            var settings = new AuraSettings
            {
                ServerUrl = stored.ServerUrl,
                DeviceToken = Unprotect(stored.ProtectedDeviceToken),
                Applications = stored.Applications,
                OnlyListedApplications = stored.OnlyListedApplications,
                StartWithWindows = stored.StartWithWindows,
                ShowOverlay = stored.ShowOverlay,
                OverlayColor = Enum.TryParse<OverlayColor>(stored.OverlayColor, ignoreCase: true, out var color) ? color : OverlayColor.Green,
                DetailedLogging = stored.DetailedLogging,
                RecordSessions = stored.RecordSessions,
            };
            if (settings.DeviceToken.Length == 0 && stored.ProtectedDeviceToken.Length > 0)
                _logger.LogWarning("The saved pairing token could not be decrypted (it was saved by another Windows user or computer); pair again");
            _logger.LogInformation("Loaded settings from {Path}: server {Server}, {Paired}, {AppCount} allowed applications, " +
                                   "start with Windows {StartWithWindows}, screen frame {Overlay}, detailed logging {Detailed}, recording {Recording}",
                FilePath, string.IsNullOrEmpty(settings.ServerUrl) ? "(none)" : settings.ServerUrl, settings.IsPaired ? "paired" : "not paired",
                settings.Applications.Count, settings.StartWithWindows, settings.ShowOverlay ? settings.OverlayColor.ToString() : "off",
                settings.DetailedLogging, settings.RecordSessions);
            return settings;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not read the settings in {Path}; starting with defaults", FilePath);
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
            OnlyListedApplications = settings.OnlyListedApplications,
            StartWithWindows = settings.StartWithWindows,
            ShowOverlay = settings.ShowOverlay,
            OverlayColor = settings.OverlayColor.ToString().ToLowerInvariant(),
            DetailedLogging = settings.DetailedLogging,
            RecordSessions = settings.RecordSessions,
        };
        File.WriteAllText(FilePath, JsonSerializer.Serialize(stored, Json));
        _logger.LogInformation("Saved settings to {Path}: server {Server}, {Paired}, {AppCount} allowed applications ({Apps}), " +
                               "start with Windows {StartWithWindows}, screen frame {Overlay}, detailed logging {Detailed}, recording {Recording}",
            FilePath, string.IsNullOrEmpty(settings.ServerUrl) ? "(none)" : settings.ServerUrl, settings.IsPaired ? "paired" : "not paired",
            settings.Applications.Count, string.Join(", ", settings.Applications.Select(a => a.Name)), settings.StartWithWindows,
            settings.ShowOverlay ? settings.OverlayColor.ToString() : "off", settings.DetailedLogging, settings.RecordSessions);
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
        {
            // Another Windows user's or computer's token cannot be decrypted: keep the other settings and pair again.
            try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(value[6..]), Entropy, DataProtectionScope.CurrentUser)); }
            catch (CryptographicException) { return ""; }
        }
        if (value.StartsWith("plain:"))
            return Encoding.UTF8.GetString(Convert.FromBase64String(value[6..]));
        return "";
    }

    private sealed class StoredSettings
    {
        public string ServerUrl { get; set; } = "";
        public string ProtectedDeviceToken { get; set; } = "";
        public List<AllowedApplication> Applications { get; set; } = [];
        public bool OnlyListedApplications { get; set; }
        public bool StartWithWindows { get; set; } = true;
        public bool ShowOverlay { get; set; } = true;
        public string OverlayColor { get; set; } = "green";
        public bool DetailedLogging { get; set; }
        public bool RecordSessions { get; set; }
    }
}
