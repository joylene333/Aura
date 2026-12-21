using Microsoft.Playwright;

namespace FlowDesk.Agent.Routines;

/// <summary>FlowDesk's own hidden browser, as web routines use it: a tab of their own for each run.</summary>
public interface IRoutineBrowser
{
    Task<IPage> OpenTabAsync(CancellationToken cancellationToken);
    Task CloseTabAsync(IPage page);
}

public sealed class WebRoutineOptions
{
    /// <summary>
    /// Where routines save files on this computer: each run in a folder inside it (the routine's name, or the folder the
    /// run asks for). The server can never choose a place outside it.
    /// </summary>
    public string DownloadFolder { get; init; } = DefaultDownloadFolder();

    /// <summary>
    /// Whether pages on this computer or its network (localhost, private addresses, intranet names) may be opened or
    /// downloaded from. Off: a routine cannot make this PC's browser reach into its own network.
    /// </summary>
    public bool AllowLocalPages { get; init; }

    /// <summary>The largest file a routine saves.</summary>
    public long MaxFileBytes { get; init; } = 50L * 1024 * 1024;

    /// <summary>The most files one run saves.</summary>
    public int MaxFiles { get; init; } = 500;

    /// <summary>The most pages of a list one collect step reads.</summary>
    public int MaxPages { get; init; } = 100;

    /// <summary>How long a page may take to load, or an element to appear.</summary>
    public TimeSpan StepTimeout { get; init; } = TimeSpan.FromSeconds(45);

    /// <summary>
    /// How long a collect step waits for its list's rows before it also looks for the list among the page's lists (the
    /// site changed the page since the routine was learned).
    /// </summary>
    public TimeSpan FindListAfter { get; init; } = TimeSpan.FromSeconds(8);

    /// <summary>While the model has not answered, how often the run says it is still waiting.</summary>
    public TimeSpan ModelWaitNotice { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>How long a click or a choice may keep the page changing (a slow search) before FlowDesk goes on.</summary>
    public TimeSpan ChangeTimeout { get; init; } = TimeSpan.FromSeconds(40);

    /// <summary>How long the page must stay still (no changes, no requests of its own) to count as finished.</summary>
    public TimeSpan QuietTime { get; init; } = TimeSpan.FromMilliseconds(600);

    /// <summary>The longest a replay may take.</summary>
    public TimeSpan RunTimeout { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>The longest learning may take.</summary>
    public TimeSpan LearnTimeout { get; init; } = TimeSpan.FromMinutes(20);

    /// <summary>The most actions the model may take while learning.</summary>
    public int MaxLearnActions { get; init; } = 30;

    /// <summary>Model calls are retried this many times when the provider has a temporary problem.</summary>
    public int ModelRetries { get; init; } = 3;

    public TimeSpan? ModelRetryDelay { get; init; }

    /// <summary>At most this many routines run at once on this computer; more wait their turn.</summary>
    public int MaxParallelRuns { get; init; } = 2;

    public static string DefaultDownloadFolder()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(string.IsNullOrEmpty(home) ? Path.GetTempPath() : home, "Downloads", "FlowDesk");
    }
}
