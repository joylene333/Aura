using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace FlowDesk.Services;

/// <summary>Adds or removes FlowDesk from the current user's "run at sign-in" list.</summary>
public static class WindowsStartup
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "FlowDesk";
    private const string LegacyValueName = "Aura"; // the app's name before FlowDesk; its entry points at an exe that is gone

    /// <summary>Command-line flag used when Windows starts FlowDesk, so it starts quietly in the tray.</summary>
    public const string BackgroundFlag = "--background";

    public static void Apply(bool enabled)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true) ?? Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled && Environment.ProcessPath is { } exe)
            key.SetValue(ValueName, $"\"{exe}\" {BackgroundFlag}");
        else
            key.DeleteValue(ValueName, throwOnMissingValue: false);
        key.DeleteValue(LegacyValueName, throwOnMissingValue: false);
        AppLogging.For(nameof(WindowsStartup)).LogInformation(
            enabled ? "FlowDesk will start when this user signs in to Windows" : "FlowDesk will not start at sign-in");
    }
}
