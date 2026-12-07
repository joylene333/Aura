using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace Aura.Services;

/// <summary>Adds or removes Aura from the current user's "run at sign-in" list.</summary>
public static class WindowsStartup
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Aura";

    /// <summary>Command-line flag used when Windows starts Aura, so it starts quietly in the tray.</summary>
    public const string BackgroundFlag = "--background";

    public static void Apply(bool enabled)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true) ?? Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled && Environment.ProcessPath is { } exe)
            key.SetValue(ValueName, $"\"{exe}\" {BackgroundFlag}");
        else
            key.DeleteValue(ValueName, throwOnMissingValue: false);
        AppLogging.For(nameof(WindowsStartup)).LogInformation(
            enabled ? "Aura will start when this user signs in to Windows" : "Aura will not start at sign-in");
    }
}
