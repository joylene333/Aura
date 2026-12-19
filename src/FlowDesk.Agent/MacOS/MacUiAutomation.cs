using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using static FlowDesk.Agent.MacOS.MacNative;

namespace FlowDesk.Agent.MacOS;

/// <summary>
/// The active window's controls on a Mac, read through the Accessibility API like the keyboard focus, and acted on by
/// reference: fields given their text, buttons and links pressed, check boxes ticked, pop-up entries chosen. Works in
/// AppKit and SwiftUI apps, Office, iWork, and the pages in Safari, Firefox and Chromium browsers and Electron apps
/// (which describe their pages once asked, see <see cref="MacWebContent"/>). Fields with no name of their own are
/// named by the text beside them. Needs the Accessibility permission FlowDesk already asks for.
/// </summary>
[SupportedOSPlatform("macos")]
public sealed class MacUiAutomation(ILogger<MacUiAutomation>? logger = null) : IUiAutomation
{
    public const int MaxControls = 150;

    /// <summary>The most elements looked at in a window, so a huge one cannot hold the list up.</summary>
    private const int MaxVisited = 3000;

    private static readonly TimeSpan ActionTimeout = TimeSpan.FromSeconds(3);

    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;
    private readonly Lock _gate = new();
    private readonly Lock _work = new();

    /// <summary>The elements of the latest list, by number, each retained.</summary>
    private Dictionary<int, (IntPtr Element, UiControl Control)> _controls = [];

    private Task? _busy;

    public UiSnapshot? Snapshot(TimeSpan timeout) => Run(() => ReadControls(timeout), timeout);

    public UiActionResult SetValue(int controlId, string text) => Act(controlId, (e, c) => SetText(e, c, text));

    public UiActionResult Press(int controlId) => Act(controlId, PressNow);

    public UiActionResult Focus(int controlId) => Act(controlId, FocusNow);

    public UiActionResult SetChecked(int controlId, bool isChecked) => Act(controlId, (e, c) => Check(e, c, isChecked));

    public UiActionResult SelectOption(int controlId, string option) => Act(controlId, (e, c) => Choose(e, c, option));

    public bool? ShowsWebPage(TimeSpan timeout) => Run(FindWebPage, timeout)?.Value;

    /// <summary>The most elements looked at to find a page: it sits a few levels under the window, past the toolbars.</summary>
    private const int MaxVisitedForPage = 500;

    /// <summary>Pages in Safari, Chromium-based browsers, Firefox and web views are all AXWebArea elements.</summary>
    private static System.Runtime.CompilerServices.StrongBox<bool>? FindWebPage()
    {
        using var system = new CfObject(AXUIElementCreateSystemWide());
        if (system.IsNull) return null;
        AXUIElementSetMessagingTimeout(system.Handle, 0.25f);
        using var app = MacFocusReader.Copy(system.Handle, "AXFocusedApplication");
        if (app.IsNull || AXUIElementGetPid(app.Handle, out var pid) != AXSuccess) return null;
        MacWebContent.Enable(pid);
        using var focusedWindow = MacFocusReader.Copy(app.Handle, "AXFocusedWindow");
        using var mainWindow = focusedWindow.IsNull ? MacFocusReader.Copy(app.Handle, "AXMainWindow") : default;
        var window = focusedWindow.IsNull ? mainWindow.Handle : focusedWindow.Handle;
        if (window == IntPtr.Zero) return null;
        if (MacFocusReader.Bounds(window) is not { } frame) return null;

        // Breadth first: the page is near the top of the tree, and nothing inside it needs looking at.
        var queue = new Queue<(IntPtr Element, int Depth)>();
        queue.Enqueue((CFRetain(window), 0));
        var visited = 0;
        try
        {
            while (queue.Count > 0 && visited++ < MaxVisitedForPage)
            {
                var (element, depth) = queue.Dequeue();
                try
                {
                    if (MacFocusReader.String(element, "AXRole") == "AXWebArea" && MacFocusReader.Bounds(element) is { } page &&
                        WebPageWindows.Fills(page, frame))
                        return new(true);
                    if (depth >= 16) continue;
                    using var children = MacFocusReader.Copy(element, "AXChildren");
                    if (!IsType(children.Handle, CFArrayGetTypeID())) continue;
                    var count = Math.Min(CFArrayGetCount(children.Handle), 200);
                    for (var i = 0; i < count; i++)
                        if (CFArrayGetValueAtIndex(children.Handle, i) is var child && child != IntPtr.Zero) queue.Enqueue((CFRetain(child), depth + 1));
                }
                finally { CFRelease(element); }
            }
            return new(false);
        }
        finally
        {
            foreach (var (element, _) in queue) CFRelease(element);
        }
    }

    /// <summary>One call at a time, in the background, given up after the timeout (an application may not answer).</summary>
    private T? Run<T>(Func<T?> work, TimeSpan timeout) where T : class
    {
        if (!AXIsProcessTrusted()) return null;
        Task<T?> task;
        lock (_gate)
        {
            if (_busy is { IsCompleted: false }) return null;
            task = Task.Run(() => { lock (_work) return work(); });
            _busy = task;
        }
        try
        {
            if (task.Wait(timeout)) return task.Result;
            _logger.LogInformation("The active window did not describe its controls within {Ms:0} ms; using the screenshot only", timeout.TotalMilliseconds);
        }
        catch (AggregateException ex)
        {
            _logger.LogInformation(ex.InnerException, "Could not read the active window's controls; using the screenshot only");
        }
        return null;
    }

    private UiActionResult Act(int controlId, Func<IntPtr, UiControl, UiActionResult> action) =>
        Run(() =>
        {
            if (!_controls.TryGetValue(controlId, out var entry))
                return UiActionResult.Failed($"There is no control [{controlId}] in the latest list. Use a number from the newest list.");
            if (!entry.Control.IsEnabled) return UiActionResult.Failed($"[{controlId}] {Describe(entry.Control)} is disabled.");
            using var role = MacFocusReader.Copy(entry.Element, "AXRole");
            if (role.IsNull) return UiActionResult.Failed($"[{controlId}] is no longer on screen. Look at the new screenshot and control list.");
            return action(entry.Element, entry.Control);
        }, ActionTimeout)
        ?? UiActionResult.Failed(UiControlLists.NoAnswer(controlId));

    private UiSnapshot? ReadControls(TimeSpan timeout)
    {
        using var system = new CfObject(AXUIElementCreateSystemWide());
        if (system.IsNull) return null;
        AXUIElementSetMessagingTimeout(system.Handle, (float)Math.Clamp(timeout.TotalSeconds / 4, 0.1, 1));
        using var app = MacFocusReader.Copy(system.Handle, "AXFocusedApplication");
        if (app.IsNull || AXUIElementGetPid(app.Handle, out var pid) != AXSuccess) return null;
        MacWebContent.Enable(pid);
        using var focusedWindow = MacFocusReader.Copy(app.Handle, "AXFocusedWindow");
        using var mainWindow = focusedWindow.IsNull ? MacFocusReader.Copy(app.Handle, "AXMainWindow") : default;
        var window = focusedWindow.IsNull ? mainWindow.Handle : focusedWindow.Handle;
        if (window == IntPtr.Zero) return null;
        var frame = MacFocusReader.Bounds(window);

        var read = new List<(IntPtr Element, UiControl Control)>();
        var labels = new List<UiControlLists.Label>();
        var visited = 0;
        Walk(window, 0, ref visited, pid, frame, read, labels);

        var (kept, cut) = UiControlLists.Prepare(read.Select(r => r.Control).ToList(), labels, MaxControls);
        var byId = read.ToDictionary(r => r.Control.Id, r => r.Element);
        var controls = new Dictionary<int, (IntPtr, UiControl)>();
        foreach (var (readId, control) in kept) controls[control.Id] = (CFRetain(byId[readId]), control);
        foreach (var (element, _) in read) CFRelease(element);
        foreach (var (element, _) in _controls.Values) CFRelease(element);
        _controls = controls;
        return new UiSnapshot(MacFocusReader.String(window, "AXTitle") ?? "", pid, kept.Select(k => k.Control).ToList(), cut || visited > MaxVisited);
    }

    /// <summary>Collects the listed controls (each retained) and the texts that may label them.</summary>
    private static void Walk(IntPtr element, int depth, ref int visited, int pid, ScreenRect? frame,
        List<(IntPtr, UiControl)> read, List<UiControlLists.Label> labels)
    {
        if (++visited > MaxVisited || depth > 64) return;
        var role = MacFocusReader.String(element, "AXRole") ?? "";
        if (role is "AXScrollBar" or "AXMenuBar" or "AXMenu" or "AXGrowArea") return;
        var subrole = MacFocusReader.String(element, "AXSubrole") ?? "";
        var type = TypeOf(role, subrole);

        if (type is not null || role == "AXStaticText")
        {
            // Only what is inside the window: a page's fields scrolled out of view are left out.
            if (MacFocusReader.Bounds(element) is { } b && (frame is not { } f || Overlaps(b, f)))
            {
                if (type is null)
                {
                    var text = (MacFocusReader.String(element, "AXValue") ?? MacFocusReader.String(element, "AXTitle"))?.Trim();
                    if (!string.IsNullOrEmpty(text) && text.Length <= 80) labels.Add(new UiControlLists.Label(text, b));
                }
                else
                {
                    read.Add((CFRetain(element), Describe(element, read.Count + 1, type, role, subrole, b, pid)));
                }
            }
        }

        // A control's own parts (a field's text runs, a button's label, a pop-up's menu) are not listed.
        if (type is not null && type is not "Tab") return;
        using var children = MacFocusReader.Copy(element, "AXChildren");
        if (!IsType(children.Handle, CFArrayGetTypeID())) return;
        var count = Math.Min(CFArrayGetCount(children.Handle), 2000);
        for (var i = 0; i < count && visited <= MaxVisited; i++)
        {
            var child = CFArrayGetValueAtIndex(children.Handle, i); // held by the array
            if (child != IntPtr.Zero) Walk(child, depth + 1, ref visited, pid, frame, read, labels);
        }
    }

    private static bool Overlaps(ScreenRect a, ScreenRect b) =>
        a.Left < b.Left + b.Width && b.Left < a.Left + a.Width && a.Top < b.Top + b.Height && b.Top < a.Top + a.Height;

    private static string? TypeOf(string role, string subrole) => role switch
    {
        "AXButton" or "AXMenuButton" => "Button",
        "AXCheckBox" => "CheckBox", // also switches and toggles
        "AXRadioButton" => subrole == "AXTabButton" ? "Tab" : "RadioButton",
        "AXPopUpButton" or "AXComboBox" => "ComboBox",
        "AXTextField" or "AXSecureTextField" or "AXTextArea" => "Edit",
        "AXIncrementor" => "Spinner",
        "AXSlider" => "Slider",
        "AXLink" => "Link",
        "AXMenuItem" => "MenuItem",
        _ => null,
    };

    private static UiControl Describe(IntPtr element, int id, string type, string role, string subrole, ScreenRect bounds, int pid)
    {
        var password = role == "AXSecureTextField" || subrole == "AXSecureTextField";
        var name = MacFocusReader.String(element, "AXTitle");
        if (string.IsNullOrWhiteSpace(name)) name = MacFocusReader.String(element, "AXDescription");
        if (string.IsNullOrWhiteSpace(name)) name = TitleElementText(element);
        bool? isChecked = null;
        string? value = null;
        if (type is "CheckBox" or "RadioButton")
        {
            using var state = MacFocusReader.Copy(element, "AXValue");
            isChecked = ReadLong(state.Handle) is { } n ? n == 1 : null;
        }
        else if (!password && type is "Edit" or "ComboBox" or "Spinner" or "Slider")
        {
            value = MacFocusReader.Value(element);
        }
        using var enabledValue = MacFocusReader.Copy(element, "AXEnabled");
        using var focusedValue = MacFocusReader.Copy(element, "AXFocused");
        var settable = type is "Edit" or "ComboBox" && Settable(element, "AXValue");
        var abilities = UiControlAbilities.None;
        if (settable) abilities |= UiControlAbilities.SetValue;
        if (type is not "Edit" and not "Slider") abilities |= UiControlAbilities.Invoke;
        if (type is "CheckBox" or "RadioButton") abilities |= UiControlAbilities.Toggle;
        if (type is "Tab" or "RadioButton") abilities |= UiControlAbilities.Select;
        if (type == "ComboBox") abilities |= UiControlAbilities.ExpandCollapse;
        return new UiControl(
            Id: id,
            Type: type,
            Name: name?.Trim() ?? "",
            AutomationId: MacFocusReader.String(element, "AXIdentifier"),
            Value: value,
            IsPassword: password,
            IsEnabled: ReadBool(enabledValue.Handle) ?? true,
            IsReadOnly: type == "Edit" && !settable,
            HasFocus: ReadBool(focusedValue.Handle) ?? false,
            Checked: isChecked,
            Bounds: bounds,
            Abilities: abilities,
            ProcessId: pid);
    }

    /// <summary>The text of the label a field names as its title (AXTitleUIElement), as AppKit forms do.</summary>
    private static string? TitleElementText(IntPtr element)
    {
        using var title = MacFocusReader.Copy(element, "AXTitleUIElement");
        if (title.IsNull) return null;
        return MacFocusReader.String(title.Handle, "AXValue") ?? MacFocusReader.String(title.Handle, "AXTitle");
    }

    private static bool Settable(IntPtr element, string attribute)
    {
        using var name = new CfString(attribute);
        return AXUIElementIsAttributeSettable(element, name.Handle, out var settable) == AXSuccess && settable;
    }

    private static bool Perform(IntPtr element, string action)
    {
        using var name = new CfString(action);
        return AXUIElementPerformAction(element, name.Handle) == AXSuccess;
    }

    private static UiActionResult SetText(IntPtr element, UiControl control, string text)
    {
        if (control.IsReadOnly || !Settable(element, "AXValue")) return UiActionResult.NotSupported($"[{control.Id}] cannot take a value directly.");
        int result;
        using (var name = new CfString("AXValue"))
        using (var value = new CfString(text))
            result = AXUIElementSetAttributeValue(element, name.Handle, value.Handle);
        if (result != AXSuccess) return UiActionResult.NotSupported($"[{control.Id}] did not accept the value directly.");
        if (control.IsPassword) return UiActionResult.Done($"Set [{control.Id}] {Describe(control)}");
        var now = MacFocusReader.Value(element) ?? "";
        if (now.Length == 0 && text.Length > 0) return UiActionResult.NotSupported($"[{control.Id}] did not accept the value directly.");
        return UiActionResult.Done(now == text
            ? $"Set [{control.Id}] {Describe(control)}"
            : $"Set [{control.Id}] {Describe(control)}; it now shows \"{Shorten(now)}\"", now);
    }

    private static UiActionResult FocusNow(IntPtr element, UiControl control)
    {
        if (!Settable(element, "AXFocused")) return UiActionResult.NotSupported($"[{control.Id}] cannot be given the focus directly.");
        int result;
        using (var name = new CfString("AXFocused"))
            result = AXUIElementSetAttributeValue(element, name.Handle, CFBoolean(true));
        if (result != AXSuccess) return UiActionResult.NotSupported($"[{control.Id}] did not take the focus.");
        // Applications report the focus a moment after taking it.
        for (var i = 0; i < 10; i++)
        {
            using (var focused = MacFocusReader.Copy(element, "AXFocused"))
                if (ReadBool(focused.Handle) == true) return UiActionResult.Done($"Focused [{control.Id}] {Describe(control)}");
            Thread.Sleep(30);
        }
        return UiActionResult.NotSupported($"[{control.Id}] did not take the focus.");
    }

    private static UiActionResult PressNow(IntPtr element, UiControl control) =>
        Perform(element, "AXPress")
            ? UiActionResult.Done($"Pressed [{control.Id}] {Describe(control)}")
            : UiActionResult.NotSupported($"[{control.Id}] cannot be pressed through the Accessibility API.");

    private static bool? IsChecked(IntPtr element)
    {
        using var state = MacFocusReader.Copy(element, "AXValue");
        return ReadLong(state.Handle) is { } n ? n == 1 : null;
    }

    private static UiActionResult Check(IntPtr element, UiControl control, bool on)
    {
        if (IsChecked(element) == on) return UiActionResult.Done($"[{control.Id}] {Describe(control)} is already {(on ? "checked" : "unchecked")}");
        if (!on && control.Type == "RadioButton")
            return UiActionResult.Failed($"[{control.Id}] is a radio button: choose another one of its group instead.");
        if (!Perform(element, "AXPress")) return UiActionResult.NotSupported($"[{control.Id}] cannot be checked through the Accessibility API.");
        // Browsers report the new state a moment after the click.
        for (var i = 0; i < 10; i++)
        {
            if (IsChecked(element) == on) return UiActionResult.Done($"{(on ? "Checked" : "Unchecked")} [{control.Id}] {Describe(control)}");
            Thread.Sleep(50);
        }
        return UiActionResult.Failed($"[{control.Id}] {Describe(control)} did not change to {(on ? "checked" : "unchecked")}.");
    }

    /// <summary>Chooses a pop-up's or combo box's entry by its text: from its menu or list, opened if need be.</summary>
    private static UiActionResult Choose(IntPtr element, UiControl control, string option)
    {
        var wanted = option.Trim();
        var entries = Entries(element);
        var opened = false;
        if (entries.Count == 0 && Perform(element, "AXPress"))
        {
            opened = true;
            for (var i = 0; i < 20 && entries.Count == 0; i++)
            {
                Thread.Sleep(50);
                entries = Entries(element);
            }
        }
        try
        {
            var match = entries.FirstOrDefault(e => string.Equals(e.Name, wanted, StringComparison.OrdinalIgnoreCase));
            if (match.Element == IntPtr.Zero && entries.Where(e => e.Name.Contains(wanted, StringComparison.OrdinalIgnoreCase)).ToList() is { Count: 1 } one)
                match = one[0];
            if (match.Element != IntPtr.Zero && Perform(match.Element, "AXPress"))
                return UiActionResult.Done($"Chose \"{Shorten(match.Name)}\" in [{control.Id}] {Describe(control)}");
            if (opened) CloseMenu(element);
            if (match.Element != IntPtr.Zero)
                return UiActionResult.NotSupported($"The entry \"{Shorten(match.Name)}\" cannot be chosen through the Accessibility API.");
            // A combo box that takes typed text.
            if (control.Abilities.HasFlag(UiControlAbilities.SetValue) && SetText(element, control, option) is { Success: true } typed) return typed;
            return entries.Count == 0
                ? UiActionResult.NotSupported($"[{control.Id}] does not list its entries through the Accessibility API.")
                : UiActionResult.Failed($"[{control.Id}] has no entry \"{Shorten(option)}\". Entries: " +
                                        string.Join(", ", entries.Take(12).Select(e => $"\"{Shorten(e.Name)}\"")) + ".");
        }
        finally
        {
            foreach (var e in entries) CFRelease(e.Element);
        }
    }

    /// <summary>The menu items or list rows under a pop-up or combo box, each retained, with their text.</summary>
    private static List<(IntPtr Element, string Name)> Entries(IntPtr element)
    {
        var entries = new List<(IntPtr, string)>();
        Collect(element, 0, entries);
        return entries;

        static void Collect(IntPtr parent, int depth, List<(IntPtr, string)> into)
        {
            if (depth > 4 || into.Count > 500) return;
            using var children = MacFocusReader.Copy(parent, "AXChildren");
            if (!IsType(children.Handle, CFArrayGetTypeID())) return;
            for (nint i = 0, n = CFArrayGetCount(children.Handle); i < n && i < 1000; i++)
            {
                var child = CFArrayGetValueAtIndex(children.Handle, i);
                if (child == IntPtr.Zero) continue;
                var role = MacFocusReader.String(child, "AXRole");
                if (role == "AXMenuItem" || role == "AXStaticText" && depth > 0)
                {
                    var name = (MacFocusReader.String(child, "AXTitle") ?? MacFocusReader.String(child, "AXValue"))?.Trim();
                    if (!string.IsNullOrEmpty(name)) into.Add((CFRetain(child), name));
                    continue;
                }
                Collect(child, depth + 1, into);
            }
        }
    }

    /// <summary>Closes a menu FlowDesk opened and found nothing in.</summary>
    private static void CloseMenu(IntPtr element)
    {
        using var children = MacFocusReader.Copy(element, "AXChildren");
        if (!IsType(children.Handle, CFArrayGetTypeID())) return;
        for (nint i = 0, n = CFArrayGetCount(children.Handle); i < n; i++)
        {
            var child = CFArrayGetValueAtIndex(children.Handle, i);
            if (child != IntPtr.Zero && MacFocusReader.String(child, "AXRole") == "AXMenu") Perform(child, "AXCancel");
        }
    }

    private static string Describe(UiControl control) =>
        control.Name.Length > 0 ? $"{control.Type} \"{Shorten(control.Name)}\"" : control.Type;

    private static string Shorten(string text) => text.Length <= 60 ? text : text[..60] + "…";
}
