using System.Reflection;

namespace FlowDesk.Contracts;

/// <summary>
/// How FlowDesk behaves on this computer, set on the server's admin page (for all computers, or for this one) and
/// sent in <see cref="AgentSocketProtocol.MessageTypes.SettingsApply"/> when FlowDesk connects and whenever someone
/// saves. FlowDesk keeps the last ones it got. Names for applications are not here: they come with each task.
/// </summary>
[Obfuscation(Exclude = true, ApplyToMembers = true)]
public sealed class ComputerSettings
{
    /// <summary>Programs FlowDesk may open besides the installed applications (or instead of them).</summary>
    public IReadOnlyList<ListedApplication> Applications { get; init; } = [];

    /// <summary>Open only the listed applications, not everything installed.</summary>
    public bool OnlyListedApplications { get; init; }

    /// <summary>Draw a coloured frame around the screen while FlowDesk controls it (Windows).</summary>
    public bool ShowOverlay { get; init; } = true;

    /// <summary>"green" or "blue".</summary>
    public string OverlayColor { get; init; } = "green";

    /// <summary>Keep each task's screenshots and steps on the computer for 7 days.</summary>
    public bool RecordSessions { get; init; }

    /// <summary>Write customer data to the log in full (secrets are masked either way).</summary>
    public bool DetailedLogging { get; init; }

    /// <summary>Start FlowDesk when the user signs in.</summary>
    public bool StartAtSignIn { get; init; } = true;

    /// <summary>Where web routines save files (each run in a folder inside it); empty for Downloads/FlowDesk. FlowDesk
    /// refuses system, program and start-up folders.</summary>
    public string RoutineFolder { get; init; } = "";
}

/// <summary>A program FlowDesk may open: the name people use, the full path on this computer, optional arguments.</summary>
[Obfuscation(Exclude = true, ApplyToMembers = true)]
public sealed record ListedApplication(string Name, string Path, string? Arguments = null);
