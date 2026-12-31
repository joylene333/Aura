using FlowDesk.Agent;
using FlowDesk.Contracts;

namespace FlowDesk.Services;

/// <summary>
/// Turns the settings from the server's admin page into FlowDesk's own, and the other way for a computer whose settings
/// were changed on it before the server set any.
/// </summary>
public static class ManagedSettings
{
    /// <summary>The settings to use from now on: the server's, checked on this computer, with this computer's pairing.</summary>
    public static FlowDeskSettings Apply(FlowDeskSettings current, ComputerSettings received)
    {
        var problems = new List<string>();
        var (apps, refused) = ServerSettings.Applications(received.Applications ?? []);
        if (refused.Count > 0)
            problems.Add($"Left out of the allowed applications (FlowDesk never opens command shells or system tools): {string.Join(", ", refused)}.");
        var (folder, folderProblem) = ServerSettings.DownloadFolder(received.RoutineFolder);
        if (folderProblem is not null)
            problems.Add($"The folder for web routine downloads ({received.RoutineFolder}) was not used because {folderProblem}; " +
                         "web routines save to Downloads/FlowDesk instead.");

        return new FlowDeskSettings
        {
            ServerUrl = current.ServerUrl,
            DeviceToken = current.DeviceToken,
            Theme = current.Theme, // this computer's own
            Applications = apps,
            OnlyListedApplications = received.OnlyListedApplications,
            StartWithWindows = received.StartAtSignIn,
            ShowOverlay = received.ShowOverlay,
            OverlayColor = string.Equals(received.OverlayColor, "blue", StringComparison.OrdinalIgnoreCase) ? OverlayColor.Blue : OverlayColor.Green,
            DetailedLogging = received.DetailedLogging,
            RecordSessions = received.RecordSessions,
            RoutineFolder = folder,
            ManagedByServer = true,
            SettingsProblem = problems.Count == 0 ? null : string.Join(" ", problems),
        };
    }

    /// <summary>
    /// The settings changed on this computer, for a server that has not set any yet (it keeps them as this computer's
    /// own). Null once the server has sent settings, or when nothing was changed from FlowDesk's defaults.
    /// </summary>
    public static ComputerSettings? Local(FlowDeskSettings settings)
    {
        if (settings.ManagedByServer) return null;
        var defaults = new FlowDeskSettings();
        var changed = settings.Applications.Count > 0 || settings.OnlyListedApplications != defaults.OnlyListedApplications ||
                      settings.StartWithWindows != defaults.StartWithWindows || settings.ShowOverlay != defaults.ShowOverlay ||
                      settings.OverlayColor != defaults.OverlayColor || settings.DetailedLogging != defaults.DetailedLogging ||
                      settings.RecordSessions != defaults.RecordSessions || !string.IsNullOrWhiteSpace(settings.RoutineFolder);
        if (!changed) return null;
        return new ComputerSettings
        {
            Applications = settings.Applications.Select(a => new ListedApplication(a.Name, a.Path, a.Arguments)).ToArray(),
            OnlyListedApplications = settings.OnlyListedApplications,
            ShowOverlay = settings.ShowOverlay,
            OverlayColor = settings.OverlayColor == OverlayColor.Blue ? "blue" : "green",
            RecordSessions = settings.RecordSessions,
            DetailedLogging = settings.DetailedLogging,
            StartAtSignIn = settings.StartWithWindows,
            RoutineFolder = settings.RoutineFolder.Trim(),
        };
    }

    /// <summary>The two need FlowDesk's connection set up again (what it may open, the frame, recording, the folder).</summary>
    public static bool NeedsRestart(FlowDeskSettings before, FlowDeskSettings after) =>
        !before.Applications.SequenceEqual(after.Applications) || before.OnlyListedApplications != after.OnlyListedApplications ||
        before.ShowOverlay != after.ShowOverlay || before.OverlayColor != after.OverlayColor ||
        before.RecordSessions != after.RecordSessions || before.RoutineFolder != after.RoutineFolder ||
        before.SettingsProblem != after.SettingsProblem;

    /// <summary>Anything to save at all.</summary>
    public static bool Differ(FlowDeskSettings before, FlowDeskSettings after) =>
        NeedsRestart(before, after) || before.ManagedByServer != after.ManagedByServer ||
        before.StartWithWindows != after.StartWithWindows || before.DetailedLogging != after.DetailedLogging;
}
