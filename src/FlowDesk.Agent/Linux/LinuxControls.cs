using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;

namespace FlowDesk.Agent.Linux;

/// <summary>
/// The active window's controls on Linux, read through AT-SPI like the keyboard focus, and acted on by reference:
/// fields given their text, buttons and links pressed, check boxes ticked, drop-down entries chosen. Works in the
/// applications that describe themselves to AT-SPI: GTK and Qt apps, LibreOffice, and the pages in Firefox and
/// Chromium browsers (Chrome, Edge, Brave), whose form fields then come with their labels.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class LinuxUiAutomation(LinuxFocusReader reader) : IUiAutomation
{
    private static readonly TimeSpan ActionTimeout = TimeSpan.FromSeconds(3);

    public UiSnapshot? Snapshot(TimeSpan timeout) => reader.Controls(timeout);

    public UiActionResult SetValue(int controlId, string text) => reader.Act(controlId, ActionTimeout, (e, c) => LinuxFocusReader.SetText(e, c, text));

    public UiActionResult Press(int controlId) => reader.Act(controlId, ActionTimeout, LinuxFocusReader.Press);

    public UiActionResult Focus(int controlId) => reader.Act(controlId, ActionTimeout, LinuxFocusReader.FocusOn);

    public UiActionResult SetChecked(int controlId, bool isChecked) =>
        reader.Act(controlId, ActionTimeout, (e, c) => LinuxFocusReader.SetChecked(e, c, isChecked));

    public UiActionResult SelectOption(int controlId, string option) =>
        reader.Act(controlId, ActionTimeout, (e, c) => LinuxFocusReader.Choose(e, c, option));

    public bool? ShowsWebPage(TimeSpan timeout) => reader.ShowsWebPage(timeout);
}

public sealed partial class LinuxFocusReader
{
    public const int MaxControls = 150;

    /// <summary>The most elements looked at in a window, so a huge one cannot hold the list up.</summary>
    private const int MaxVisited = 4000;

    private const int StateChecked = 4, StateSelected = 23, StateEnabled = 8, StateSensitive = 24, StateShowing = 25, StateVisible = 30, StateReadOnly = 43;
    private const int RoleCheckBox = 7, RoleCheckMenuItem = 8, RoleComboBox = 11, RoleLabel = 29, RoleListItem = 32, RoleMenu = 33,
        RoleMenuItem = 35, RolePageTab = 37, RolePushButton = 43, RoleRadioButton = 44, RoleRadioMenuItem = 45, RoleSlider = 51,
        RoleSpinButton = 52, RoleTableCell = 56, RoleText = 61, RoleToggleButton = 62, RoleParagraph = 73, RoleEntry = 79, RoleLink = 88,
        RoleTreeItem = 91, RoleListBox = 98, RoleStatic = 116, RolePushButtonMenu = 129;

    /// <summary>The elements of the latest list, by number, each with a reference held. Only touched on the reader's thread.</summary>
    private static Dictionary<int, (IntPtr Element, UiControl Control)> _controls = [];

    /// <summary>Runs work on the reader's thread (libatspi is not thread-safe) and waits for it, up to the timeout.</summary>
    private T? OnThread<T>(Func<T?> work, TimeSpan timeout) where T : class
    {
        Start();
        if (!_started.Wait(timeout) || !_available) return null;
        var result = new TaskCompletionSource<T?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _work.Enqueue(() =>
        {
            try { result.TrySetResult(work()); }
            catch (Exception ex) { result.TrySetException(ex); }
        });
        g_main_context_wakeup(_context);
        try
        {
            if (result.Task.Wait(timeout)) return result.Task.Result;
            _logger.LogInformation("The active window did not describe its controls within {Ms:0} ms; using the screenshot only", timeout.TotalMilliseconds);
        }
        catch (AggregateException ex)
        {
            _logger.LogInformation(ex.InnerException, "Could not read the active window's controls; using the screenshot only");
        }
        return null;
    }

    internal UiSnapshot? Controls(TimeSpan timeout)
    {
        int pid;
        X11Rect monitor;
        string title;
        try
        {
            (pid, monitor, title) = X11.Shared.Run(x =>
            {
                var active = x.ActiveWindow();
                return (active == 0 ? 0 : x.ProcessOf(active), x.PrimaryMonitor(), active == 0 ? "" : x.StringProperty(active, "_NET_WM_NAME") ?? "");
            });
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not find the active window");
            return null;
        }
        if (pid <= 0) return null;
        return OnThread<UiSnapshot>(() => ReadControls(pid, monitor, title), timeout);
    }

    /// <summary>The most elements looked at to find a page: it sits a few levels under the window, past the toolbars.</summary>
    private const int MaxVisitedForPage = 500;

    /// <summary>Pages in Chromium-based browsers, Firefox, Epiphany and web views are "document web" elements.</summary>
    internal bool? ShowsWebPage(TimeSpan timeout)
    {
        int pid;
        X11Rect monitor;
        try
        {
            (pid, monitor) = X11.Shared.Run(x =>
            {
                var active = x.ActiveWindow();
                return (active == 0 ? 0 : x.ProcessOf(active), x.PrimaryMonitor());
            });
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not find the active window");
            return null;
        }
        if (pid <= 0) return null;
        return OnThread(() => FindWebPage(pid, monitor), timeout)?.Value;
    }

    private static System.Runtime.CompilerServices.StrongBox<bool>? FindWebPage(int pid, X11Rect monitor)
    {
        var window = ActiveWindowOf(pid);
        if (window == IntPtr.Zero) return null;
        var queue = new Queue<(IntPtr Element, int Depth)>();
        queue.Enqueue((window, 0));
        var visited = 0;
        try
        {
            if (Bounds(window, monitor) is not { } frame) return null;
            while (queue.Count > 0 && visited++ < MaxVisitedForPage)
            {
                var (element, depth) = queue.Dequeue();
                try
                {
                    var role = atspi_accessible_get_role(element, out var error);
                    if (Failed(error)) continue;
                    if (role == RoleDocumentWeb)
                    {
                        if (Bounds(element, monitor) is { } page && WebPageWindows.Fills(page, frame)) return new(true);
                        continue;
                    }
                    if (depth >= 16) continue;
                    var count = Math.Min(atspi_accessible_get_child_count(element, out error), 200);
                    if (Failed(error)) continue;
                    for (var i = 0; i < count; i++)
                    {
                        var child = atspi_accessible_get_child_at_index(element, i, out error);
                        if (!Failed(error) && child != IntPtr.Zero) queue.Enqueue((child, depth + 1));
                    }
                }
                finally { g_object_unref(element); }
            }
            return new(false);
        }
        finally
        {
            foreach (var (element, _) in queue) g_object_unref(element);
        }
    }

    internal UiActionResult Act(int controlId, TimeSpan timeout, Func<IntPtr, UiControl, UiActionResult> action)
    {
        var result = OnThread(() =>
        {
            if (!_controls.TryGetValue(controlId, out var entry))
                return UiActionResult.Failed($"There is no control [{controlId}] in the latest list. Use a number from the newest list.");
            if (!entry.Control.IsEnabled) return UiActionResult.Failed($"[{controlId}] {Describe(entry.Control)} is disabled.");
            atspi_accessible_clear_cache_single(entry.Element);
            if (HasState(entry.Element, StateDefunct))
                return UiActionResult.Failed($"[{controlId}] is no longer on screen. Look at the new screenshot and control list.");
            return action(entry.Element, entry.Control);
        }, timeout);
        return result ?? UiActionResult.Failed(UiControlLists.NoAnswer(controlId));
    }

    private static UiSnapshot? ReadControls(int pid, X11Rect monitor, string title)
    {
        var window = ActiveWindowOf(pid);
        if (window == IntPtr.Zero) return null;
        var read = new List<(IntPtr Element, UiControl Control)>();
        var labels = new List<UiControlLists.Label>();
        var visited = 0;
        try
        {
            Walk(window, 0, ref visited, read, labels, monitor);
        }
        finally
        {
            g_object_unref(window);
        }

        var (kept, cut) = UiControlLists.Prepare(read.Select(r => r.Control).ToList(), labels, MaxControls);
        var byId = read.ToDictionary(r => r.Control.Id, r => r.Element);
        var controls = new Dictionary<int, (IntPtr, UiControl)>();
        foreach (var (readId, control) in kept) controls[control.Id] = (g_object_ref(byId[readId]), control);
        foreach (var (element, _) in read) g_object_unref(element);
        foreach (var (element, _) in _controls.Values) g_object_unref(element);
        _controls = controls;
        return new UiSnapshot(title, pid, kept.Select(k => k.Control).ToList(), cut || visited > MaxVisited);
    }

    /// <summary>The application's active window, with a reference held; else zero.</summary>
    private static IntPtr ActiveWindowOf(int pid)
    {
        var desktop = atspi_get_desktop(0);
        if (desktop == IntPtr.Zero) return IntPtr.Zero;
        try
        {
            var count = atspi_accessible_get_child_count(desktop, out var error);
            if (Failed(error)) return IntPtr.Zero;
            for (var i = 0; i < count; i++)
            {
                var app = atspi_accessible_get_child_at_index(desktop, i, out error);
                if (Failed(error) || app == IntPtr.Zero) continue;
                try
                {
                    if (ProcessId(app) != pid) continue;
                    var windows = atspi_accessible_get_child_count(app, out error);
                    if (Failed(error)) continue;
                    for (var w = 0; w < windows; w++)
                    {
                        var window = atspi_accessible_get_child_at_index(app, w, out error);
                        if (Failed(error) || window == IntPtr.Zero) continue;
                        if (HasState(window, StateActive)) return window;
                        g_object_unref(window);
                    }
                }
                finally { g_object_unref(app); }
            }
            return IntPtr.Zero;
        }
        finally { g_object_unref(desktop); }
    }

    /// <summary>Collects the listed controls (each with a reference held) and the texts that may label them.</summary>
    private static void Walk(IntPtr element, int depth, ref int visited, List<(IntPtr, UiControl)> read, List<UiControlLists.Label> labels,
        X11Rect monitor)
    {
        if (++visited > MaxVisited || depth > 64) return;
        var set = atspi_accessible_get_state_set(element);
        if (set == IntPtr.Zero) return;
        bool showing, visible, editable, focused, enabled, readOnly, checkedState, managesDescendants;
        try
        {
            showing = atspi_state_set_contains(set, StateShowing) != 0;
            visible = atspi_state_set_contains(set, StateVisible) != 0;
            editable = atspi_state_set_contains(set, StateEditable) != 0;
            focused = atspi_state_set_contains(set, StateFocused) != 0;
            enabled = atspi_state_set_contains(set, StateEnabled) != 0 || atspi_state_set_contains(set, StateSensitive) != 0;
            readOnly = atspi_state_set_contains(set, StateReadOnly) != 0;
            checkedState = atspi_state_set_contains(set, StateChecked) != 0;
            managesDescendants = atspi_state_set_contains(set, StateManagesDescendants) != 0;
        }
        finally { g_object_unref(set); }
        if (!visible) return; // hidden, with all it holds

        var role = atspi_accessible_get_role(element, out var error);
        if (Failed(error)) return;
        var type = TypeOf(role, editable);
        if (showing && (type is not null || role is RoleLabel or RoleStatic or RoleParagraph or RoleTableCell || role == RoleText && !editable))
        {
            if (Bounds(element, monitor) is { } b)
            {
                if (type is null)
                {
                    if (LabelText(element) is { Length: > 0 } text) labels.Add(new UiControlLists.Label(text, b));
                }
                else
                {
                    var password = role == RolePasswordText;
                    var abilities = Abilities(element, type, editable);
                    var control = new UiControl(
                        Id: read.Count + 1,
                        Type: type,
                        Name: TakeString(atspi_accessible_get_name(element, out error), error)?.Trim() ?? "",
                        AutomationId: null,
                        Value: password || type is "Button" or "Link" or "CheckBox" or "RadioButton" or "MenuItem" or "ListItem" or "Tab" or "TreeItem"
                            ? null : ValueOf(element, type),
                        IsPassword: password,
                        IsEnabled: enabled,
                        IsReadOnly: readOnly || type == "Edit" && !editable,
                        HasFocus: focused,
                        Checked: type is "CheckBox" or "RadioButton" ? checkedState : null,
                        Bounds: b,
                        Abilities: abilities,
                        ProcessId: ProcessId(element));
                    read.Add((g_object_ref(element), control));
                }
            }
        }

        // A drop-down's entries, and the cells of a table that manages its own (a spreadsheet's millions), are not listed.
        if (type is "ComboBox" or "Edit" or "Button" or "Link" || managesDescendants || role is RoleMenu or RoleListBox && !showing) return;
        var count = Math.Min(atspi_accessible_get_child_count(element, out error), 2000);
        if (Failed(error)) return;
        for (var i = 0; i < count && visited <= MaxVisited; i++)
        {
            var child = atspi_accessible_get_child_at_index(element, i, out error);
            if (Failed(error) || child == IntPtr.Zero) continue;
            try { Walk(child, depth + 1, ref visited, read, labels, monitor); }
            finally { g_object_unref(child); }
        }
    }

    private static string? TypeOf(int role, bool editable) => role switch
    {
        RolePushButton or RoleToggleButton or RolePushButtonMenu => "Button",
        RoleCheckBox => "CheckBox",
        RoleRadioButton => "RadioButton",
        RoleComboBox => "ComboBox",
        RoleEntry or RolePasswordText => "Edit",
        RoleText when editable => "Edit",
        RoleSpinButton => "Spinner",
        RoleSlider => "Slider",
        RoleLink => "Link",
        RoleListItem => "ListItem",
        RoleMenuItem or RoleCheckMenuItem or RoleRadioMenuItem => "MenuItem",
        RolePageTab => "Tab",
        RoleTreeItem => "TreeItem",
        _ => null,
    };

    private static UiControlAbilities Abilities(IntPtr element, string type, bool editable)
    {
        var abilities = UiControlAbilities.None;
        if (editable && type is "Edit" or "ComboBox" or "Spinner")
        {
            var text = atspi_accessible_get_editable_text_iface(element);
            if (text != IntPtr.Zero) { abilities |= UiControlAbilities.SetValue; g_object_unref(text); }
        }
        if (ActionCount(element) > 0)
        {
            abilities |= UiControlAbilities.Invoke;
            if (type is "CheckBox" or "RadioButton") abilities |= UiControlAbilities.Toggle;
        }
        if (type is "ListItem" or "Tab" or "RadioButton") abilities |= UiControlAbilities.Select;
        if (type == "ComboBox") abilities |= UiControlAbilities.ExpandCollapse;
        return abilities;
    }

    /// <summary>A field's text, or a slider's number.</summary>
    private static string? ValueOf(IntPtr element, string type)
    {
        if (type is "Slider" or "Spinner")
        {
            var value = atspi_accessible_get_value_iface(element);
            if (value != IntPtr.Zero)
            {
                try
                {
                    var number = atspi_value_get_current_value(value, out var error);
                    if (!Failed(error)) return number.ToString("G15", System.Globalization.CultureInfo.InvariantCulture);
                }
                finally { g_object_unref(value); }
            }
        }
        // Web pages put an object replacement character where a child (a drop-down's list) sits in the text.
        var text = Text(element)?.Replace("\uFFFC", "").Trim();
        if (type != "ComboBox") return text ?? "";
        return string.IsNullOrEmpty(text) ? SelectedEntry(element) : text;
    }

    /// <summary>A drop-down's chosen entry, when its text does not say.</summary>
    private static string? SelectedEntry(IntPtr element)
    {
        var entries = new List<(IntPtr Element, IntPtr Parent, int Index, string Name)>();
        try
        {
            CollectEntries(element, 0, entries);
            return entries.FirstOrDefault(e => HasState(e.Element, StateSelected)).Name;
        }
        finally
        {
            foreach (var e in entries) { g_object_unref(e.Element); g_object_unref(e.Parent); }
        }
    }

    private static string? Text(IntPtr element)
    {
        var text = atspi_accessible_get_text_iface(element);
        if (text == IntPtr.Zero) return null;
        try
        {
            var length = atspi_text_get_character_count(text, out var error);
            if (Failed(error) || length < 0) return null;
            return TakeString(atspi_text_get_text(text, 0, Math.Min(length, MaxTextRead), out error), error);
        }
        finally { g_object_unref(text); }
    }

    /// <summary>What a label or line of text says.</summary>
    private static string? LabelText(IntPtr element)
    {
        var name = TakeString(atspi_accessible_get_name(element, out var error), error)?.Trim();
        if (!string.IsNullOrEmpty(name)) return name;
        var text = Text(element)?.Trim();
        return string.IsNullOrEmpty(text) || text.Length > 80 ? null : text;
    }

    private static int ActionCount(IntPtr element)
    {
        var action = atspi_accessible_get_action_iface(element);
        if (action == IntPtr.Zero) return 0;
        try
        {
            var count = atspi_action_get_n_actions(action, out var error);
            return Failed(error) ? 0 : count;
        }
        finally { g_object_unref(action); }
    }

    /// <summary>Does the element's main action: the one named click, press, activate, toggle or jump, else the first.</summary>
    private static bool DoAction(IntPtr element)
    {
        var action = atspi_accessible_get_action_iface(element);
        if (action == IntPtr.Zero) return false;
        try
        {
            var count = atspi_action_get_n_actions(action, out var error);
            if (Failed(error) || count <= 0) return false;
            var chosen = 0;
            for (var i = 0; i < count; i++)
            {
                var name = TakeString(atspi_action_get_action_name(action, i, out error), error)?.ToLowerInvariant();
                if (name is "click" or "press" or "activate" or "toggle" or "jump" or "select") { chosen = i; break; }
            }
            var done = atspi_action_do_action(action, chosen, out error);
            return !Failed(error) && done != 0;
        }
        finally { g_object_unref(action); }
    }

    internal static UiActionResult SetText(IntPtr element, UiControl control, string text)
    {
        var editable = atspi_accessible_get_editable_text_iface(element);
        if (editable == IntPtr.Zero) return UiActionResult.NotSupported($"[{control.Id}] cannot take a value directly.");
        try
        {
            if (control.IsReadOnly) return UiActionResult.Failed($"[{control.Id}] {Describe(control)} is read-only.");
            var done = atspi_editable_text_set_text_contents(editable, text, out var error);
            if (Failed(error) || done == 0) return UiActionResult.NotSupported($"[{control.Id}] did not accept the value directly.");
        }
        finally { g_object_unref(editable); }
        if (control.IsPassword) return UiActionResult.Done($"Set [{control.Id}] {Describe(control)}");
        atspi_accessible_clear_cache_single(element);
        var now = Text(element) ?? "";
        if (now.Length == 0 && text.Length > 0) return UiActionResult.NotSupported($"[{control.Id}] did not accept the value directly.");
        return UiActionResult.Done(now == text
            ? $"Set [{control.Id}] {Describe(control)}"
            : $"Set [{control.Id}] {Describe(control)}; it now shows \"{Shorten(now)}\"", now);
    }

    internal static UiActionResult FocusOn(IntPtr element, UiControl control)
    {
        var component = atspi_accessible_get_component_iface(element);
        if (component == IntPtr.Zero) return UiActionResult.NotSupported($"[{control.Id}] cannot be given the focus directly.");
        try
        {
            var done = atspi_component_grab_focus(component, out var error);
            if (Failed(error) || done == 0) return UiActionResult.NotSupported($"[{control.Id}] did not take the focus.");
        }
        finally { g_object_unref(component); }
        // Applications report the focus a moment after taking it.
        for (var i = 0; i < 10; i++)
        {
            if (i > 0) Thread.Sleep(30);
            atspi_accessible_clear_cache_single(element);
            if (HasState(element, StateFocused)) return UiActionResult.Done($"Focused [{control.Id}] {Describe(control)}");
        }
        return UiActionResult.NotSupported($"[{control.Id}] did not take the focus.");
    }

    internal static UiActionResult Press(IntPtr element, UiControl control) =>
        DoAction(element)
            ? UiActionResult.Done($"Pressed [{control.Id}] {Describe(control)}")
            : UiActionResult.NotSupported($"[{control.Id}] cannot be pressed through the accessibility interface.");

    internal static UiActionResult SetChecked(IntPtr element, UiControl control, bool on)
    {
        if (HasState(element, StateChecked) == on)
            return UiActionResult.Done($"[{control.Id}] {Describe(control)} is already {(on ? "checked" : "unchecked")}");
        if (!on && control.Type == "RadioButton")
            return UiActionResult.Failed($"[{control.Id}] is a radio button: choose another one of its group instead.");
        if (!DoAction(element)) return UiActionResult.NotSupported($"[{control.Id}] cannot be checked through the accessibility interface.");
        // Browsers report the new state a moment after the click.
        var changed = false;
        for (var i = 0; i < 10 && !changed; i++)
        {
            if (i > 0) Thread.Sleep(50);
            atspi_accessible_clear_cache_single(element);
            changed = HasState(element, StateChecked) == on;
        }
        return changed
            ? UiActionResult.Done($"{(on ? "Checked" : "Unchecked")} [{control.Id}] {Describe(control)}")
            : UiActionResult.Failed($"[{control.Id}] {Describe(control)} did not change to {(on ? "checked" : "unchecked")}.");
    }

    /// <summary>Chooses a drop-down's entry by its text, among the entries it holds (a menu or list inside it).</summary>
    internal static UiActionResult Choose(IntPtr element, UiControl control, string option)
    {
        var entries = new List<(IntPtr Element, IntPtr Parent, int Index, string Name)>();
        try
        {
            CollectEntries(element, 0, entries);
            var wanted = option.Trim();
            var match = entries.FirstOrDefault(e => string.Equals(e.Name, wanted, StringComparison.OrdinalIgnoreCase));
            if (match.Element == IntPtr.Zero)
            {
                var partial = entries.Where(e => e.Name.Contains(wanted, StringComparison.OrdinalIgnoreCase)).ToList();
                if (partial.Count == 1) match = partial[0];
                else if (partial.Count > 1)
                    return UiActionResult.Failed($"\"{Shorten(option)}\" matches several entries of [{control.Id}]: " +
                                                 string.Join(", ", partial.Take(8).Select(p => $"\"{Shorten(p.Name)}\"")) + ".");
            }
            if (match.Element == IntPtr.Zero)
            {
                if (control.Abilities.HasFlag(UiControlAbilities.SetValue) && SetText(element, control, option) is { Success: true } typed)
                    return typed;
                return entries.Count == 0
                    ? UiActionResult.NotSupported($"[{control.Id}] does not list its entries through the accessibility interface.")
                    : UiActionResult.Failed($"[{control.Id}] has no entry \"{Shorten(option)}\". Entries: " +
                                            string.Join(", ", entries.Take(12).Select(e => $"\"{Shorten(e.Name)}\"")) + ".");
            }

            var selection = atspi_accessible_get_selection_iface(match.Parent);
            var chosen = false;
            if (selection != IntPtr.Zero)
            {
                try { chosen = atspi_selection_select_child(selection, match.Index, out var error) != 0 && !Failed(error); }
                finally { g_object_unref(selection); }
            }
            if (!chosen) chosen = DoAction(match.Element);
            return chosen
                ? UiActionResult.Done($"Chose \"{Shorten(match.Name)}\" in [{control.Id}] {Describe(control)}")
                : UiActionResult.NotSupported($"The entry \"{Shorten(match.Name)}\" cannot be chosen through the accessibility interface.");
        }
        finally
        {
            foreach (var e in entries) { g_object_unref(e.Element); g_object_unref(e.Parent); }
        }
    }

    private static void CollectEntries(IntPtr element, int depth, List<(IntPtr, IntPtr, int, string)> entries)
    {
        if (depth > 4 || entries.Count > 500) return;
        var count = Math.Min(atspi_accessible_get_child_count(element, out var error), 1000);
        if (Failed(error)) return;
        for (var i = 0; i < count; i++)
        {
            var child = atspi_accessible_get_child_at_index(element, i, out error);
            if (Failed(error) || child == IntPtr.Zero) continue;
            var role = atspi_accessible_get_role(child, out error);
            if (!Failed(error) && role is RoleMenuItem or RoleListItem or RoleCheckMenuItem or RoleRadioMenuItem &&
                TakeString(atspi_accessible_get_name(child, out error), error)?.Trim() is { Length: > 0 } name)
            {
                entries.Add((child, g_object_ref(element), i, name));
                continue;
            }
            try { CollectEntries(child, depth + 1, entries); }
            finally { g_object_unref(child); }
        }
    }

    private static string Describe(UiControl control) =>
        control.Name.Length > 0 ? $"{control.Type} \"{Shorten(control.Name)}\"" : control.Type;

    private static string Shorten(string text) => text.Length <= 60 ? text : text[..60] + "…";

    [DllImport(LibAtspi)] private static extern IntPtr atspi_accessible_get_editable_text_iface(IntPtr accessible);
    [DllImport(LibAtspi)] private static extern int atspi_component_grab_focus(IntPtr component, out IntPtr error);
    [DllImport(LibAtspi)] private static extern int atspi_editable_text_set_text_contents(IntPtr editable, [MarshalAs(UnmanagedType.LPUTF8Str)] string text, out IntPtr error);
    [DllImport(LibAtspi)] private static extern IntPtr atspi_accessible_get_action_iface(IntPtr accessible);
    [DllImport(LibAtspi)] private static extern int atspi_action_get_n_actions(IntPtr action, out IntPtr error);
    [DllImport(LibAtspi)] private static extern IntPtr atspi_action_get_action_name(IntPtr action, int index, out IntPtr error);
    [DllImport(LibAtspi)] private static extern int atspi_action_do_action(IntPtr action, int index, out IntPtr error);
    [DllImport(LibAtspi)] private static extern int atspi_selection_select_child(IntPtr selection, int index, out IntPtr error);
}
