namespace FlowDesk.Services;

/// <summary>What the settings change on this computer outside FlowDesk's window.</summary>
internal static class ComputerSetup
{
    /// <summary>Applies starting at sign-in, on the system it runs on, and what is written to the log.</summary>
    public static void Apply(FlowDeskSettings settings)
    {
        WindowsStartup.Apply(settings.StartWithWindows);
        MacStartup.Apply(settings.StartWithWindows);
        LinuxStartup.Apply(settings.StartWithWindows);
        AppLogging.Apply(settings);
    }
}
