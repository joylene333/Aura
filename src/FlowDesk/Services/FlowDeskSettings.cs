using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FlowDesk.Agent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowDesk.Services;

public sealed class FlowDeskSettings
{
    public string ServerUrl { get; set; } = "";
    public string DeviceToken { get; set; } = "";
    public List<AllowedApplication> Applications { get; set; } = [];

    /// <summary>Open only the listed applications, not everything in the Start menu.</summary>
    public bool OnlyListedApplications { get; set; }

    public bool StartWithWindows { get; set; } = true;

    /// <summary>Draw a coloured frame around the screen while FlowDesk controls it.</summary>
    public bool ShowOverlay { get; set; } = true;
    public OverlayColor OverlayColor { get; set; } = OverlayColor.Green;

    /// <summary>Write customer data to the log files in full. Secrets are masked either way.</summary>
    public bool DetailedLogging { get; set; }

    /// <summary>Keep each task's screenshots and steps on this PC for 7 days, for audits and debugging.</summary>
    public bool RecordSessions { get; set; }

    /// <summary>Where web routines save files (each run in a folder inside it); empty for Downloads/FlowDesk.</summary>
    public string RoutineFolder { get; set; } = "";

    /// <summary>How the window looks. Chosen on this computer, never by the server.</summary>
    public WindowTheme Theme { get; set; } = WindowTheme.Light;

    /// <summary>The settings above, but for the theme, came from the server's admin page (not set on this computer).</summary>
    public bool ManagedByServer { get; set; }

    /// <summary>A setting from the server FlowDesk could not use, and what it did instead (null when none).</summary>
    public string? SettingsProblem { get; set; }

    public bool IsPaired => !string.IsNullOrWhiteSpace(ServerUrl) && !string.IsNullOrWhiteSpace(DeviceToken);
}

/// <summary>
/// Saves settings to FlowDesk's folder in the user's settings (%AppData%\FlowDesk\settings.json on Windows). The
/// pairing token is kept so that only this user on this machine can read it: encrypted with DPAPI on Windows, in the
/// Keychain on a Mac, in the desktop keyring on Linux. Settings saved before the app
/// was renamed (in %AppData%\Aura) are read and saved to the new folder once.
/// </summary>
public class SettingsStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static readonly byte[] Entropy = "FlowDesk.DeviceToken.v1"u8.ToArray();
    private static readonly byte[] LegacyEntropy = "Aura.DeviceToken.v1"u8.ToArray(); // the app's name before FlowDesk

    private readonly ILogger _logger;

    // The token as last read or written, and how it is kept in the file: saving settings again with the same token keeps
    // it as it is, so the keyring (or DPAPI) is not asked again each time the server sends settings.
    private string? _knownToken;
    private string _knownProtected = "";

    public SettingsStore(string? directory = null, ILogger<SettingsStore>? logger = null)
    {
        // Created if missing: on a fresh Linux account ~/.config may not exist yet, and an empty path would make the folder relative.
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.Create);
        Directory = directory ?? Path.Combine(appData, "FlowDesk");
        LegacyDirectory = directory is null ? Path.Combine(appData, "Aura") : null;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
    }

    public string Directory { get; }
    public string FilePath => Path.Combine(Directory, "settings.json");

    /// <summary>Where the app kept its settings before it was renamed; read only when <see cref="FilePath"/> is missing.</summary>
    public string? LegacyDirectory { get; init; }

    /// <summary>True once <see cref="Load"/> has moved settings saved before the rename to <see cref="FilePath"/>.</summary>
    public bool Migrated { get; private set; }

    private string? ReadPath()
    {
        if (File.Exists(FilePath)) return FilePath;
        var legacy = LegacyDirectory is null ? null : Path.Combine(LegacyDirectory, "settings.json");
        return legacy is not null && File.Exists(legacy) ? legacy : null;
    }

    /// <summary>Why the last <see cref="Load"/> could not read the saved pairing, or null.</summary>
    public string? LoadProblem { get; private set; }

    /// <summary>The names an obfuscator changed that FlowDesk needs, its settings file's included; empty when all is well.</summary>
    internal static IReadOnlyList<string> LostNames() => KeptNames.Lost(
        (typeof(StoredSettings), nameof(StoredSettings.ServerUrl)),
        (typeof(StoredSettings), nameof(StoredSettings.ProtectedDeviceToken)));

    public FlowDeskSettings Load()
    {
        try
        {
            if (LostNames() is { Count: > 0 } lost)
            {
                // The settings, and what the server sends, would read as empty: say so instead of "not connected".
                LoadProblem = KeptNames.Problem;
                _logger.LogCritical("{Problem} Lost: {Names}", LoadProblem, string.Join(", ", lost));
            }
            var path = ReadPath();
            if (path is null)
            {
                _logger.LogInformation("No settings yet ({Path}); starting unpaired", FilePath);
                return new FlowDeskSettings();
            }
            if (path != FilePath)
                _logger.LogInformation("Moving the settings saved before the rename from {Path} to {NewPath}", path, FilePath);
            var stored = JsonSerializer.Deserialize<StoredSettings>(File.ReadAllText(path), Json) ?? new StoredSettings();
            var settings = new FlowDeskSettings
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
                RoutineFolder = stored.RoutineFolder ?? "",
                Theme = WindowThemes.FromText(stored.Theme),
                ManagedByServer = stored.ManagedByServer,
                SettingsProblem = stored.SettingsProblem,
            };
            // Kept as it is on the next save, unless it changes. DPAPI is not remembered: it asks nobody, and a token saved
            // before the rename is encrypted again on the next save.
            if (settings.DeviceToken.Length > 0 && !stored.ProtectedDeviceToken.StartsWith("dpapi:", StringComparison.Ordinal))
                (_knownToken, _knownProtected) = (settings.DeviceToken, stored.ProtectedDeviceToken);
            if (settings.DeviceToken.Length == 0 && stored.ProtectedDeviceToken.Length > 0)
            {
                LoadProblem = PairingTokenProblem.Unreadable(
                    OperatingSystem.IsMacOS() ? DesktopPlatform.MacOS : OperatingSystem.IsLinux() ? DesktopPlatform.Linux : DesktopPlatform.Windows);
                _logger.LogWarning("{Problem}", LoadProblem);
            }
            _logger.LogInformation("Loaded settings from {Path}: server {Server}, {Paired}, {AppCount} allowed applications, " +
                                   "start at sign-in {StartAtSignIn}, screen frame {Overlay}, detailed logging {Detailed}, recording {Recording}",
                path, string.IsNullOrEmpty(settings.ServerUrl) ? "(none)" : settings.ServerUrl, settings.IsPaired ? "paired" : "not paired",
                settings.Applications.Count, settings.StartWithWindows, settings.ShowOverlay ? settings.OverlayColor.ToString() : "off",
                settings.DetailedLogging, settings.RecordSessions);
            if (path != FilePath) TryMigrate(settings);
            return settings;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not read the settings in {Path}; starting with defaults", FilePath);
            return new FlowDeskSettings();
        }
    }

    public virtual void Save(FlowDeskSettings settings)
    {
        System.IO.Directory.CreateDirectory(Directory);
        var stored = new StoredSettings
        {
            ServerUrl = settings.ServerUrl.Trim(),
            ProtectedDeviceToken = ProtectOnce(settings.DeviceToken.Trim()),
            Applications = settings.Applications,
            OnlyListedApplications = settings.OnlyListedApplications,
            StartWithWindows = settings.StartWithWindows,
            ShowOverlay = settings.ShowOverlay,
            OverlayColor = settings.OverlayColor.ToString().ToLowerInvariant(),
            DetailedLogging = settings.DetailedLogging,
            RecordSessions = settings.RecordSessions,
            RoutineFolder = settings.RoutineFolder.Trim(),
            Theme = WindowThemes.ToText(settings.Theme),
            ManagedByServer = settings.ManagedByServer,
            SettingsProblem = settings.SettingsProblem,
        };
        WritePrivately(FilePath, JsonSerializer.Serialize(stored, Json));
        _logger.LogInformation("Saved settings to {Path}: server {Server}, {Paired}, {AppCount} allowed applications ({Apps}), " +
                               "start at sign-in {StartAtSignIn}, screen frame {Overlay}, detailed logging {Detailed}, recording {Recording}",
            FilePath, string.IsNullOrEmpty(settings.ServerUrl) ? "(none)" : settings.ServerUrl, settings.IsPaired ? "paired" : "not paired",
            settings.Applications.Count, string.Join(", ", settings.Applications.Select(a => a.Name)), settings.StartWithWindows,
            settings.ShowOverlay ? settings.OverlayColor.ToString() : "off", settings.DetailedLogging, settings.RecordSessions);
    }

    private void TryMigrate(FlowDeskSettings settings)
    {
        try { Save(settings); Migrated = true; }
        catch (Exception ex) { _logger.LogWarning(ex, "Could not save the moved settings to {Path}; they are read from the old folder until the next save", FilePath); }
    }

    /// <summary>Writes the file so that, on a Mac or Linux, only this user can read it (as the profile folder does on Windows).</summary>
    private static void WritePrivately(string path, string text)
    {
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(path, text);
            return;
        }
        const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        if (File.Exists(path)) File.SetUnixFileMode(path, ownerOnly); // before the new contents are in it
        using var stream = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.Create, Access = FileAccess.Write, UnixCreateMode = ownerOnly,
        });
        using var writer = new StreamWriter(stream);
        writer.Write(text);
    }

    private const string KeychainMarker = "keychain:";
    private const string KeyringMarker = "secret-service:";

    private string ProtectOnce(string token)
    {
        if (_knownToken is not null && token == _knownToken) return _knownProtected;
        var stored = Protect(token);
        (_knownToken, _knownProtected) = (token, stored);
        return stored;
    }

    private static string Protect(string value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var bytes = Encoding.UTF8.GetBytes(value);
        if (OperatingSystem.IsWindows())
            return "dpapi:" + Convert.ToBase64String(ProtectedData.Protect(bytes, Entropy, DataProtectionScope.CurrentUser));
        // On a Mac the token goes into the login Keychain; the file only records that it is there.
        if (OperatingSystem.IsMacOS() && MacKeychain.Save(value)) return KeychainMarker;
        // On Linux it goes into the desktop's keyring (GNOME Keyring, KWallet) when there is one.
        if (OperatingSystem.IsLinux() && LinuxSecretStore.Save(value)) return KeyringMarker;
        return "plain:" + Convert.ToBase64String(bytes); // no keyring: the file is readable only by this user
    }

    private static string Unprotect(string value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        if (value.StartsWith("dpapi:") && OperatingSystem.IsWindows())
        {
            // Another Windows user's or computer's token cannot be decrypted: keep the other settings and pair again.
            // A token saved before the rename was encrypted with the old entropy; the next save re-encrypts it.
            var data = Convert.FromBase64String(value[6..]);
            foreach (var entropy in new[] { Entropy, LegacyEntropy })
            {
                try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(data, entropy, DataProtectionScope.CurrentUser)); }
                catch (CryptographicException) { }
            }
            return "";
        }
        if (value == KeychainMarker && OperatingSystem.IsMacOS())
            return MacKeychain.Load();
        if (value == KeyringMarker && OperatingSystem.IsLinux())
            return LinuxSecretStore.Load();
        if (value.StartsWith("plain:"))
            return Encoding.UTF8.GetString(Convert.FromBase64String(value[6..]));
        return "";
    }

    [Obfuscation(Exclude = true, ApplyToMembers = true)]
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
        public string? RoutineFolder { get; set; }
        public string? Theme { get; set; }
        public bool ManagedByServer { get; set; }
        public string? SettingsProblem { get; set; }
    }
}
