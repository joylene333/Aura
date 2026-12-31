using System.Text;

namespace FlowDesk.Agent;

public readonly record struct ScreenRect(int Left, int Top, int Width, int Height)
{
    public ScreenPoint Center => new(Left + Width / 2, Top + Height / 2);
    public bool IsEmpty => Width <= 0 || Height <= 0;
}

/// <summary>What a control lets FlowDesk do without the mouse.</summary>
[Flags]
public enum UiControlAbilities
{
    None = 0,
    SetValue = 1,
    Invoke = 2,
    Toggle = 4,
    Select = 8,
    ExpandCollapse = 16,
}

/// <summary>One control in the active window, as Windows UI Automation describes it.</summary>
/// <param name="Id">Its number in this snapshot; the model refers to controls by it.</param>
/// <param name="Bounds">Physical screen pixels.</param>
/// <param name="Value">The text in a field, or the selected entry of a list. Never read for password fields.</param>
/// <param name="Checked">For check boxes and toggle buttons: on, off or null (indeterminate or not a toggle).</param>
public sealed record UiControl(
    int Id,
    string Type,
    string Name,
    string? AutomationId,
    string? Value,
    bool IsPassword,
    bool IsEnabled,
    bool IsReadOnly,
    bool HasFocus,
    bool? Checked,
    ScreenRect Bounds,
    UiControlAbilities Abilities,
    int ProcessId);

/// <param name="ProcessId">The process that owns the window.</param>
/// <param name="Truncated">More controls exist than were listed.</param>
public sealed record UiSnapshot(string WindowTitle, int ProcessId, IReadOnlyList<UiControl> Controls, bool Truncated)
{
    public UiControl? Find(int id) => Controls.FirstOrDefault(c => c.Id == id);
}

/// <summary>The outcome of an action through UI Automation.</summary>
/// <param name="Unsupported">The control cannot do this through UI Automation, so the mouse and keyboard should be used instead.</param>
/// <param name="Value">What the control holds after the action, read back from it; null when it was not read.</param>
public sealed record UiActionResult(bool Success, string Message, bool Unsupported = false, string? Value = null)
{
    public static UiActionResult Done(string message, string? value = null) => new(true, message, Value: value);
    public static UiActionResult Failed(string message) => new(false, message);
    public static UiActionResult NotSupported(string message) => new(false, message, Unsupported: true);
}

/// <summary>
/// The structured way to operate an application: read its controls (the accessibility tree) and act
/// on them by reference rather than by pixel position. Controls are numbered per snapshot; an action
/// names a control from the latest one.
/// </summary>
public interface IUiAutomation
{
    /// <summary>Reads the controls of the foreground window, or null if it cannot be read in time.</summary>
    UiSnapshot? Snapshot(TimeSpan timeout);

    UiActionResult SetValue(int controlId, string text);

    /// <summary>Presses a button, link or menu item; selects a list or tab item; opens a drop-down.</summary>
    UiActionResult Press(int controlId);

    UiActionResult SetChecked(int controlId, bool isChecked);

    /// <summary>Chooses an entry of a drop-down or list by its text.</summary>
    UiActionResult SelectOption(int controlId, string option);

    /// <summary>
    /// Puts the keyboard focus in a control without the mouse, and succeeds only when the control then reports that it
    /// has the focus. Typing then reaches that control whatever covers it on screen (a bar that stays on top of a
    /// scrolled page, a banner) or wherever it is in the window, which a click cannot promise.
    /// </summary>
    UiActionResult Focus(int controlId) => UiActionResult.NotSupported($"[{controlId}] cannot be given the focus directly.");

    /// <summary>
    /// Whether the foreground window shows a web page: a browser's or web view's page fills most of it. A quick look
    /// for the page only, not a control list. Null when it cannot be told.
    /// </summary>
    bool? ShowsWebPage(TimeSpan timeout) => null;
}

/// <summary>What counts as a window showing a web page, the same on every platform.</summary>
public static class WebPageWindows
{
    /// <summary>The page must cover this share of the window: a small web view inside an application does not count.</summary>
    public const double MinShare = 0.4;

    public static bool Fills(ScreenRect page, ScreenRect window) =>
        !page.IsEmpty && !window.IsEmpty && (double)page.Width * page.Height >= MinShare * window.Width * window.Height;
}

/// <summary>
/// What every platform's control list does the same way: fields without a name take their label from the text beside
/// or above them (web forms and older dialogs often leave the label unconnected), and a window with more controls than
/// are listed keeps its fields before its links and buttons, so a long page's form is not cut off by its menus.
/// </summary>
public static class UiControlLists
{
    /// <summary>What the model is told when the application did not answer an action on a control in time.</summary>
    public static string NoAnswer(int controlId) =>
        $"The application did not answer in time, so it is not known whether [{controlId}] was acted on (it may be busy or " +
        "showing a dialog). Look at the new screenshot before trying again.";

    /// <summary>The kinds of control a person fills in.</summary>
    public static readonly HashSet<string> FieldTypes = ["Edit", "ComboBox", "CheckBox", "RadioButton", "Spinner", "Slider"];

    /// <summary>A text on screen that may label a control: what it says and where.</summary>
    public readonly record struct Label(string Text, ScreenRect Bounds);

    /// <summary>The label for an unnamed field: the nearest text to its left on the same line, else just above it.</summary>
    public static string? LabelFor(ScreenRect field, IReadOnlyList<Label> labels)
    {
        var middle = field.Top + field.Height / 2;
        Label? best = null;
        var bestGap = int.MaxValue;
        foreach (var label in labels)
        {
            if (string.IsNullOrWhiteSpace(label.Text) || label.Text.Length > 80) continue;
            var b = label.Bounds;
            // Left of the field, on its line.
            if (b.Left + b.Width <= field.Left + 4 && b.Top <= middle && b.Top + b.Height >= middle)
            {
                var gap = field.Left - (b.Left + b.Width);
                if (gap < 300 && gap < bestGap) (best, bestGap) = (label, gap);
            }
        }
        if (best is { } left) return Clean(left.Text);
        foreach (var label in labels)
        {
            if (string.IsNullOrWhiteSpace(label.Text) || label.Text.Length > 80) continue;
            var b = label.Bounds;
            // Above the field, overlapping it across.
            var gap = field.Top - (b.Top + b.Height);
            if (gap >= -4 && gap < 40 && b.Left < field.Left + field.Width && b.Left + b.Width > field.Left && gap < bestGap)
                (best, bestGap) = (label, gap);
        }
        return best is { } above ? Clean(above.Text) : null;
    }

    private static string Clean(string text) => text.Trim().TrimEnd(':', '*').Trim();

    /// <summary>Names the unnamed fields from their labels.</summary>
    public static List<UiControl> NameFields(List<UiControl> controls, IReadOnlyList<Label> labels)
    {
        if (labels.Count == 0) return controls;
        return controls.Select(c => c.Name.Length == 0 && FieldTypes.Contains(c.Type) && LabelFor(c.Bounds, labels) is { } label
            ? c with { Name = label }
            : c).ToList();
    }

    /// <summary>
    /// The controls to list: unnamed fields named from their labels, and at most <paramref name="max"/> of them in their
    /// order, fields and the focused control first, then the rest as they come. Each is numbered from 1, with the id it
    /// was read under, so the reader can keep its element. Says whether any were left out.
    /// </summary>
    public static (List<(int ReadId, UiControl Control)> Kept, bool Truncated) Prepare(
        IReadOnlyList<UiControl> controls, IReadOnlyList<Label> labels, int max)
    {
        var named = NameFields(controls.ToList(), labels);
        var keep = new HashSet<int>();
        foreach (var c in named.Where(c => c.HasFocus || FieldTypes.Contains(c.Type)))
            if (keep.Count < max) keep.Add(c.Id);
        foreach (var c in named)
            if (keep.Count < max) keep.Add(c.Id);
        var kept = named.Where(c => keep.Contains(c.Id)).Select((c, i) => (c.Id, c with { Id = i + 1 })).ToList();
        return (kept, kept.Count < named.Count);
    }
}

/// <summary>Turns a snapshot into the text the model reads next to the screenshot.</summary>
public static class UiControlList
{
    public const string Heading = "Controls in the active window";
    public const string RemovedNote = "[Earlier control list removed: its numbers are no longer valid.]";
    private const int MaxValueLength = 80;

    public static string Format(UiSnapshot snapshot, ScreenScaler scaler)
    {
        var text = new StringBuilder();
        text.Append(Heading).Append(" \"").Append(Shorten(snapshot.WindowTitle, 80)).Append("\"");
        if (snapshot.Controls.Count == 0)
        {
            text.Append(": none readable. Use the screenshot with the mouse and keyboard.");
            return text.ToString();
        }

        text.AppendLine(". Use these numbers with set_field, press_control, set_checked and select_option; positions are " + scaler.Unit + ":");
        foreach (var control in snapshot.Controls)
        {
            var center = scaler.ToScaled(control.Bounds.Center);
            text.Append('[').Append(control.Id).Append("] ").Append(control.Type);
            text.Append(control.Name.Length > 0 ? $" \"{Shorten(control.Name, 60)}\"" : " (no name)");
            if (control.IsPassword) text.Append(" password");
            else if (control.Value is not null) text.Append(" value \"").Append(Shorten(control.Value, MaxValueLength)).Append('"');
            if (control.Checked is { } on) text.Append(on ? " checked" : " unchecked");
            if (!control.IsEnabled) text.Append(" disabled");
            else if (control.IsReadOnly) text.Append(" read-only");
            if (control.HasFocus) text.Append(" focused");
            text.Append(" at (").Append(center.X).Append(", ").Append(center.Y).AppendLine(")");
        }
        if (snapshot.Truncated) text.AppendLine("(More controls exist than are listed; use the screenshot for the rest.)");
        return text.ToString().TrimEnd();
    }

    private static string Shorten(string text, int max)
    {
        var oneLine = text.ReplaceLineEndings(" ").Replace('"', '\'');
        return oneLine.Length <= max ? oneLine : oneLine[..max] + "…";
    }
}
