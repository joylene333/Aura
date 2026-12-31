using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using FlowDesk.Agent.Logging;
using FlowDesk.Contracts;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowDesk.Agent.Tools;

internal enum ToolOutcome { None, Completed, Failed, UserTookOver, StoppedFromChat }

/// <summary>
/// The functions the model calls to operate the computer. Every coordinate is in the pixel space
/// of the latest screenshot. Each action ends the model's turn, so the model always looks at a
/// fresh screenshot before it decides the next action.
/// </summary>
[Obfuscation(Exclude = true, ApplyToMembers = true)]
internal sealed partial class ComputerTools(
    IComputer computer,
    ScreenScaler scaler,
    IApplicationLauncher launcher,
    ComputerUseOptions options,
    Action<ProgressKind, string> report,
    Func<UserInputKind, string, CancellationToken, Task<UserInputReply>>? ask = null,
    ILogger? logger = null,
    IUiAutomation? ui = null,
    IWindowGuard? guard = null,
    ApplicationSwitcher? switcher = null,
    Func<RawScreenshot>? captureScreen = null,
    IFocusReader? focus = null)
{
    /// <summary>Screens kept as proof that the work was saved, newest last.</summary>
    private readonly List<SavedProof> _proofs = [];
    public const int MaxProofs = 3;
    private readonly ApplicationSwitcher _apps = switcher ?? new ApplicationSwitcher(new ApplicationCatalog(launcher), launcher, null, options, logger: logger);
    private readonly ILogger _log = logger ?? NullLogger.Instance;
    private ScreenPoint? _lastCursor;

    /// <summary>Opens and switches between the allowed applications.</summary>
    public ApplicationSwitcher Apps => _apps;

    // For the other parts of this class (ScreenTools.cs): the constructor's parameters are only in scope here.
    private IComputer Computer => computer;
    private ScreenScaler Scaler => scaler;
    private IWindowGuard? Guard => guard;
    private ComputerUseOptions Options => options;
    private RawScreenshot Capture() => (captureScreen ?? computer.CaptureScreen)();

    public ToolOutcome Outcome { get; private set; }
    public string? OutcomeMessage { get; private set; }

    /// <summary>The control list sent with the latest screenshot; control numbers refer to it.</summary>
    public UiSnapshot? Controls { get; set; }

    /// <summary>The model's plan, shown to it again with every screenshot.</summary>
    public string? Plan { get; private set; }

    /// <summary>
    /// Screens the model noted, with note_saved, as showing the work saved. The completion check looks at
    /// them, because a task may end by logging out or closing the application, which hides the work.
    /// </summary>
    public IReadOnlyList<SavedProof> Proofs => _proofs;

    /// <summary>The completion check did not confirm task_complete: the task goes on.</summary>
    public void ResetOutcome()
    {
        Outcome = ToolOutcome.None;
        OutcomeMessage = null;
    }

    /// <summary>Number of actions actually performed on the machine.</summary>
    public int ActionCount { get; private set; }

    public void RememberCursor() => _lastCursor = computer.GetCursorPosition();

    /// <summary>Notices actions that change nothing on the screen; the agent tells it what each step left on the screen.</summary>
    public ProgressWatch Progress { get; } = new(options);

    /// <summary>What FlowDesk draws on the model's screenshots (<see cref="ScreenMarkModes"/>); in grid mode, close-ups are gridded too.</summary>
    public string Marks { get; init; } = ScreenMarkModes.Controls;

    /// <summary>Where the task's time goes; the tools add the time they spend acting.</summary>
    public TaskTimes Times { get; init; } = new();

    /// <summary>The action under way, recorded as done if it ends with <see cref="End"/>.</summary>
    private ActionKey? _pending;

    /// <summary>The tools whose actions count for <see cref="Progress"/>: they act on the application.</summary>
    private static readonly HashSet<string> Acting =
    [
        "click", "drag", "scroll", "type_text", "type_rows", "press_keys", "set_field", "press_control", "set_checked",
        "select_option", "open_application", "switch_to_application", "fill_form", "fill_cells",
    ];

    /// <summary>Why this action should not be done again (it just changed nothing), or null to go ahead.</summary>
    private string? Repeats(ActionKey action)
    {
        _pending = action;
        if (Progress.Repeats(action) is not { } refused) return null;
        // The model looks at a fresh screenshot before it tries anything else, and each refusal counts as a step.
        EndTurn();
        return refused;
    }

    /// <summary>Some of the names the model sees (see <see cref="Agent.KeptNames"/>).</summary>
    internal static readonly string[] KeptNames = ["Click(button", "TypeText(clearFirst", "FillForm(fields", "PressKeys(keys", "PressControl(name", "OpenApplication(name", "ReadText(find", "NoteFound(what"];

    public IList<AITool> Create()
    {
        var tools = new List<AITool>
        {
            AIFunctionFactory.Create(Click, "click"),
            AIFunctionFactory.Create(MoveMouse, "move_mouse"),
            AIFunctionFactory.Create(Drag, "drag"),
            AIFunctionFactory.Create(Scroll, "scroll"),
            AIFunctionFactory.Create(TypeText, "type_text"),
            AIFunctionFactory.Create(TypeRows, "type_rows"),
            AIFunctionFactory.Create(FillForm, "fill_form", ui is not null ? FillFormDescription + FillFormControls : FillFormDescription),
            AIFunctionFactory.Create(PressKeys, "press_keys"),
            AIFunctionFactory.Create(Wait, "wait"),
            AIFunctionFactory.Create(Zoom, "zoom"),
            AIFunctionFactory.Create(TaskComplete, "task_complete"),
            AIFunctionFactory.Create(TaskFailed, "task_failed"),
            AIFunctionFactory.Create(UpdatePlan, "update_plan"),
            AIFunctionFactory.Create(NoteSaved, "note_saved"),
            AIFunctionFactory.Create(NoteFound, "note_found"),
            AIFunctionFactory.Create(WaitUntil, "wait_until"),
            AIFunctionFactory.Create(SetGrid, "set_grid"),
            AIFunctionFactory.Create(ReadGrid, "read_grid"),
            AIFunctionFactory.Create(ClickCell, "click_cell"),
            AIFunctionFactory.Create(FillCells, "fill_cells"),
            AIFunctionFactory.Create(SaveAppNote, "save_app_note"),
        };

        if (ui is not null)
        {
            tools.Add(AIFunctionFactory.Create(SetField, "set_field"));
            tools.Add(AIFunctionFactory.Create(PressControl, "press_control"));
            tools.Add(AIFunctionFactory.Create(SetChecked, "set_checked"));
            tools.Add(AIFunctionFactory.Create(SelectOption, "select_option"));
        }

        if (ask is not null)
            tools.Add(AIFunctionFactory.Create(AskUser, "ask_user"));
        AddScreenTools(tools);

        if (_apps.Catalog.CanOpen)
        {
            var names = _apps.Catalog.OnlyListed
                ? $"Allowed names: {string.Join(", ", launcher.Applications.Select(a => $"\"{a.Name}\""))}."
                : "Use the name people use or the one in its Start menu entry, for example \"Notepad\" or \"Excel\".";
            tools.Add(AIFunctionFactory.Create(OpenApplication, "open_application",
                $"Opens an application on this computer and brings its window to the front; if it is already open, it is " +
                $"brought to the front instead of being started again. {names} If several applications fit, you are told " +
                "their exact names. Use this instead of hunting for the program in the Start menu."));
            if (_apps.CanSwitch)
                tools.Add(AIFunctionFactory.Create(SwitchToApplication, "switch_to_application",
                    "Brings an open application's window back to the front, for example when it is hidden behind another " +
                    "window or minimised. Same names as open_application. Use this instead of clicking the taskbar."));
        }

        if (options.Platform != DesktopPlatform.Windows)
            tools = tools.Select(t => t is AIFunction f && PlatformText.For(options.Platform, f.Description) is var d && d != f.Description
                ? new DescribedFunction(f, d)
                : t).ToList();
        if (scaler.Unit != PositionScale.PixelUnit)
            tools = tools.Select(t => t is AIFunction f ? new ScaledFunction(f, scaler) : t).ToList();
        return tools.Select(t => t is AIFunction f ? new CheckedFunction(f, this) : t).ToList();
    }

    /// <summary>
    /// A tool as the model calls it: a call with an argument missing, or one that cannot be read, is answered with what
    /// the tool needs, instead of failing (a few failed calls in a row would end the task). Its time counts as FlowDesk
    /// acting, waiting for people excepted, and its text answer reaches the model as plain text (see
    /// <see cref="ToolResults"/>). Otherwise it works exactly as the original.
    /// </summary>
    private sealed class CheckedFunction(AIFunction inner, ComputerTools tools) : DelegatingAIFunction(inner)
    {
        protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            ToolCalls.Coerce(JsonSchema, arguments);
            if (ToolCalls.Missing(JsonSchema, arguments) is { Count: > 0 } missing)
                return tools.BadCall(Name, ToolCalls.MissingMessage(Name, JsonSchema, missing, arguments));
            try
            {
                return ToolResults.Plain(await tools.Times.TimeAsync(() => InnerFunction.InvokeAsync(arguments, cancellationToken).AsTask(), tools.Times.AddActing));
            }
            catch (Exception ex) when (ToolCalls.IsUnreadable(ex))
            {
                tools._log.LogDebug(ex, "The arguments of {Tool} could not be read", Name);
                return tools.BadCall(Name, ToolCalls.UnreadableMessage(Name, JsonSchema, ex));
            }
        }
    }

    /// <summary>The model called a tool with arguments it cannot take: nothing was done, and it looks again before trying.</summary>
    private string BadCall(string tool, string message)
    {
        _log.LogWarning("The model called {Tool} with arguments it cannot take: {Message}", tool, Sensitive.Text(message));
        report(ProgressKind.Warning, $"The model called {tool} incorrectly; it was told what the call needs.");
        if (Acting.Contains(tool)) Progress.Refused(tool);
        _pending = null;
        EndTurn();
        return message;
    }

    /// <summary>A tool whose texts speak of the scale the model gives positions on (see <see cref="PositionScale"/>).</summary>
    private sealed class ScaledFunction(AIFunction inner, ScreenScaler scaler) : DelegatingAIFunction(inner)
    {
        public override string Description { get; } = scaler.Wording(inner.Description);
        public override JsonElement JsonSchema { get; } = Reworded(inner.JsonSchema, scaler);

        private static JsonElement Reworded(JsonElement schema, ScreenScaler scaler)
        {
            using var document = JsonDocument.Parse(scaler.Wording(schema.GetRawText()));
            return document.RootElement.Clone();
        }
    }

    /// <summary>A tool with the wording for this platform; it works exactly as the original.</summary>
    private sealed class DescribedFunction(AIFunction inner, string description) : DelegatingAIFunction(inner)
    {
        public override string Description => description;
    }

    /// <summary>
    /// Why a key chord is refused while the window limit is on: it reaches outside the allowed applications. On
    /// Windows that is every Windows-key shortcut. On a Mac, Command is the ordinary shortcut key, so only the
    /// system's own shortcuts are refused (Spotlight, switching applications, logging out, Mission Control).
    /// </summary>
    private string? SystemShortcut(IReadOnlyList<VirtualKey> chord)
    {
        if (options.Platform == DesktopPlatform.Linux)
            return Linux.LinuxShortcuts.IsSystemShortcut(chord)
                ? "That is a desktop shortcut (the Super key, the applications menu or run dialog, switching windows or " +
                  "workspaces, a terminal, logging out or locking the screen): it reaches outside the applications FlowDesk may use."
                : null;
        if (options.Platform != DesktopPlatform.MacOS)
            return chord.Contains(VirtualKey.LeftWindows)
                ? "Windows-key shortcuts are not allowed: they reach outside the applications FlowDesk may use."
                : null;
        return MacOS.MacShortcuts.IsSystemShortcut(chord)
            ? "That is a system shortcut (Spotlight, switching applications, Mission Control, logging out or force quit): " +
              "it reaches outside the applications FlowDesk may use."
            : null;
    }

    [Description("Clicks at a point on the screen. Use clicks=2 for a double-click.")]
    private async Task<string> Click(
        [Description("X coordinate in screenshot pixels.")] int x,
        [Description("Y coordinate in screenshot pixels.")] int y,
        [Description("left, right or middle. Default left.")] string button = "left",
        [Description("1 for a click, 2 for a double-click.")] int clicks = 1,
        CancellationToken cancellationToken = default)
    {
        if (!Begin(out var stop)) return stop;
        if (!TryMap(x, y, out var point, out var error)) return Refuse("click", error);
        if (!TryParseButton(button, out var mouseButton)) return Refuse("click", $"Unknown button '{button}'. Use left, right or middle.");

        if (guard?.CheckPoint(point) is { } outside) return Refuse("click", outside);

        clicks = Math.Clamp(clicks, 1, 3);
        if (Repeats(new ActionKey("click", $"{mouseButton}|{clicks}", x, y)) is { } again) return Refuse("click", again);
        _log.LogInformation("Click {Button} x{Clicks} at ({X}, {Y}), screen pixel ({PhysicalX}, {PhysicalY})", mouseButton, clicks, x, y, point.X, point.Y);
        computer.Click(point, mouseButton, clicks);
        return await End($"{(clicks == 2 ? "Double-clicked" : clicks == 3 ? "Triple-clicked" : "Clicked")} {mouseButton.ToString().ToLowerInvariant()} at ({x}, {y})", cancellationToken);
    }

    [Description("Moves the mouse pointer without clicking, for example to reveal a tooltip or menu.")]
    private async Task<string> MoveMouse(int x, int y, CancellationToken cancellationToken = default)
    {
        if (!Begin(out var stop)) return stop;
        if (!TryMap(x, y, out var point, out var error)) return Refuse("move_mouse", error);

        _log.LogInformation("Move the mouse to ({X}, {Y})", x, y);
        computer.MoveMouse(point);
        return await End($"Moved the mouse to ({x}, {y})", cancellationToken);
    }

    [Description("Presses the left button at one point, moves to another and releases it.")]
    private async Task<string> Drag(int fromX, int fromY, int toX, int toY, CancellationToken cancellationToken = default)
    {
        if (!Begin(out var stop)) return stop;
        if (!TryMap(fromX, fromY, out var from, out var error) || !TryMap(toX, toY, out var to, out error)) return Refuse("drag", error);
        if ((guard?.CheckPoint(from) ?? guard?.CheckPoint(to)) is { } outside) return Refuse("drag", outside);
        if (Repeats(new ActionKey("drag", $"{toX / ActionKey.SamePlace},{toY / ActionKey.SamePlace}", fromX, fromY)) is { } again) return Refuse("drag", again);

        _log.LogInformation("Drag from ({FromX}, {FromY}) to ({ToX}, {ToY})", fromX, fromY, toX, toY);
        computer.Drag(from, to);
        return await End($"Dragged from ({fromX}, {fromY}) to ({toX}, {toY})", cancellationToken);
    }

    [Description("Scrolls with the mouse wheel over a point.")]
    private async Task<string> Scroll(
        int x, int y,
        [Description("up, down, left or right.")] string direction,
        [Description("Number of wheel notches, 1 to 20. Default 3.")] int amount = 3,
        CancellationToken cancellationToken = default)
    {
        if (!Begin(out var stop)) return stop;
        if (!TryMap(x, y, out var point, out var error)) return Refuse("scroll", error);

        amount = Math.Clamp(amount, 1, 20);
        var (vertical, horizontal) = direction.Trim().ToLowerInvariant() switch
        {
            "up" => (amount, 0),
            "down" => (-amount, 0),
            "left" => (0, -amount),
            "right" => (0, amount),
            _ => (0, 0),
        };
        if (vertical == 0 && horizontal == 0) return Refuse("scroll", $"Unknown direction '{direction}'. Use up, down, left or right.");
        if (guard?.CheckPoint(point) is { } outside) return Refuse("scroll", outside);
        if (Repeats(new ActionKey("scroll", $"{direction.Trim().ToLowerInvariant()}|{amount}", x, y)) is { } again) return Refuse("scroll", again);

        _log.LogInformation("Scroll {Direction} {Amount} at ({X}, {Y})", direction, amount, x, y);
        computer.Scroll(point, vertical, horizontal);
        return await End($"Scrolled {direction} {amount} at ({x}, {y})", cancellationToken);
    }

    [Description("Types text into the focused control. If x and y are given, clicks there first to focus the field. " +
                 "Typing adds to what the field already holds. Set clearFirst to replace the field's current content (Ctrl+A, " +
                 "then type), for example to correct a value: typing it again would add a second copy.")]
    private async Task<string> TypeText(
        [Description("The exact text to type.")] string text,
        [Description("Optional X of the field to click first.")] int? x = null,
        [Description("Optional Y of the field to click first.")] int? y = null,
        [Description("Select all existing text in the field before typing.")] bool clearFirst = false,
        CancellationToken cancellationToken = default)
    {
        if (!Begin(out var stop)) return stop;
        if (Repeats(new ActionKey("type_text", $"{clearFirst}|{text}", x, y)) is { } again) return Refuse("type_text", again);

        LogData.Add(text);
        _log.LogInformation("Type {Text}{Where}{Clear}", Sensitive.Data(text),
            x is not null && y is not null ? $" at ({x}, {y})" : "", clearFirst ? ", replacing the field's content" : "");

        if (x is not null && y is not null)
        {
            if (!TryMap(x.Value, y.Value, out var point, out var error)) return Refuse("type_text", error);
            if (guard?.CheckPoint(point) is { } outside) return Refuse("type_text", outside);
            computer.Click(point, MouseButton.Left, 1);
            await Task.Delay(150, cancellationToken);
        }

        if (guard?.CheckForeground() is { } elsewhere) return Refuse("type_text", elsewhere);

        text ??= "";
        var field = ReadTypingField(x, y);
        // A click meant for a field that landed on the page around it: typing would go nowhere. The same call again
        // types to the page as asked (a game or a keyboard shortcut on a page takes keys that way).
        if (field is { OnPage: true } && x is not null && y is not null)
        {
            var call = $"page\n{x},{y}\n{text}";
            if (_refusedTyping != call)
            {
                _refusedTyping = call;
                return Refuse("type_text", "Nothing was typed: " + MissedField(x.Value, y.Value) +
                                           " To type to the page itself (a game or a keyboard shortcut), call type_text again exactly the same.");
            }
            _refusedTyping = null;
        }
        // A web address typed where another one stands (a browser's address bar) replaces it: nobody means to add to it.
        else
        {
            clearFirst = clearFirst || field?.Value is { } held && IsAddressOverAddress(held.Trim(), text.Trim());
            if (TypingProblem(field, text, clearFirst) is { } problem) return Refuse("type_text", problem);
        }

        // Ctrl+A on a page selects the whole page, not a field's text.
        if (clearFirst && field is not { OnPage: true })
        {
            computer.PressKeys(PlatformText.SelectAll(options.Platform));
            await Task.Delay(50, cancellationToken);
        }

        computer.TypeText(text, options.TypingDelay, cancellationToken);
        RememberTyping(field, text, clearFirst);
        var replaced = clearFirst || field?.Value is { Length: 0 };
        var check = await ReadBack(field, text, replaced, field?.Key ?? $"typed|{++_unnamedEntries}", cancellationToken);
        var where = x is not null && y is not null ? $" at ({x}, {y})" : "";
        return await End($"Typed \"{Abbreviate(text)}\"{where}", cancellationToken, note: check);
    }

    /// <summary>
    /// Both are web addresses, at least one with its scheme (browsers leave "https://" out of what they show): the field is
    /// a browser's address bar, or one that holds an address all the same. Names of files are not taken for addresses.
    /// </summary>
    internal static bool IsAddressOverAddress(string held, string typed) =>
        (WebPage.IsAddress(held) || WebPage.IsAddress(typed)) && IsAddress(held) && IsAddress(typed);

    private static bool IsAddress(string text) =>
        WebPage.IsAddress(text) ||
        text.IndexOfAny([' ', '\n', '\\', '@']) < 0 && text.Contains('.') && Uri.TryCreate("https://" + text, UriKind.Absolute, out var uri) &&
        uri.Host.Contains('.');

    // ---- reading back what was typed ---------------------------------------------------------------
    //
    // Typing quickly can lose characters in a busy application, and applications reformat or complete what is typed.
    // Where FlowDesk can read the field, it reads it again after typing: a value that lost characters is typed again,
    // slowly; one that differs otherwise is pointed out to the model. Every entry is remembered with how it was
    // checked, so a task whose entries all read back right and whose saving the model has seen needs no final check.

    internal enum EntryCheck { Verified, Differs, Unverified }

    private readonly Dictionary<string, EntryCheck> _entries = new(StringComparer.Ordinal);
    private bool _enteredSinceProof;
    private int _unnamedEntries;
    private static readonly TimeSpan ReadBackDelay = TimeSpan.FromMilliseconds(60);

    /// <summary>The entries FlowDesk made in this task, by field, and how each read back.</summary>
    internal IReadOnlyDictionary<string, EntryCheck> Entries => _entries;

    /// <summary>
    /// The model has noted the work saved since FlowDesk last entered anything, and every entry read back as typed:
    /// the final check of the screen would only repeat what is already known.
    /// </summary>
    public bool Proven => _proofs.Count > 0 && !_enteredSinceProof && _entries.Count > 0 && _entries.Values.All(c => c == EntryCheck.Verified);

    private void RecordEntry(string key, EntryCheck check)
    {
        _entries[key] = check;
        _enteredSinceProof = true;
    }

    /// <summary>Reads the field typed into again; returns what the model is told about it (may be empty).</summary>
    private async Task<string> ReadBack(TypingField? before, string text, bool replaced, string key, CancellationToken cancellationToken)
    {
        // Only a field read before typing can be read back: its value was known, and it can be told from others.
        if (focus is null || before?.Value is null)
        {
            RecordEntry(key, EntryCheck.Unverified);
            return "";
        }

        var expected = text.ReplaceLineEndings("\n");
        await Task.Delay(ReadBackDelay, cancellationToken);
        var after = ReadTypingField(null, null);
        if (after?.Value is null || after.Key != before.Key)
        {
            RecordEntry(key, EntryCheck.Unverified);
            return "";
        }
        if (Holds(after.Value, expected, replaced))
        {
            RecordEntry(key, EntryCheck.Verified);
            return $" It reads back \"{Abbreviate(after.Value)}\".";
        }

        // Characters lost on the way: type the value again, slowly. Only where the field holds nothing else, and never
        // with a tab or line break, which would move on or submit the form.
        if (replaced && Lost(after.Value, expected) && expected.IndexOfAny(['\n', '\t']) < 0)
        {
            _log.LogInformation("The field read back {Read} after typing, with characters missing; typing it again slowly",
                Sensitive.Data(after.Value));
            computer.PressKeys(PlatformText.SelectAll(options.Platform));
            await Task.Delay(50, cancellationToken);
            computer.TypeText(text, options.SlowTypingDelay, cancellationToken);
            await Task.Delay(ReadBackDelay, cancellationToken);
            var again = ReadTypingField(null, null);
            if (again?.Value is not null && again.Key == before.Key && Holds(again.Value, expected, replaced))
            {
                RecordEntry(key, EntryCheck.Verified);
                return $" Some characters were lost the first time, so FlowDesk typed it again more slowly; it reads back \"{Abbreviate(again.Value)}\".";
            }
            if (again?.Value is not null) after = again;
        }

        RecordEntry(key, EntryCheck.Differs);
        _log.LogInformation("The field read back {Read} after typing, not what was typed", Sensitive.Data(after.Value));
        return $" ⚠ The field now reads \"{Abbreviate(after.Value, 120)}\", not what was typed: the application may have reformatted or " +
               "completed it, or lost characters. Check it on the screenshot, and if it is wrong, replace it (type_text with clearFirst=true).";
    }

    /// <summary>The field holds the text: exactly, when it replaced what was there; somewhere in it, when it was added.</summary>
    internal static bool Holds(string value, string text, bool replaced)
    {
        var v = value.ReplaceLineEndings("\n");
        return replaced ? v == text || v.TrimEnd() == text.TrimEnd() : v.Contains(text, StringComparison.Ordinal);
    }

    /// <summary>The field holds the text with characters missing, and nothing else.</summary>
    internal static bool Lost(string value, string text)
    {
        if (value.Length >= text.Length) return false;
        var at = 0;
        foreach (var c in text)
            if (at < value.Length && value[at] == c) at++;
        return at == value.Length;
    }

    // ---- typing twice, and typing into someone else's text --------------------------------------
    //
    // Typing adds to what a field holds. Two mistakes follow from that, and the model makes both: it types a value
    // again to correct it (the field then holds it twice), and it types into a document that was already open or
    // that the application reopened (someone's work). Before typing, FlowDesk reads the field it is about to type
    // into and refuses, once, typing that would do either; the model is told how to do it right. Repeating the same
    // call goes ahead, for when the task really means it. Spreadsheet cells are left to type_rows' own checks:
    // typing into a cell replaces it.

    /// <summary>The field FlowDesk is about to type into: who it is (to tell fields apart) and what it holds.</summary>
    /// <param name="OnPage">The focus is a web page itself, not a field in it.</param>
    private sealed record TypingField(string Key, string? Value, bool OnPage = false);

    private sealed class FieldHistory
    {
        public required string Before { get; init; }  // what it held when FlowDesk first typed into it in this task
        public HashSet<string> Typed { get; } = new(StringComparer.Ordinal);
    }

    private readonly Dictionary<string, FieldHistory> _fields = new(StringComparer.Ordinal);
    private readonly List<string> _typedAnywhere = [];
    private string? _refusedTyping;

    private string NewDocument => PlatformText.For(options.Platform, "(File > New or Ctrl+N)");

    /// <summary>A document's whole text, rather than a field's value: it has more than one line, or it is long.</summary>
    private static bool LooksLikeDocument(string value) => value.Contains('\n') || value.Trim().Length > 100;

    private TypingField? ReadTypingField(int? x, int? y)
    {
        FocusedControl? control = null;
        try
        {
            control = focus?.Read(options.FocusReadTimeout);
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "Could not read the field before typing");
        }
        if (control is { IsPassword: true } || control?.Row is not null || control?.Column is not null) return null;
        // A web page has the focus, not a field in it: its "value" is its address, nothing that was typed.
        if (control is { IsWebPage: true } && control.ProcessId != Environment.ProcessId)
            return new TypingField($"{control.ProcessId}|page", null, OnPage: true);
        if (control is not null && control.ProcessId != Environment.ProcessId)
        {
            // Fields of one window differ by name; unnamed ones by where they are.
            var where = control.Name.Length > 0 || control.Bounds is not { } b ? "" : $"@{b.Left},{b.Top},{b.Width},{b.Height}";
            return new TypingField($"{control.ProcessId}|{control.Role}|{control.Name}{where}", control.Value?.ReplaceLineEndings("\n"));
        }
        // Nothing readable: the point clicked is all there is to tell fields apart, and the value is unknown.
        return x is not null && y is not null ? new TypingField($"point|{x},{y}", null) : null;
    }

    /// <summary>Why this typing would go wrong, or null to type. The same call again goes ahead.</summary>
    private string? TypingProblem(TypingField? field, string text, bool clearFirst)
    {
        if (field is null) return null;
        var call = $"{field.Key}\n{clearFirst}\n{text}";
        if (_refusedTyping == call)
        {
            _log.LogInformation("type_text repeated after a refusal; typing as asked");
            _refusedTyping = null;
            return null;
        }

        var problem = clearFirst ? ErasesOthersWork(field) : TypesTwice(field, text) ?? AddsToOthersWork(field);
        _refusedTyping = problem is null ? null : call;
        return problem;
    }

    private string? TypesTwice(TypingField field, string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length < 2) return null;
        var inField = field.Value?.Contains(text.ReplaceLineEndings("\n").Trim(), StringComparison.Ordinal) == true;
        var typedBefore = _fields.TryGetValue(field.Key, out var history) && history.Typed.Contains(text);
        if (!inField && !typedBefore) return null;
        var now = field.Value is { } value ? $" It now reads \"{Abbreviate(value, 120)}\"." : "";
        return $"Nothing was typed: this field already has \"{Abbreviate(text)}\"" +
               (inField ? "" : " (FlowDesk typed it there earlier in this task)") + $".{now} Typing it again would add a " +
               "second copy after what is there. To correct the field, call type_text with clearFirst=true, which replaces " +
               "everything in it, or select only the wrong part first. If you really mean to type it a second time, call " +
               "type_text again with the same text.";
    }

    /// <summary>
    /// Text the field held before FlowDesk first typed into it in this task, or null. A field FlowDesk doesn't
    /// recognise (its name changed, say) holds someone's text only if more is left once FlowDesk's own typing is taken out.
    /// </summary>
    private string? OthersText(TypingField field)
    {
        if (_fields.TryGetValue(field.Key, out var history))
            return history.Before.Trim().Length > 0 ? history.Before : null;
        if (field.Value is not { } value || value.Trim().Length == 0) return null;
        var rest = value;
        foreach (var typed in _typedAnywhere)
        {
            var at = rest.IndexOf(typed, StringComparison.Ordinal);
            if (at >= 0) rest = rest.Remove(at, typed.Length);
        }
        return rest.Trim().Length > 0 ? value : null;
    }

    private string? AddsToOthersWork(TypingField field)
    {
        // Once FlowDesk has typed into the field, it has been through this already.
        if (_fields.ContainsKey(field.Key) || OthersText(field) is not { } before) return null;
        return $"Nothing was typed: this field already holds text FlowDesk did not type: \"{Abbreviate(before, 120)}\". " +
               (LooksLikeDocument(before)
                   ? "It is a document someone wrote, or one the application reopened, so it is someone's work. Start a new " +
                     $"document for this task first {NewDocument}, check on the screenshot that it is empty and in " +
                     "front, and type there. "
                   : "To replace it, call type_text with clearFirst=true. ") +
               "If the task really means to add to this text, call type_text again with the same text.";
    }

    private string? ErasesOthersWork(TypingField field)
    {
        if (OthersText(field) is not { } before || !LooksLikeDocument(before)) return null;
        return $"Nothing was typed: clearFirst would erase this whole document, which FlowDesk did not write: " +
               $"\"{Abbreviate(before, 120)}\". It is someone's work, or a file the application reopened. Start a new " +
               $"document for this task instead {NewDocument}, check on the screenshot that it is empty and in " +
               "front, and type there. If the task really means to replace this text, call type_text again with the same text.";
    }

    private void RememberTyping(TypingField? field, string text, bool clearFirst)
    {
        _typedAnywhere.Add(text.ReplaceLineEndings("\n"));
        if (field is null) return;
        if (!_fields.TryGetValue(field.Key, out var history))
            _fields[field.Key] = history = new FieldHistory { Before = field.Value ?? "" };
        if (clearFirst) history.Typed.Clear();
        history.Typed.Add(text);
    }

    // ---- filling a form in one go ------------------------------------------------------------------

    /// <summary>The most fields fill_form takes in one call.</summary>
    public const int MaxFormFields = 30;

    private const string FillFormDescription =
        "Fills in several fields of a form in one go, in the order given: for each text field, it clicks inside it, replaces what " +
        "it holds (Ctrl+A, then types) and reads it back where FlowDesk can read it. Give every field a value. It stops at a " +
        "field that does not read back as given, skips a field given without a value, and the result says how each field went. " +
        "Use it for the fields of the form you can see, once you know where each field's box is (not its label); buttons are " +
        "done with their own tools.";

    private const string FillFormControls =
        " A field in the control list is given by its number and set directly; others by the x and y of a point inside their box. " +
        "Check boxes, radio buttons and drop-downs given by number can be set in the same call, with checked or option instead of value.";

    /// <summary>One field for fill_form.</summary>
    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    internal sealed class FormField
    {
        [Description("The field's number in the latest control list, when it is listed.")]
        public int? Control { get; init; }

        [Description("X of where to click in the field, in screenshot pixels, when it is not given by number.")]
        public int? X { get; init; }

        [Description("Y of where to click in the field, in screenshot pixels, when it is not given by number.")]
        public int? Y { get; init; }

        [Description("The exact value to enter in a text field.")]
        public string? Value { get; init; }

        [Description("For a check box or radio button given by its number: true to tick it, false to clear it.")]
        public bool? Checked { get; init; }

        [Description("For a drop-down given by its number: the entry to choose, as it reads.")]
        public string? Option { get; init; }
    }

    /// <summary>What fill_form does with one field.</summary>
    private enum FieldWork { Text, Check, Choose }

    private async Task<string> FillForm(
        [Description("The fields, in the order to fill them.")] FormField[] fields,
        CancellationToken cancellationToken = default)
    {
        if (!Begin(out var stop)) return stop;
        if (fields is null || fields.Length == 0)
            return Refuse("fill_form", "Give at least one field. Nothing was filled.");
        if (fields.Length > MaxFormFields)
            return Refuse("fill_form", $"That is more than {MaxFormFields} fields: split it into several calls. Nothing was filled.");

        // Where each field is, is checked before any is filled, so a call with a wrong place changes nothing. A field the
        // call gives no value for is skipped and reported, and the others are filled: one slip does not undo the whole call.
        var targets = new List<(int Number, FormField Field, FieldWork Work, UiControl? Control, ScreenPoint Point)>();
        var skipped = new List<string>();
        for (var i = 0; i < fields.Length; i++)
        {
            var field = fields[i];
            if (field is null)
            {
                skipped.Add($"{i + 1}. Skipped: the field is empty in the call.");
                continue;
            }
            var where = field.Control is { } n ? $"[{n}]" : field.X is not null && field.Y is not null ? $"({field.X}, {field.Y})" : $"field {i + 1}";
            FieldWork work;
            if (field.Value is not null)
            {
                if (field.Value.IndexOfAny(['\t', '\r', '\n']) >= 0)
                {
                    skipped.Add($"{i + 1}. Skipped {where}: its value contains a tab or a line break, which would move on or submit the " +
                                "form. Type it with type_text instead.");
                    continue;
                }
                work = FieldWork.Text;
            }
            else if (field.Checked is not null || field.Option is not null)
            {
                if (field.Control is null)
                {
                    skipped.Add($"{i + 1}. Skipped {where}: checked and option work for a field given by its number in the control " +
                                "list. Click a check box or radio button instead, or open the drop-down and click the entry.");
                    continue;
                }
                work = field.Checked is not null ? FieldWork.Check : FieldWork.Choose;
            }
            else
            {
                skipped.Add($"{i + 1}. Skipped {where}: the call gave it no value. Give it a \"value\" (text), or for a check box " +
                            "\"checked\", or for a drop-down \"option\"; leave out fields that should stay as they are.");
                continue;
            }

            if (field.Control is { } id)
            {
                if (ui is null)
                    return Refuse("fill_form", "There is no control list here: give each field by the x and y of a point inside its box. Nothing was filled.");
                if (!TryControl(id, out var control, out var error)) return Refuse("fill_form", $"Field {i + 1}: {error} Nothing was filled.");
                targets.Add((i + 1, field, work, control, default));
            }
            else if (field.X is { } x && field.Y is { } y)
            {
                if (!TryMap(x, y, out var point, out var error)) return Refuse("fill_form", $"Field {i + 1}: {error}");
                if (guard?.CheckPoint(point) is { } outside) return Refuse("fill_form", $"Field {i + 1}: {outside}");
                targets.Add((i + 1, field, work, null, point));
            }
            else
            {
                return Refuse("fill_form", $"Field {i + 1} needs either its number in the control list or the x and y of a point inside its box. Nothing was filled.");
            }
        }
        if (targets.Count == 0)
            return Refuse("fill_form", "Nothing was filled:\n" + string.Join("\n", skipped));
        if (guard?.CheckForeground() is { } elsewhere) return Refuse("fill_form", elsewhere);
        var key = string.Join("\n", targets.Select(t => $"{t.Field.Control}|{t.Field.X},{t.Field.Y}|{t.Field.Value}|{t.Field.Checked}|{t.Field.Option}"));
        if (Repeats(new ActionKey("fill_form", key)) is { } again) return Refuse("fill_form", again);

        foreach (var (_, field, _, _, _) in targets)
        {
            if (field.Value is { } v) LogData.Add(v);
            if (field.Option is { } o) LogData.Add(o);
        }
        _log.LogInformation("Fill {Count} fields{Skipped}", targets.Count, skipped.Count > 0 ? $", {skipped.Count} skipped" : "");

        var lines = new List<string>();
        string? stopped = null;
        var filled = 0;
        for (var i = 0; i < targets.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (i > 0)
            {
                if (UserTookOver())
                {
                    EndTurn();
                    return $"Stopped after {i} of {targets.Count} fields: the user took control of the computer.";
                }
                if (guard?.CheckForeground() is { } moved)
                {
                    stopped = moved;
                    break;
                }
            }

            var (number, field, work, control, point) = targets[i];
            var (line, ok) = work switch
            {
                FieldWork.Check => SetCheckBox(control!, field.Checked!.Value),
                FieldWork.Choose => ChooseOption(control!, field.Option!),
                _ => control is not null
                    ? await FillControl(control, field.Value!, cancellationToken)
                    : await FillAt(field.X!.Value, field.Y!.Value, point, field.Value!, cancellationToken),
            };
            // FlowDesk moved the pointer itself: only a move after this counts as the person taking over.
            RememberCursor();
            lines.Add($"{number}. {line}");
            if (line.StartsWith("Not filled", StringComparison.Ordinal))
            {
                stopped = "FlowDesk stopped at that field. Look at the screenshot, deal with it, and call fill_form again with the fields not filled yet.";
                break;
            }
            // A check box or drop-down that could not be set does not stop the form, but is not counted as filled.
            if (!line.StartsWith("Not set", StringComparison.Ordinal)) filled++;
            if (!ok)
            {
                stopped = "FlowDesk stopped after that field because it did not read back as given. Check it on the screenshot, " +
                          "correct it if it is wrong, and call fill_form again with the fields not filled yet.";
                break;
            }
        }

        if (stopped is not null)
        {
            _log.LogInformation("fill_form stopped after {Filled} of {Fields} fields", filled, targets.Count);
            report(ProgressKind.Warning, stopped);
        }
        var note = "\n" + string.Join("\n", lines.Concat(skipped)) + (stopped is null ? "" : "\n" + stopped);
        return await End($"Filled {filled} of {targets.Count} field{(targets.Count == 1 ? "" : "s")}", cancellationToken, note: note);
    }

    /// <summary>Fills a field from the control list; says how it went, and whether to go on.</summary>
    private async Task<(string Line, bool Ok)> FillControl(UiControl target, string value, CancellationToken cancellationToken)
    {
        var label = $"[{target.Id}] {Label(target)}";
        var result = ui!.SetValue(target.Id, value);
        string check;
        if (result.Unsupported)
        {
            if (await PutFocusIn(target, cancellationToken) is { } problem) return ($"Not filled {label}: {problem}", false);
            computer.PressKeys(PlatformText.SelectAll(options.Platform));
            await Task.Delay(50, cancellationToken);
            var before = ReadTypingField(null, null);
            computer.TypeText(value, options.TypingDelay, cancellationToken);
            check = await ReadBack(before is null ? null : before with { Value = "" }, value, true, EntryKey(target), cancellationToken);
        }
        else if (!result.Success)
        {
            return ($"Not filled {label}: {result.Message}", false);
        }
        else
        {
            check = SetCheck(target, value, result);
        }
        return ($"{label} = \"{Abbreviate(value)}\".{check}", _entries.GetValueOrDefault(EntryKey(target)) != EntryCheck.Differs);
    }

    /// <summary>
    /// Puts the keyboard focus in a field from the control list before typing into it. First without the mouse, through
    /// the accessibility interface: a click at the field's centre can land on whatever covers it (a bar that stays on
    /// top of a scrolled page, a banner) and follow a link there, and cannot reach a field at the window's edge. A click
    /// is the fallback, for controls that cannot take the focus that way. Either way, the focus is then read back, and
    /// nothing is typed when it is plainly somewhere else. Returns why not, or null when the field is ready.
    /// </summary>
    private async Task<string?> PutFocusIn(UiControl target, CancellationToken cancellationToken)
    {
        var focused = ui!.Focus(target.Id);
        var clicked = false;
        if (focused.Success)
        {
            _log.LogInformation("Control [{Control}] has the focus; typing without a click", target.Id);
            await Task.Delay(100, cancellationToken);
        }
        else
        {
            if (FallbackPoint(target, out var refusal) is not { } point) return refusal;
            computer.Click(point, MouseButton.Left, 1);
            clicked = true;
            await Task.Delay(150, cancellationToken);
        }

        FocusedControl? now = null;
        try { now = focus?.Read(options.FocusReadTimeout); }
        catch (Exception ex) { _log.LogDebug(ex, "Could not read the focus before typing"); }
        if (now is null) return null;  // Nothing to tell from: type as before.
        if (now.IsWebPage)
            return "the keyboard focus is on the page, not in the field (something may cover the field), so nothing was typed. " +
                   "Close or scroll away what covers it, or scroll the field into the middle of the window, and try again.";
        if (target.IsPassword && !now.IsPassword)
            return "the keyboard focus is not in a password field, so the password was not typed anywhere. Scroll the field " +
                   "into the middle of the window and try again.";
        if (clicked && now.Bounds is { IsEmpty: false } box && !MostlyIn(box, target.Bounds))
            return "the click did not reach the field: the keyboard focus is in another control (something may cover the " +
                   "field), so nothing was typed. Scroll the field into the middle of the window and try again.";
        return null;
    }

    /// <summary>
    /// Whether at least half of the focused control's box is inside the field's box (with a few pixels to spare for
    /// borders): the field itself, or a part of it, has the focus. A bar or link over the field, or another field, does not.
    /// </summary>
    private static bool MostlyIn(ScreenRect focused, ScreenRect field, int slack = 4)
    {
        if (field.IsEmpty) return true;  // Nothing to compare with.
        long width = Math.Min(focused.Left + focused.Width, field.Left + field.Width + slack) - Math.Max(focused.Left, field.Left - slack);
        long height = Math.Min(focused.Top + focused.Height, field.Top + field.Height + slack) - Math.Max(focused.Top, field.Top - slack);
        return width > 0 && height > 0 && 2 * width * height >= (long)focused.Width * focused.Height;
    }

    /// <summary>Ticks or clears a check box or radio button from the control list, for fill_form; a failure does not stop the form.</summary>
    private (string Line, bool Ok) SetCheckBox(UiControl target, bool on)
    {
        var result = ui!.SetChecked(target.Id, on);
        return result.Success
            ? (result.Message + ".", true)
            : ($"Not set [{target.Id}] {Label(target)}: {result.Message}" + (result.Unsupported ? " Click it instead." : ""), true);
    }

    /// <summary>Chooses a drop-down entry from the control list, for fill_form; a failure does not stop the form.</summary>
    private (string Line, bool Ok) ChooseOption(UiControl target, string option)
    {
        var result = ui!.SelectOption(target.Id, option);
        return result.Success
            ? (result.Message + ".", true)
            : ($"Not set [{target.Id}] {Label(target)}: {result.Message}" + (result.Unsupported ? " Open it and click the entry instead." : ""), true);
    }

    /// <summary>A click meant for a text field landed on the page around it.</summary>
    private static string MissedField(int x, int y) =>
        $"the click at ({x}, {y}) did not put the cursor in a text field: the keyboard focus is on the page itself (a label, " +
        "text or the background), so nothing was typed. Click inside the field's box, which is usually right of or below its " +
        "label, or give the field by its number in the control list.";

    /// <summary>Clicks a field, replaces what it holds, and reads it back; says how it went, and whether to go on.</summary>
    private async Task<(string Line, bool Ok)> FillAt(int x, int y, ScreenPoint point, string value, CancellationToken cancellationToken)
    {
        computer.Click(point, MouseButton.Left, 1);
        await Task.Delay(150, cancellationToken);
        var field = ReadTypingField(x, y);
        if (field is { OnPage: true }) return ($"Not filled at ({x}, {y}): {MissedField(x, y)}", false);
        // Replacing a field's value is the point; erasing a whole document someone wrote is not.
        if (field is not null && ErasesOthersWork(field) is { } problem) return ($"Not filled at ({x}, {y}): {problem}", false);
        computer.PressKeys(PlatformText.SelectAll(options.Platform));
        await Task.Delay(50, cancellationToken);
        computer.TypeText(value, options.TypingDelay, cancellationToken);
        RememberTyping(field, value, clearFirst: true);
        var key = field?.Key ?? $"point|{x},{y}";
        var check = await ReadBack(field, value, replaced: true, key, cancellationToken);
        return ($"({x}, {y}) = \"{Abbreviate(value)}\".{check}", _entries.GetValueOrDefault(key) != EntryCheck.Differs);
    }

    /// <summary>The most rows and cells type_rows takes in one call.</summary>
    public const int MaxRows = 50, MaxCells = 500;

    [Description("Types a block of values into a spreadsheet or grid, starting at the current cell: the cells of each row with Tab " +
                 "between them and Enter after the row, which in spreadsheets moves to the first cell of the next row. Use it only " +
                 "after checking that the current cell is the block's top-left cell. Values are typed exactly as given, so start a " +
                 "value with an apostrophe where the spreadsheet would change it. When FlowDesk can read the current cell, it checks " +
                 "after each row that the next one starts in the right place, and stops if not; otherwise it types the first row " +
                 "only, and you check the screenshot and call it again with the rest.")]
    private async Task<string> TypeRows(
        [Description("The rows, top to bottom; each row is a list of its cell values, left to right. An empty value leaves that cell as it is.")]
        string[][] rows,
        CancellationToken cancellationToken = default)
    {
        if (!Begin(out var stop)) return stop;
        if (rows is null || rows.Length == 0 || rows.Any(r => r is null || r.Length == 0))
            return Refuse("type_rows", "Give at least one row, and at least one value in each row. Nothing was typed.");
        if (rows.Length > MaxRows || rows.Sum(r => r.Length) > MaxCells)
            return Refuse("type_rows", $"That is more than {MaxRows} rows or {MaxCells} cells: split it into several calls. Nothing was typed.");
        if (rows.SelectMany(r => r).Any(v => v is not null && v.IndexOfAny(['\t', '\r', '\n']) >= 0))
            return Refuse("type_rows", "A value contains a tab or a line break, which would move to another cell. Type that cell with " +
                                       "type_text instead. Nothing was typed.");
        if (guard?.CheckForeground() is { } elsewhere) return Refuse("type_rows", elsewhere);
        if (Repeats(new ActionKey("type_rows", string.Join("\n", rows.Select(r => string.Join("\t", r))))) is { } again) return Refuse("type_rows", again);

        foreach (var value in rows.SelectMany(r => r)) LogData.Add(value ?? "");
        _log.LogInformation("Type {Rows} rows, {Cells} cells", rows.Length, rows.Sum(r => r.Length));

        var start = ReadCell();
        var typed = 0;
        string? stopped = null;
        for (var i = 0; i < rows.Length; i++)
        {
            if (i > 0)
            {
                // Each row after the first starts where the spreadsheet put the cursor: check it is the right cell.
                if (start is null)
                {
                    stopped = "FlowDesk cannot read the current cell here, so it typed the first row only. Check on the screenshot " +
                              "that the cursor is at the start of the next row, then call type_rows again with the rest.";
                    break;
                }
                var expected = (Row: start.Value.Row + i, start.Value.Column);
                var at = await WaitForCell(expected.Row, cancellationToken);
                if (at != expected)
                {
                    stopped = $"After row {i} the cursor went to {Describe(at)}, not to row {expected.Row + 1}, column " +
                              $"{expected.Column + 1}, where row {i + 1} starts. Check the screenshot, go to the right cell, and call " +
                              "type_rows again with the rows not typed yet.";
                    break;
                }
                if (UserTookOver())
                {
                    EndTurn();
                    return $"Stopped after {i} of {rows.Length} rows: the user took control of the computer.";
                }
                if (guard?.CheckForeground() is { } moved)
                {
                    stopped = moved;
                    break;
                }
            }

            var row = rows[i];
            for (var j = 0; j < row.Length; j++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!string.IsNullOrEmpty(row[j])) computer.TypeText(row[j], options.TypingDelay, cancellationToken);
                computer.PressKeys(j < row.Length - 1 ? [VirtualKey.Tab] : [VirtualKey.Enter]);
                await Task.Delay(30, cancellationToken);
            }
            typed++;
        }

        if (typed > 0) RecordEntry($"rows|{++_unnamedEntries}", EntryCheck.Unverified);
        if (stopped is not null)
        {
            _log.LogInformation("type_rows stopped after {Typed} of {Rows} rows", typed, rows.Length);
            report(ProgressKind.Warning, stopped);
        }
        var done = $"Typed {typed} of {rows.Length} row{(rows.Length == 1 ? "" : "s")} ({rows.Take(typed).Sum(r => r.Length)} cells)";
        return await End(stopped is null ? done : $"{done}. {stopped.TrimEnd('.')}", cancellationToken);
    }

    /// <summary>The current cell's row and column (from 0), when the focus reader can tell; else null.</summary>
    private (int Row, int Column)? ReadCell()
    {
        try
        {
            return focus?.Read(options.FocusReadTimeout) is { Row: { } row, Column: { } column } ? (row, column) : null;
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "Could not read the current cell");
            return null;
        }
    }

    /// <summary>The current cell once it is on the given row, or wherever it is after a moment (the application may be slow to move).</summary>
    private async Task<(int Row, int Column)?> WaitForCell(int row, CancellationToken cancellationToken)
    {
        (int Row, int Column)? at = null;
        for (var attempt = 0; attempt < 10; attempt++)
        {
            await Task.Delay(attempt == 0 ? 50 : 150, cancellationToken);
            at = ReadCell();
            if (at?.Row == row) return at;
        }
        return at;
    }

    private static string Describe((int Row, int Column)? cell) =>
        cell is { } c ? $"row {c.Row + 1}, column {c.Column + 1}" : "a place FlowDesk cannot read (not a cell)";

    /// <summary>The most keys one sequence presses.</summary>
    public const int MaxSequence = 20;

    [Description("Presses a key or key chord, for example \"enter\", \"tab\", \"shift+tab\", \"ctrl+s\", \"alt+f4\", \"f2\", \"down\". " +
                 "Use repeat to press it several times, for example tab 3 times. To press several different keys in a row (moves in " +
                 "a game or a list, for example \"up left left down\"), give them in sequence instead: FlowDesk presses them one " +
                 "by one, lets the screen react after each, and stops early if a key changes nothing.")]
    private async Task<string> PressKeys(
        [Description("Key names joined with '+'. Leave empty when you give a sequence.")] string keys = "",
        [Description("How many times to press it, 1 to 30. Default 1.")] int repeat = 1,
        [Description("Several keys or chords to press one after another, separated by spaces, for example \"up left left down\" " +
                     "or \"tab tab enter\". At most 20.")] string sequence = "",
        CancellationToken cancellationToken = default)
    {
        if (!Begin(out var stop)) return stop;
        var names = string.IsNullOrWhiteSpace(sequence)
            ? string.IsNullOrWhiteSpace(keys) ? [] : [keys.Trim()]
            : sequence.Split([' ', ','], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (names.Length == 0) return Refuse("press_keys", "Give the keys to press (keys) or several in a row (sequence). Nothing was pressed.");
        if (names.Length > MaxSequence) return Refuse("press_keys", $"A sequence can have at most {MaxSequence} keys. Nothing was pressed.");

        var chords = new List<IReadOnlyList<VirtualKey>>();
        foreach (var name in names)
        {
            if (!KeyChordParser.TryParse(name, out var chord, out var error)) return Refuse("press_keys", $"{error} Nothing was pressed.");
            if (guard is { Active: true } && SystemShortcut(chord) is { } refused) return Refuse("press_keys", refused);
            chords.Add(chord);
        }
        if (guard?.CheckForeground() is { } elsewhere) return Refuse("press_keys", elsewhere);

        if (chords.Count == 1)
        {
            var chord = chords[0];
            repeat = Math.Clamp(repeat, 1, 30);
            if (Repeats(new ActionKey("press_keys", $"{string.Join("+", chord)}|{repeat}")) is { } again) return Refuse("press_keys", again);
            _log.LogInformation("Press {Keys} x{Repeat}", string.Join("+", chord), repeat);
            for (var i = 0; i < repeat; i++)
            {
                computer.PressKeys(chord);
                if (repeat > 1) await Task.Delay(60, cancellationToken);
            }
            return await End($"Pressed {names[0]}{(repeat > 1 ? $" x{repeat}" : "")}", cancellationToken);
        }

        var all = string.Join(" ", chords.Select(c => string.Join("+", c)));
        if (Repeats(new ActionKey("press_keys", all)) is { } same) return Refuse("press_keys", same);
        _log.LogInformation("Press the sequence {Keys}", all);
        var before = ScreenFingerprint.Of(computer.CaptureScreen());
        var pressed = 0;
        string? noChange = null;
        foreach (var (chord, name) in chords.Zip(names))
        {
            computer.PressKeys(chord);
            pressed++;
            await SettleAsync(cancellationToken);
            var now = ScreenFingerprint.Of(computer.CaptureScreen());
            if (now.LooksLike(before))
            {
                noChange = name;
                break;
            }
            before = now;
        }
        var done = string.Join(" ", names.Take(pressed));
        var note = noChange is null
            ? ""
            : pressed == 1
                ? $" The screen did not change after {noChange}, so the other keys were not pressed: the window may not have the " +
                  "keyboard focus (click inside it once first), or that key does nothing here."
                : $" The screen did not change after {noChange}, so the {names.Length - pressed} key(s) after it were not pressed.";
        if (noChange is not null) _log.LogInformation("The screen did not change after {Key}; pressed {Pressed} of {Count}", noChange, pressed, names.Length);
        return await End($"Pressed {done}{(pressed < names.Length ? $" ({pressed} of {names.Length})" : "")}", cancellationToken, note: note);
    }

    [Description("Waits for the application to finish loading or saving, then takes a new screenshot.")]
    private async Task<string> Wait(
        [Description("Seconds to wait, 1 to 30.")] int seconds = 2,
        CancellationToken cancellationToken = default)
    {
        if (!Begin(out var stop)) return stop;
        seconds = Math.Clamp(seconds, 1, 30);
        _log.LogInformation("Wait {Seconds}s", seconds);
        await Task.Delay(TimeSpan.FromSeconds(seconds), cancellationToken);
        return await End($"Waited {seconds}s", cancellationToken, countsAsAction: false);
    }

    /// <summary>The smallest area zoom accepts, in screenshot pixels: smaller ones show too little to read.</summary>
    public const int MinZoomSize = 8;

    /// <summary>A close-up is enlarged at most this much, and to no more than about the size of a screenshot.</summary>
    public const double MaxZoomFactor = 4;

    [Description("Shows a close-up of part of the screen at full resolution, enlarged, with the next screenshot. Use it when " +
                 "text, digits, a cell address or a small control are too small to read for sure in the screenshot. Give the " +
                 "area in screenshot pixels. It does not act on the computer.")]
    private async Task<string> Zoom(
        [Description("X of the area's top-left corner, in screenshot pixels.")] int x,
        [Description("Y of the area's top-left corner, in screenshot pixels.")] int y,
        [Description("Width of the area in screenshot pixels, at least 8. A small area gives the sharpest close-up.")] int width,
        [Description("Height of the area in screenshot pixels, at least 8.")] int height,
        CancellationToken cancellationToken = default)
    {
        if (!Begin(out var stop)) return stop;
        if (width < MinZoomSize || height < MinZoomSize)
            return Refuse("zoom", $"The area is too small: give at least {MinZoomSize}x{MinZoomSize} {scaler.Unit}. Nothing was shown.");
        if (!scaler.IsInScaledBounds(x, y) || scaler.ToPhysical(x, y, width, height) is not { } area)
            return Refuse("zoom", $"({x}, {y}) is outside the screenshot ({scaler.Range}). Nothing was shown.");

        var shot = (captureScreen ?? computer.CaptureScreen)();
        var part = ImageEncoder.Crop(shot, area);
        var factor = Math.Min(MaxZoomFactor, Math.Min(scaler.Image.Width / (double)part.Size.Width, scaler.Image.Height / (double)part.Size.Height));
        factor = Math.Max(factor, 1);
        var size = new ScreenSize(Math.Max(1, (int)Math.Round(part.Size.Width * factor)), Math.Max(1, (int)Math.Round(part.Size.Height * factor)));
        // The area as the model asked for it, clipped to the screenshot, and how much larger it now looks.
        var w = Math.Min(width, scaler.Scaled.Width - x);
        var h = Math.Min(height, scaler.Scaled.Height - y);
        var perAcross = size.Width / (double)w;
        var perDown = size.Height / (double)h;
        var shown = size.Width / (area.Width * (scaler.Image.Width / (double)scaler.Physical.Width));
        // In grid mode the close-up's lines are labelled in screenshot coordinates, so a click can be aimed from it.
        var gridded = Marks == ScreenMarkModes.Grid;
        var step = ScreenMarks.CloseUpStep(Math.Min(perAcross, perDown));
        CloseUp = new CloseUpImage(
            $"Close-up of the area at ({x}, {y}), {w}x{h} {scaler.Unit}, enlarged about {shown:0.#} times. " +
            (gridded
                ? $"FlowDesk drew lines every {step} {scaler.Unit} on it, labelled with their screenshot coordinates along the " +
                  "top and left edges: use them to work out the screenshot coordinates of what you want to click."
                : "Positions in the close-up are not screenshot coordinates: aim clicks with the screenshot."),
            gridded
                ? ImageEncoder.ToPng(part, size, canvas => ScreenMarks.DrawGrid(canvas, size, x, y, perAcross, step, perDown))
                : ImageEncoder.ToPng(part, size));
        _log.LogInformation("Zoom on ({X}, {Y}) {Width}x{Height}", x, y, w, h);
        return await End($"Zoomed in on ({x}, {y}), {w}x{h}", cancellationToken, countsAsAction: false);
    }

    /// <summary>The close-up zoom made, waiting to be shown with the next screenshot.</summary>
    public CloseUpImage? CloseUp { get; private set; }

    /// <summary>The waiting close-up, once: it goes with one screenshot only.</summary>
    public CloseUpImage? TakeCloseUp()
    {
        var closeUp = CloseUp;
        CloseUp = null;
        return closeUp;
    }

    private async Task<string> OpenApplication(
        [Description("The application's name, for example \"Notepad\".")] string name,
        CancellationToken cancellationToken = default)
    {
        if (!Begin(out var stop)) return stop;
        if (Repeats(new ActionKey("open_application", name.Trim().ToLowerInvariant())) is { } again) return Refuse("open_application", again);
        var (ok, message) = await _apps.OpenAsync(name, cancellationToken);
        if (!ok)
        {
            _log.LogWarning("open_application refused: {Message}", message);
            report(ProgressKind.Warning, message);
            return message;
        }
        return await End(message.TrimEnd('.'), cancellationToken);
    }

    private async Task<string> SwitchToApplication(
        [Description("The application's name, for example \"Notepad\".")] string name,
        CancellationToken cancellationToken = default)
    {
        if (!Begin(out var stop)) return stop;
        if (Repeats(new ActionKey("switch_to_application", name.Trim().ToLowerInvariant())) is { } again) return Refuse("switch_to_application", again);
        var (ok, message) = _apps.SwitchTo(name);
        if (!ok) return Refuse("switch_to_application", message);
        return await End(message.TrimEnd('.'), cancellationToken);
    }

    [Description("Asks the person who requested this task, in their chat, and waits for the reply. Use kind \"approval\" " +
                 "for a yes/no decision before an important step (for example before saving or submitting), and kind " +
                 "\"question\" when a value is missing or the screen does not match the instructions. Ask one clear, " +
                 "self-contained question; the person sees your current screen with it.")]
    private async Task<string> AskUser(
        [Description("The question or the step to approve, written for the person, e.g. \"Save customer 'Acme Ltd' with the details shown?\"")] string question,
        [Description("approval or question. Default question.")] string kind = "question",
        CancellationToken cancellationToken = default)
    {
        if (!Begin(out var stop)) return stop;
        if (string.IsNullOrWhiteSpace(question)) return "The question is empty. Nothing was asked.";

        var inputKind = kind?.Trim().ToLowerInvariant() switch
        {
            "approval" or "approve" or "confirm" => UserInputKind.Approval,
            _ => UserInputKind.Question,
        };

        report(ProgressKind.Info, inputKind == UserInputKind.Approval
            ? $"Waiting for approval in the chat: {question.Trim()}"
            : $"Waiting for an answer in the chat: {question.Trim()}");

        UserInputReply reply;
        try
        {
            reply = await ask!(inputKind, question.Trim(), cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // The task is stopping: do not let the model take another turn.
            EndTurn();
            throw;
        }
        catch (TimeoutException ex)
        {
            Outcome = ToolOutcome.Failed;
            OutcomeMessage = ex.Message + " Asked: " + question.Trim();
            EndTurn();
            return "Nobody answered. The task has been stopped.";
        }

        // The person may have used this computer to reply, so the pointer has moved legitimately.
        RememberCursor();
        // The person has had their say: what came before no longer counts towards being stuck.
        Progress.Reset();
        EndTurn();

        var text = string.IsNullOrWhiteSpace(reply.Text) ? null : reply.Text.Trim();
        switch (reply.Kind)
        {
            case UserReplyKind.Approved:
                report(ProgressKind.Info, "Approved in the chat." + (text is null ? "" : $" Note: {text}"));
                return "The user approved." + (text is null ? "" : $" They added: {text}") +
                       " Go ahead. A new screenshot follows; if the user replied on this computer, " + BackToFront;
            case UserReplyKind.Answered:
                report(ProgressKind.Info, $"Answer from the chat: {text ?? "(empty)"}");
                return $"The user answered: {text ?? "(empty answer)"}. A new screenshot follows; if the user replied on this " +
                       "computer, " + BackToFront;
            case UserReplyKind.Rejected:
                report(ProgressKind.Info, "Not approved in the chat." + (text is null ? "" : $" Reason: {text}"));
                return "The user did NOT approve, so do not do that step." + (text is null ? "" : $" They said: {text}.") +
                       " Follow their instructions if they gave any; otherwise undo nothing and call task_failed explaining what is left undone.";
            default:
                Outcome = ToolOutcome.StoppedFromChat;
                OutcomeMessage = "Stopped from the chat." + (text is null ? "" : $" {text}");
                report(ProgressKind.Info, "The question was dismissed in the chat, so the task stops.");
                return "The user dismissed the question and stopped the task. Do not take further actions.";
        }
    }

    private string BackToFront => _apps.CanSwitch && _apps.Catalog.CanOpen
        ? "bring the application back to the front first with switch_to_application."
        : "bring the application back to the front first.";

    // ---- structured control tools (Windows UI Automation) --------------------------------------

    [Description("Enters a value into a field from the control list, replacing what it contains. Prefer this to clicking and typing " +
                 "whenever the field is listed: it does not depend on pixel positions.")]
    private async Task<string> SetField(
        [Description("The field's number in the latest control list.")] int control,
        [Description("The exact text to enter.")] string text,
        [Description(ControlNameHelp)] string? name = null,
        CancellationToken cancellationToken = default)
    {
        if (!Begin(out var stop)) return stop;
        if (!TryControl(ref control, name, out var target, out var error)) return Refuse("set_field", error);
        if (Repeats(ControlKey("set_field", target, text)) is { } again) return Refuse("set_field", again);

        text ??= "";
        LogData.Add(text);
        _log.LogInformation("Set field [{Control}] {Type} to {Text}", control, target.Type, Sensitive.Data(text));
        var result = ui!.SetValue(control, text);
        if (result.Unsupported)
        {
            _log.LogInformation("Control [{Control}] takes no value directly; typing instead", control);
            if (await PutFocusIn(target, cancellationToken) is { } problem) return Refuse("set_field", $"Nothing was typed into [{control}]: {problem}");
            computer.PressKeys(PlatformText.SelectAll(options.Platform));
            await Task.Delay(50, cancellationToken);
            var field = ReadTypingField(null, null);
            computer.TypeText(text, options.TypingDelay, cancellationToken);
            var typedCheck = await ReadBack(field is null ? null : field with { Value = "" }, text, true, EntryKey(target), cancellationToken);
            return await End($"Typed \"{Abbreviate(text)}\" into [{control}] {Label(target)} (it does not take values directly)", cancellationToken,
                note: typedCheck);
        }
        if (!result.Success) return Refuse("set_field", result.Message);
        return await End($"Set [{control}] {Label(target)} to \"{Abbreviate(text)}\"", cancellationToken, note: SetCheck(target, text, result));
    }

    [Description("Presses a button, link, menu item or tab from the control list, selects a list item, or opens a drop-down. " +
                 "Prefer this to clicking whenever the control is listed.")]
    private async Task<string> PressControl(
        [Description("The control's number in the latest control list.")] int control,
        [Description(ControlNameHelp)] string? name = null,
        CancellationToken cancellationToken = default)
    {
        if (!Begin(out var stop)) return stop;
        if (!TryControl(ref control, name, out var target, out var error)) return Refuse("press_control", error);
        if (Repeats(ControlKey("press_control", target, "")) is { } again) return Refuse("press_control", again);

        _log.LogInformation("Press control [{Control}] {Type}", control, target.Type);
        var result = ui!.Press(control);
        if (result.Unsupported) return await ClickInstead("press_control", control, target, cancellationToken);
        if (!result.Success) return Refuse("press_control", result.Message);
        return await End(result.Message, cancellationToken);
    }

    [Description("Checks or unchecks a check box, or selects a radio button, from the control list.")]
    private async Task<string> SetChecked(
        [Description("The control's number in the latest control list.")] int control,
        [Description("true to check it, false to uncheck it.")] bool @checked,
        [Description(ControlNameHelp)] string? name = null,
        CancellationToken cancellationToken = default)
    {
        if (!Begin(out var stop)) return stop;
        if (!TryControl(ref control, name, out var target, out var error)) return Refuse("set_checked", error);
        if (Repeats(ControlKey("set_checked", target, @checked.ToString())) is { } again) return Refuse("set_checked", again);
        if (target.Checked == @checked) return $"[{control}] {Label(target)} is already {(@checked ? "checked" : "unchecked")}. Nothing to do.";

        _log.LogInformation("Set control [{Control}] {Type} to {State}", control, target.Type, @checked ? "checked" : "unchecked");
        var result = ui!.SetChecked(control, @checked);
        if (result.Unsupported) return await ClickInstead("set_checked", control, target, cancellationToken);
        if (!result.Success) return Refuse("set_checked", result.Message);
        return await End(result.Message, cancellationToken);
    }

    [Description("Chooses an entry, by its text, in a drop-down (combo box) or list from the control list.")]
    private async Task<string> SelectOption(
        [Description("The drop-down's or list's number in the latest control list.")] int control,
        [Description("The entry's text as it appears in the list.")] string option,
        [Description(ControlNameHelp)] string? name = null,
        CancellationToken cancellationToken = default)
    {
        if (!Begin(out var stop)) return stop;
        if (!TryControl(ref control, name, out var target, out var error)) return Refuse("select_option", error);
        if (Repeats(ControlKey("select_option", target, option ?? "")) is { } again) return Refuse("select_option", again);

        option ??= "";
        LogData.Add(option);
        _log.LogInformation("Choose {Option} in control [{Control}] {Type}", Sensitive.Data(option), control, target.Type);
        var result = ui!.SelectOption(control, option);
        if (result.Unsupported)
        {
            // Most drop-downs jump to an entry as its text is typed.
            _log.LogInformation("Control [{Control}] does not list its entries; typing the entry instead", control);
            if (!ui!.Focus(control).Success)
            {
                if (FallbackPoint(target, out var refusal) is not { } point) return Refuse("select_option", refusal!);
                computer.Click(point, MouseButton.Left, 1);
            }
            await Task.Delay(200, cancellationToken);
            computer.TypeText(option, options.TypingDelay, cancellationToken);
            computer.PressKeys([VirtualKey.Enter]);
            return await End($"Typed \"{Abbreviate(option)}\" into [{control}] {Label(target)} and pressed Enter (check the result)", cancellationToken);
        }
        if (!result.Success) return Refuse("select_option", result.Message);
        return await End($"Chose \"{Abbreviate(option)}\" in [{control}] {Label(target)}", cancellationToken);
    }

    private async Task<string> ClickInstead(string tool, int control, UiControl target, CancellationToken cancellationToken)
    {
        _log.LogInformation("Control [{Control}] cannot be operated through UI Automation; clicking it instead", control);
        if (FallbackPoint(target, out var refusal) is not { } point) return Refuse(tool, refusal!);
        computer.Click(point, MouseButton.Left, 1);
        return await End($"Clicked [{control}] {Label(target)}", cancellationToken);
    }

    /// <summary>The centre of a control, for the mouse fallback, if the window limit allows it.</summary>
    private ScreenPoint? FallbackPoint(UiControl target, out string? refusal)
    {
        var point = target.Bounds.Center;
        refusal = guard?.CheckPoint(point);
        return refusal is null ? point : null;
    }

    private const string ControlNameHelp =
        "The control's name, as the latest control list shows it. Always give it: numbers change with every list, and " +
        "FlowDesk checks that this is still the control you mean.";

    /// <summary>
    /// The control with this number, when it also has the name the model gave. A model sometimes uses a number from an
    /// earlier list, which now belongs to something else. The name says what it means: the one control of that name is
    /// taken instead, and without one the model is told what the number is now. The same call again is carried out, for
    /// a control the model has its own word for.
    /// </summary>
    private bool TryControl(ref int id, string? name, out UiControl control, out string error)
    {
        var asked = (id, Plain(name));
        var sure = _doubted == asked;
        _doubted = null;
        if (sure || !TryControl(id, out control, out error) || Means(control, name))
            return TryControl(id, out control, out error);

        var named = Controls!.Controls.Where(c => Plain(c.Name) == asked.Item2).ToList();
        if (named.Count == 1)
        {
            _log.LogInformation("Control [{Given}] is not the one named; taking [{Control}], which is", id, named[0].Id);
            id = named[0].Id;
            return TryControl(id, out control, out error);
        }
        _doubted = asked;
        error = $"[{id}] is now {Label(control)}, not \"{Abbreviate(name!.Trim(), 60)}\"" +
                (named.Count == 0 ? ", which is not in the latest list: it may be on another page, or further down. " : $", which {named.Count} controls are called. ") +
                "Nothing was done. Numbers change with every list: use the newest list and the screenshot.";
        return false;
    }

    /// <summary>The number and name of the last call refused because they did not fit together.</summary>
    private (int Id, string Name)? _doubted;

    /// <summary>Whether the name can be meant for this control: the same, or part of it (lists shorten long names).</summary>
    private static bool Means(UiControl control, string? name)
    {
        var (given, held) = (Plain(name), Plain(control.Name));
        return given.Length == 0 || held.Length == 0 || given == Plain(control.Type) || given.Contains(held) || held.Contains(given);
    }

    private static string Plain(string? name) =>
        string.Join(' ', (name ?? "").Split([' ', '\u00a0', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries))
            .Trim('"', '…', '.', ':', '*', ' ').ToLowerInvariant();

    private bool TryControl(int id, out UiControl control, out string error)
    {
        control = null!;
        if (Controls is null)
        {
            error = "No control list is available for this screen. Use the mouse and keyboard tools with the screenshot.";
            return false;
        }
        if (Controls.Find(id) is not { } found)
        {
            error = $"There is no control [{id}] in the latest list. Use a number from the newest list.";
            return false;
        }
        if (guard?.CheckProcess(found.ProcessId) is { } outside)
        {
            error = outside;
            return false;
        }
        control = found;
        error = "";
        return true;
    }

    /// <summary>A control action, recognised by the control rather than its number, which changes with every list.</summary>
    private ActionKey ControlKey(string tool, UiControl target, string detail)
    {
        var center = scaler.ToScaled(target.Bounds.Center);
        return new ActionKey(tool, $"{target.Type}|{target.Name}|{detail}", center.X, center.Y);
    }

    private static string Label(UiControl control) =>
        control.Name.Length > 0 ? $"{control.Type} \"{Abbreviate(control.Name, 40)}\"" : control.Type;

    /// <summary>Tells fields from the control list apart, for the record of entries.</summary>
    private static string EntryKey(UiControl target) =>
        $"control|{target.ProcessId}|{target.Type}|{target.Name}|{target.AutomationId}" +
        (target.Name.Length > 0 || target.AutomationId is { Length: > 0 } ? "" : $"@{target.Bounds.Left},{target.Bounds.Top}");

    /// <summary>How a value set through the control list read back; returns what the model is told about it.</summary>
    private string SetCheck(UiControl target, string text, UiActionResult result)
    {
        var key = EntryKey(target);
        if (target.IsPassword || result.Value is null)
        {
            RecordEntry(key, EntryCheck.Unverified);
            return "";
        }
        if (Holds(result.Value, (text ?? "").ReplaceLineEndings("\n"), replaced: true))
        {
            RecordEntry(key, EntryCheck.Verified);
            return $" It reads back \"{Abbreviate(result.Value)}\".";
        }
        RecordEntry(key, EntryCheck.Differs);
        return $" ⚠ It now reads \"{Abbreviate(result.Value, 120)}\", not what was entered: the application may have reformatted or " +
               "completed it. Check it on the screenshot, and set it again if it is wrong.";
    }

    // ---- planning and finishing ---------------------------------------------------------------

    [Description("Writes or updates your plan: a short numbered list of the steps for this task, marking the ones done. Call it " +
                 "at the start and whenever a step is finished or the plan changes. It is shown to you with every screenshot, so " +
                 "you keep track on long tasks. It does not act on the computer.")]
    private string UpdatePlan([Description("The whole plan, for example \"1. Open the customer form (done)\\n2. Fill in the fields\\n3. Save\".")] string plan)
    {
        if (!Begin(out var stop)) return stop;
        if (string.IsNullOrWhiteSpace(plan)) return "The plan is empty. Nothing was saved.";
        Plan = plan.Trim();
        _log.LogInformation("Plan: {Plan}", Sensitive.Text(Plan));
        report(ProgressKind.Info, "Plan: " + Plan);
        return "Plan saved. Continue with the next action.";
    }

    [Description("Call right after the latest screenshot shows that part of the work is saved (a confirmation message, the saved " +
                 "record with its values, or the new row in a list). FlowDesk keeps that screen as proof for its final check, so the " +
                 "work still counts after you log out, close the application or move to another screen. It does not act on the computer.")]
    private string NoteSaved([Description("What the screen shows is saved, for example \"Customer 'Acme Ltd' saved, confirmation shown\".")] string what)
    {
        if (!Begin(out var stop)) return stop;
        if (string.IsNullOrWhiteSpace(what)) return "Say what the screen shows is saved. Nothing was noted.";
        var shot = (captureScreen ?? computer.CaptureScreen)();
        _proofs.Add(new SavedProof(what.Trim(), ImageEncoder.ToPng(shot, scaler.Image)));
        if (_proofs.Count > MaxProofs) _proofs.RemoveAt(0);
        _enteredSinceProof = false;
        _log.LogInformation("Noted as saved: {What}", Sensitive.Text(what.Trim()));
        report(ProgressKind.Info, "Saved: " + what.Trim());
        return "Noted, and this screen is kept as proof. Continue with the next action.";
    }

    /// <summary>The most the notes hold, in all: they are shown with every screenshot.</summary>
    internal const int MaxFoundText = 4_000;

    private readonly List<string> _found = [];

    /// <summary>What the model noted down while reading, one line each; null when nothing.</summary>
    internal string? FoundText() => _found.Count == 0 ? null : string.Join("\n", _found.Select(f => "- " + f));

    [Description("Writes down something you read on the screen that the task asks about, or that you need on another page or in " +
                 "another application: names, numbers, codes, dates, exactly as they read. Call it as soon as you have read it, before " +
                 "you scroll or leave the page: old screenshots are taken away, and your notes stay. It does not act on the computer.")]
    private string NoteFound([Description("What you read, with what it is, for example \"Mail 1: from Robin Hart, reference LK-204\".")] string what)
    {
        if (!Begin(out var stop)) return stop;
        if (string.IsNullOrWhiteSpace(what)) return "Say what you read. Nothing was noted.";
        var note = what.Trim().ReplaceLineEndings(" ");
        if (_found.Contains(note, StringComparer.OrdinalIgnoreCase)) return "That is in your notes already. Continue with the next action.";
        if (_found.Sum(f => f.Length) + note.Length > MaxFoundText)
            return "Your notes are full. Nothing was noted: finish with what you have, and give it in task_complete.";
        _found.Add(note);
        LogData.Add(note);
        _log.LogInformation("Noted: {Found}", Sensitive.Data(note));
        report(ProgressKind.Info, "Noted: " + note);
        return "Noted; it is shown to you from now on. Continue with the next action, or call task_complete with the whole answer " +
               "when you have everything the task asks for.";
    }

    [Description("Call when every part of the task is done AND you have checked on screen that it worked (for example the record shows as saved), " +
                 "or when you have read everything the task asks about.")]
    private string TaskComplete([Description("What you did, including anything the requester should know. When the task asks to read, find or " +
                                             "tell something, the whole answer goes here, with every value as it reads on the screen: " +
                                             "this text is all the requester gets.")] string summary)
    {
        _log.LogInformation("The model called task_complete");
        Outcome = ToolOutcome.Completed;
        OutcomeMessage = summary;
        EndTurn();
        return "Task marked complete.";
    }

    [Description("Call when the task cannot be finished: required data is missing, the app shows an error you cannot fix, or the screen does not match the instructions.")]
    private string TaskFailed([Description("What went wrong and what you had already done.")] string reason)
    {
        _log.LogWarning("The model called task_failed");
        Outcome = ToolOutcome.Failed;
        OutcomeMessage = reason;
        EndTurn();
        return "Task marked failed.";
    }

    /// <summary>Refuses to act once the task is over, or if a person has grabbed the mouse.</summary>
    private bool Begin(out string stopMessage)
    {
        stopMessage = "";
        _pending = null;
        if (Outcome != ToolOutcome.None)
        {
            _log.LogDebug("Ignored a tool call after the task ended ({Outcome})", Outcome);
            stopMessage = "The task is already over. Do not take further actions.";
            EndTurn();
            return false;
        }

        if (UserTookOver())
        {
            stopMessage = "Stopped: the user took control of the computer.";
            EndTurn();
            return false;
        }

        return true;
    }

    /// <summary>The mouse moved since FlowDesk's last action: the person has taken over, and the task stops.</summary>
    private bool UserTookOver()
    {
        if (_lastCursor is not { } last) return false;
        var now = computer.GetCursorPosition();
        var dx = now.X - last.X;
        var dy = now.Y - last.Y;
        if (dx * dx + dy * dy <= options.UserTakeoverThresholdPixels * options.UserTakeoverThresholdPixels) return false;
        _log.LogInformation("The mouse moved {Distance:0} px since FlowDesk's last action, so the person has taken over",
            Math.Sqrt(dx * dx + dy * dy));
        Outcome = ToolOutcome.UserTookOver;
        OutcomeMessage = "The person at this computer moved the mouse, so FlowDesk stopped and handed back control.";
        return true;
    }

    /// <param name="note">Told to the model after the description, for example how the field read back.</param>
    private async Task<string> End(string description, CancellationToken cancellationToken, bool countsAsAction = true, string note = "")
    {
        if (countsAsAction) ActionCount++;
        _lastRefusal = null;
        if (_pending is { } action) Progress.Performed(action, description);
        _pending = null;
        report(ProgressKind.Action, description);
        await SettleAsync(cancellationToken);
        RememberCursor();
        EndTurn();
        return description + "." + note + " A new screenshot follows.";
    }

    /// <summary>
    /// Gives the application time to react to the action: until two looks at the screen in a row are alike (after at
    /// least <see cref="ComputerUseOptions.MinSettleDelay"/>), or at most <see cref="ComputerUseOptions.SettleDelay"/>.
    /// </summary>
    private async Task SettleAsync(CancellationToken cancellationToken)
    {
        var longest = options.SettleDelay;
        if (longest <= TimeSpan.Zero) return;
        if (!options.WaitForStillScreen)
        {
            await Task.Delay(longest, cancellationToken);
            return;
        }

        var timer = Stopwatch.StartNew();
        await Task.Delay(options.MinSettleDelay < longest ? options.MinSettleDelay : longest, cancellationToken);
        ScreenFingerprint? last = null;
        while (true)
        {
            ScreenFingerprint now;
            try
            {
                // FlowDesk's frame is left in the picture: hiding it this often would make it flicker, and it does not change here.
                now = ScreenFingerprint.Of(computer.CaptureScreen());
            }
            catch (Exception ex)
            {
                _log.LogDebug(ex, "Could not look at the screen while waiting for it to settle");
                var rest = longest - timer.Elapsed;
                if (rest > TimeSpan.Zero) await Task.Delay(rest, cancellationToken);
                return;
            }
            if (last is not null && now.LooksLike(last))
            {
                _log.LogDebug("The screen settled after {Ms:0} ms", timer.Elapsed.TotalMilliseconds);
                return;
            }
            last = now;
            var left = longest - timer.Elapsed;
            if (left <= TimeSpan.Zero)
            {
                _log.LogDebug("The screen was still changing after {Ms:0} ms; going on", timer.Elapsed.TotalMilliseconds);
                return;
            }
            await Task.Delay(options.SettleCheckInterval < left ? options.SettleCheckInterval : left, cancellationToken);
        }
    }

    /// <summary>
    /// Stops the function-invocation loop after this call so control comes back to
    /// <see cref="ComputerUseAgent"/>, which attaches a fresh screenshot before the next turn.
    /// </summary>
    private static void EndTurn()
    {
        if (FunctionInvokingChatClient.CurrentContext is { } context)
            context.Terminate = true;
    }

    private bool TryMap(int x, int y, out ScreenPoint point, out string error)
    {
        if (!scaler.IsInScaledBounds(x, y))
        {
            point = default;
            error = $"({x}, {y}) is outside the screenshot ({scaler.Range}). No action taken.";
            return false;
        }

        point = scaler.ToPhysical(x, y);
        error = "";
        return true;
    }

    /// <summary>The model asked for something impossible: tell it why, and keep a record.</summary>
    private string Refuse(string tool, string reason)
    {
        _log.LogWarning("Refused {Tool}: {Reason}", tool, Sensitive.Text(reason));
        if (Acting.Contains(tool)) Progress.Refused(tool);
        _pending = null;
        // Some refusals come after FlowDesk's own click (a click that missed the field): that is not the person moving
        // the mouse. A move by the person before this call was already caught when it began.
        RememberCursor();
        // A model that sends the same refused call again would loop inside one step, each time resending the whole
        // conversation: the second time, the step ends, so it looks at a fresh screenshot before it tries anything else.
        var refusal = tool + "\n" + reason;
        _sameRefusals = refusal == _lastRefusal ? _sameRefusals + 1 : 1;
        _lastRefusal = refusal;
        if (_sameRefusals < 2) return reason;
        _log.LogInformation("{Tool} refused {Times} times in a row for the same reason; ending the step", tool, _sameRefusals);
        EndTurn();
        return reason + $" This is the same answer as for your last {tool} call: calling it the same way again will not " +
               "work. Change the call as this says, or do something else. A new screenshot follows.";
    }

    /// <summary>The last refusal, and how many times in a row it was given.</summary>
    private string? _lastRefusal;
    private int _sameRefusals;

    private static bool TryParseButton(string button, out MouseButton result) =>
        Enum.TryParse(string.IsNullOrWhiteSpace(button) ? "left" : button.Trim(), ignoreCase: true, out result);

    internal static string Abbreviate(string? text, int max = 60)
    {
        text ??= "";
        var oneLine = text.ReplaceLineEndings(" ⏎ ");
        return oneLine.Length <= max ? oneLine : oneLine[..max] + "…";
    }
}

/// <summary>A screen the model noted as showing the work saved, as a PNG at the size the model sees.</summary>
internal sealed record SavedProof(string What, byte[] Png);

/// <summary>A close-up of part of the screen, as a PNG, with the words that go with it.</summary>
internal sealed record CloseUpImage(string Caption, byte[] Png);
