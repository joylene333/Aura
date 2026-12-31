namespace FlowDesk.Agent;

public sealed class ComputerUseOptions
{
    /// <summary>The kind of computer FlowDesk operates, for the wording the model reads and the shortcuts it uses.</summary>
    public DesktopPlatform Platform { get; set; } = DesktopPlatform.Windows;

    /// <summary>Screenshots are scaled down to fit inside this box before they reach the model.</summary>
    public int MaxScreenshotWidth { get; set; } = 1280;
    public int MaxScreenshotHeight { get; set; } = 800;

    public int DefaultMaxSteps { get; set; } = 60;
    public TimeSpan DefaultTimeout { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// The longest pause after an action, for the application to react before the next screenshot. With
    /// <see cref="WaitForStillScreen"/> FlowDesk goes on as soon as the screen stops changing; otherwise it always
    /// waits this long. Zero: no pause.
    /// </summary>
    public TimeSpan SettleDelay { get; set; } = TimeSpan.FromMilliseconds(1500);

    /// <summary>
    /// After an action, look at the screen every <see cref="SettleCheckInterval"/> (after at least
    /// <see cref="MinSettleDelay"/>) and go on once two looks in a row are alike, instead of always waiting
    /// <see cref="SettleDelay"/>: a quick application is not waited for, a slow one gets longer.
    /// </summary>
    public bool WaitForStillScreen { get; set; } = true;
    public TimeSpan MinSettleDelay { get; set; } = TimeSpan.FromMilliseconds(150);
    public TimeSpan SettleCheckInterval { get; set; } = TimeSpan.FromMilliseconds(100);

    /// <summary>Delay between typed characters.</summary>
    public TimeSpan TypingDelay { get; set; } = TimeSpan.FromMilliseconds(5);

    /// <summary>
    /// Some older applications drop keys that arrive fast. When a field FlowDesk filled reads back with characters
    /// missing, it types the value again with this delay between characters.
    /// </summary>
    public TimeSpan SlowTypingDelay { get; set; } = TimeSpan.FromMilliseconds(40);

    /// <summary>
    /// If the mouse pointer moves further than this (physical pixels) between FlowDesk's own actions,
    /// someone at the machine has taken over and the task stops.
    /// </summary>
    public int UserTakeoverThresholdPixels { get; set; } = 40;

    /// <summary>
    /// How many of the most recent screenshots stay in the conversation. Older ones become a short
    /// text note, which keeps long runs affordable. 0 keeps every screenshot (no history edits).
    /// </summary>
    /// <remarks>
    /// Screenshots are removed in batches (once there are <see cref="KeepRecentScreenshots"/> + 3, down to
    /// <see cref="KeepRecentScreenshots"/>), so the start of the conversation stays the same for a few steps and a
    /// model server that caches it (prompt or prefix caching) can reuse it.
    /// </remarks>
    public int KeepRecentScreenshots { get; set; } = 3;

    /// <summary>
    /// Before a model's first task, find out with one small picture whether it gives positions in the screenshot's pixels
    /// or on a scale from 0 to 1000, as several models do whatever they are told (see <see cref="PositionScale"/>).
    /// </summary>
    public bool CheckPositionScale { get; set; }

    /// <summary>How often the model may answer without acting before the task is failed.</summary>
    public int MaxIdleTurns { get; set; } = 3;

    /// <summary>
    /// Refuse the same action again right after it changed nothing on the screen (the same click, keys or text), with a
    /// hint to try something else.
    /// </summary>
    public bool RepeatCheck { get; set; } = true;

    /// <summary>
    /// After this many steps in a row whose actions changed nothing on the screen, FlowDesk is stuck: it asks the
    /// person in the chat what to do, or stops when nobody can be asked. 0 turns this off.
    /// </summary>
    public int StuckAfterUnchangedSteps { get; set; } = 6;

    /// <summary>
    /// Report a reduced JPEG of the screen with each step (<see cref="FlowDesk.Contracts.ProgressKind.Screenshot"/>),
    /// so the web app can show people what FlowDesk sees.
    /// </summary>
    public bool ReportScreenshots { get; set; }

    /// <summary>Reported screenshots fit inside this width (height keeps the aspect ratio).</summary>
    public int ReportedScreenshotMaxWidth { get; set; } = 1024;
    public int ReportedScreenshotJpegQuality { get; set; } = 70;

    /// <summary>
    /// How long FlowDesk waits for an answer in the chat before it gives up on the question. The
    /// waiting time does not count against the task's timeout.
    /// </summary>
    public TimeSpan MaxUserWait { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Send the active window's controls (from UI Automation) with each screenshot and offer the
    /// control tools, when the host provides UI Automation.
    /// </summary>
    public bool UseControlList { get; set; } = true;

    /// <summary>How long reading the control list may take before FlowDesk goes on with the screenshot alone.</summary>
    public TimeSpan ControlListTimeout { get; set; } = TimeSpan.FromMilliseconds(1500);

    /// <summary>
    /// Tell the model, with each screenshot, which control has the keyboard focus and its value, when the host can
    /// read it (UI Automation on Windows, the Accessibility API on a Mac, AT-SPI on Linux).
    /// </summary>
    public bool ReadFocus { get; set; } = true;

    /// <summary>How long reading the keyboard focus may take before FlowDesk goes on without it.</summary>
    public TimeSpan FocusReadTimeout { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// When the active window lists no controls (a game, a picture, a remote desktop, a custom-drawn window), the text on the
    /// screen is read (OCR, on the computer) and given to the model with each screenshot, so it can aim at words.
    /// </summary>
    public bool ReadScreenText { get; set; } = true;

    /// <summary>How long a screenshot waits for its text; a slower read is used with the next one if the screen has not changed.</summary>
    public TimeSpan ScreenTextWait { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>A window with fewer controls than this in its list counts as listing none, for <see cref="ReadScreenText"/>.</summary>
    public int FewControls { get; set; } = 3;

    /// <summary>
    /// When the model calls task_complete, check a fresh screenshot with a separate model call before
    /// reporting success.
    /// </summary>
    public bool VerifyCompletion { get; set; } = true;

    /// <summary>
    /// Skip the completion check when FlowDesk already has proof: every value it entered read back as intended, and
    /// the model noted a screen showing the work saved after the last of them.
    /// </summary>
    public bool SkipCheckWhenProven { get; set; } = true;

    /// <summary>
    /// When the person can be asked, check the task's instructions and data for missing or contradictory values with a
    /// separate model call while the first steps run, and ask about them early rather than halfway through.
    /// </summary>
    public bool CheckDataFirst { get; set; } = true;

    /// <summary>After this many unconfirmed task_complete calls, the task ends anyway, with a note in the summary.</summary>
    public int MaxRejectedCompletions { get; set; } = 2;

    /// <summary>Retries when the model provider has a temporary problem (rate limit, overload, server error, network).</summary>
    public int ModelRetries { get; set; } = 3;

    /// <summary>The wait before the first retry; it doubles for each further retry.</summary>
    public TimeSpan ModelRetryDelay { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>After starting an application, how long FlowDesk waits for its window to bring it to the front.</summary>
    public TimeSpan ApplicationStartTimeout { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>How often FlowDesk looks for the started application's window.</summary>
    public TimeSpan ApplicationPollInterval { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>The pause after starting an application when FlowDesk cannot see windows (not on Windows).</summary>
    public TimeSpan ApplicationStartWait { get; set; } = TimeSpan.FromSeconds(3);
}
