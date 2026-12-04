namespace Aura.Agent;

public sealed class ComputerUseOptions
{
    /// <summary>Screenshots are scaled down to fit inside this box before they reach the model.</summary>
    public int MaxScreenshotWidth { get; set; } = 1280;
    public int MaxScreenshotHeight { get; set; } = 800;

    public int DefaultMaxSteps { get; set; } = 60;
    public TimeSpan DefaultTimeout { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Pause after each action so the UI can repaint before the next screenshot.</summary>
    public TimeSpan SettleDelay { get; set; } = TimeSpan.FromMilliseconds(700);

    /// <summary>Delay between typed characters. Some legacy apps drop keys that arrive too fast.</summary>
    public TimeSpan TypingDelay { get; set; } = TimeSpan.FromMilliseconds(15);

    /// <summary>
    /// If the mouse pointer moves further than this (physical pixels) between Aura's own actions,
    /// someone at the machine has taken over and the task stops.
    /// </summary>
    public int UserTakeoverThresholdPixels { get; set; } = 40;

    /// <summary>
    /// How many of the most recent screenshots stay in the conversation. Older ones become a short
    /// text note, which keeps long runs affordable. 0 keeps every screenshot (no history edits).
    /// </summary>
    public int KeepRecentScreenshots { get; set; } = 0;

    /// <summary>How often the model may answer without acting before the task is failed.</summary>
    public int MaxIdleTurns { get; set; } = 3;

    /// <summary>
    /// Report a reduced JPEG of the screen with each step (<see cref="Aura.Contracts.ProgressKind.Screenshot"/>),
    /// so the web app can show people what Aura sees.
    /// </summary>
    public bool ReportScreenshots { get; set; }

    /// <summary>Reported screenshots fit inside this width (height keeps the aspect ratio).</summary>
    public int ReportedScreenshotMaxWidth { get; set; } = 1024;
    public int ReportedScreenshotJpegQuality { get; set; } = 70;

    /// <summary>
    /// How long Aura waits for an answer in the chat before it gives up on the question. The
    /// waiting time does not count against the task's timeout.
    /// </summary>
    public TimeSpan MaxUserWait { get; set; } = TimeSpan.FromMinutes(30);
}
