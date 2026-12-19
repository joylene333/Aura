using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Interop.UIAutomationClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowDesk.Agent.Windows;

/// <summary>
/// Reads and operates the foreground window's controls through Windows UI Automation, the
/// accessibility interface that Win32, WinForms, WPF and most other Windows UI frameworks provide.
/// </summary>
/// <remarks>
/// The whole control list is read in one cross-process call (FindAllBuildCache), and every call has
/// a time limit, because a busy or hung application can block UI Automation indefinitely.
/// </remarks>
[SupportedOSPlatform("windows")]
public sealed class WindowsUiAutomation : IUiAutomation
{
    public const int MaxControls = 150;

    /// <summary>The most controls looked at in a window, before the fields are put first and the list is cut to <see cref="MaxControls"/>.</summary>
    private const int MaxRead = 1500;
    private static readonly TimeSpan ActionTimeout = TimeSpan.FromSeconds(3);

    // Property, pattern and control type IDs from UIAutomationClient.h (checked against the interop assembly).
    private const int BoundingRectangle = 30001, ProcessId = 30002, ControlType = 30003, Name = 30005, HasKeyboardFocus = 30008,
        IsEnabled = 30010, AutomationId = 30011, IsPassword = 30019, IsOffscreen = 30022,
        IsExpandCollapseAvailable = 30028, IsInvokeAvailable = 30031, IsSelectionItemAvailable = 30036,
        IsToggleAvailable = 30041, IsValueAvailable = 30043, ValueValue = 30045, ValueIsReadOnly = 30046, ToggleStateProperty = 30086;
    private const int InvokePattern = 10000, ValuePattern = 10002, ExpandCollapsePattern = 10005, SelectionItemPattern = 10010, TogglePattern = 10015;
    private const int ListItemType = 50007, TextType = 50020;

    private static readonly Dictionary<int, string> ListedTypes = new()
    {
        [50000] = "Button", [50002] = "CheckBox", [50003] = "ComboBox", [50004] = "Edit", [50005] = "Link",
        [50007] = "ListItem", [50011] = "MenuItem", [50013] = "RadioButton", [50015] = "Slider", [50016] = "Spinner",
        [50019] = "Tab", [50024] = "TreeItem", [50029] = "DataItem", [50030] = "Document", [50031] = "SplitButton",
        [50035] = "ColumnHeader",
    };

    private static readonly int[] CachedProperties =
    [
        BoundingRectangle, ProcessId, ControlType, Name, HasKeyboardFocus, IsEnabled, AutomationId, IsPassword,
        IsExpandCollapseAvailable, IsInvokeAvailable, IsSelectionItemAvailable, IsToggleAvailable, IsValueAvailable,
        ValueValue, ValueIsReadOnly, ToggleStateProperty,
    ];

    // COM error codes UI Automation returns.
    private const int ElementNotEnabled = unchecked((int)0x80040200), ElementNotAvailable = unchecked((int)0x80040201),
        NotSupported = unchecked((int)0x80040204), InvalidOperation = unchecked((int)0x80131509);

    private readonly ILogger _logger;
    private readonly Lazy<IUIAutomation?> _automation;
    private readonly Lock _gate = new();
    private Dictionary<int, (IUIAutomationElement Element, UiControl Control)> _elements = [];

    public WindowsUiAutomation(ILogger<WindowsUiAutomation>? logger = null)
    {
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _automation = new Lazy<IUIAutomation?>(Create);
    }

    private IUIAutomation? Create()
    {
        try { return new CUIAutomation8(); }
        catch (COMException) { /* before Windows 8: fall back to the original interface */ }
        try { return new CUIAutomation(); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "UI Automation is not available; FlowDesk will use the screen only");
            return null;
        }
    }

    // ---- reading -------------------------------------------------------------------------------

    public UiSnapshot? Snapshot(TimeSpan timeout)
    {
        var work = Task.Run(Read);
        try
        {
            if (work.Wait(timeout)) return work.Result;
            _logger.LogInformation("The active window did not describe its controls within {Ms:0} ms; using the screenshot only", timeout.TotalMilliseconds);
        }
        catch (AggregateException ex)
        {
            _logger.LogInformation(ex.InnerException, "Could not read the active window's controls; using the screenshot only");
        }
        lock (_gate) _elements = [];
        return null;
    }

    // ---- is it a web page? -----------------------------------------------------------------------------

    private const int FrameworkId = 30024, DocumentType = 50030;

    public bool? ShowsWebPage(TimeSpan timeout)
    {
        var work = Task.Run(FindWebPage);
        try
        {
            if (work.Wait(timeout)) return work.Result;
            _logger.LogDebug("The active window did not say within {Ms:0} ms whether it shows a web page", timeout.TotalMilliseconds);
        }
        catch (AggregateException ex)
        {
            _logger.LogDebug(ex.InnerException, "Could not tell whether the active window shows a web page");
        }
        return null;
    }

    /// <summary>
    /// A page of a Chromium-based browser or web view (Edge, Chrome, Brave, Opera, WebView2 and Electron apps) or of
    /// Firefox is a document whose framework is "Chrome" or "Gecko"; documents of Word, Notepad and the like are not.
    /// </summary>
    private bool? FindWebPage()
    {
        if (_automation.Value is not { } automation) return null;
        var window = GetForegroundWindow();
        if (window == IntPtr.Zero) return null;
        var root = automation.ElementFromHandle(window);
        var condition = automation.CreateAndCondition(
            automation.CreatePropertyCondition(ControlType, DocumentType),
            automation.CreateOrCondition(automation.CreatePropertyCondition(FrameworkId, "Chrome"), automation.CreatePropertyCondition(FrameworkId, "Gecko")));
        if (root.FindFirst(TreeScope.TreeScope_Descendants, condition) is not { } page) return false;
        return WebPageWindows.Fills(Rect(page.CurrentBoundingRectangle), Rect(root.CurrentBoundingRectangle));

        static ScreenRect Rect(tagRECT r) => new(r.left, r.top, r.right - r.left, r.bottom - r.top);
    }

    private UiSnapshot? Read()
    {
        if (_automation.Value is not { } automation) return null;
        var window = GetForegroundWindow();
        if (window == IntPtr.Zero) return null;

        var root = automation.ElementFromHandle(window);
        var cache = automation.CreateCacheRequest();
        foreach (var property in CachedProperties) cache.AddProperty(property);
        cache.TreeScope = TreeScope.TreeScope_Element;
        var condition = automation.CreateAndCondition(automation.ControlViewCondition, automation.CreatePropertyCondition(IsOffscreen, false));
        var found = root.FindAllBuildCache(TreeScope.TreeScope_Descendants, condition, cache);

        var controls = new List<UiControl>();
        var read = new Dictionary<int, IUIAutomationElement>();
        var labels = new List<UiControlLists.Label>();
        var truncated = false;
        for (var i = 0; i < found.Length; i++)
        {
            var element = found.GetElement(i);
            var r = element.CachedBoundingRectangle;
            var bounds = new ScreenRect(r.left, r.top, r.right - r.left, r.bottom - r.top);
            if (bounds.IsEmpty) continue;
            // Texts on screen are not listed, but name the fields next to them that have no name of their own.
            if (element.CachedControlType == TextType)
            {
                if (element.CachedName is { Length: > 0 } text) labels.Add(new UiControlLists.Label(text, bounds));
                continue;
            }
            if (!ListedTypes.TryGetValue(element.CachedControlType, out var type)) continue;
            if (controls.Count >= MaxRead) { truncated = true; break; }

            var abilities = UiControlAbilities.None;
            if (Flag(element, IsValueAvailable)) abilities |= UiControlAbilities.SetValue;
            if (Flag(element, IsInvokeAvailable)) abilities |= UiControlAbilities.Invoke;
            if (Flag(element, IsToggleAvailable)) abilities |= UiControlAbilities.Toggle;
            if (Flag(element, IsSelectionItemAvailable)) abilities |= UiControlAbilities.Select;
            if (Flag(element, IsExpandCollapseAvailable)) abilities |= UiControlAbilities.ExpandCollapse;

            var password = element.CachedIsPassword != 0;
            var control = new UiControl(
                Id: i + 1,
                Type: type,
                Name: element.CachedName?.Trim() ?? "",
                AutomationId: NullIfEmpty(element.CachedAutomationId),
                Value: password || !abilities.HasFlag(UiControlAbilities.SetValue) ? null : element.GetCachedPropertyValue(ValueValue) as string,
                IsPassword: password,
                IsEnabled: element.CachedIsEnabled != 0,
                IsReadOnly: Flag(element, ValueIsReadOnly),
                HasFocus: element.CachedHasKeyboardFocus != 0,
                Checked: abilities.HasFlag(UiControlAbilities.Toggle) && element.GetCachedPropertyValue(ToggleStateProperty) is int state && state is 0 or 1
                    ? state == 1 : null,
                Bounds: bounds,
                Abilities: abilities,
                ProcessId: element.CachedProcessId);
            controls.Add(control);
            read[control.Id] = element;
        }

        // Fields first when there are too many, then numbered as listed; each number keeps its element.
        var (kept, cut) = UiControlLists.Prepare(controls, labels, MaxControls);
        var elements = kept.ToDictionary(k => k.Control.Id, k => (read[k.ReadId], k.Control));

        lock (_gate) _elements = elements;
        return new UiSnapshot(root.CurrentName ?? "", root.CurrentProcessId, kept.Select(k => k.Control).ToList(), truncated || cut);
    }

    private static bool Flag(IUIAutomationElement element, int property) =>
        element.GetCachedPropertyValue(property) is bool value && value;

    private static string? NullIfEmpty(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;

    // ---- acting --------------------------------------------------------------------------------

    public UiActionResult SetValue(int controlId, string text) => Act(controlId, (element, control) =>
    {
        if (element.GetCurrentPattern(ValuePattern) is not IUIAutomationValuePattern value)
            return UiActionResult.NotSupported($"[{controlId}] cannot take a value directly.");
        if (value.CurrentIsReadOnly != 0)
            return UiActionResult.Failed($"[{controlId}] {Describe(control)} is read-only.");

        value.SetValue(text);
        // A password field's value is never read back.
        if (control.IsPassword) return UiActionResult.Done($"Set [{controlId}] {Describe(control)}");
        var now = value.CurrentValue ?? "";
        // A field that ignores the value (some older controls only react to keystrokes) gets typed into instead.
        if (now.Length == 0 && text.Length > 0)
            return UiActionResult.NotSupported($"[{controlId}] did not accept the value directly.");
        return UiActionResult.Done(now == text
            ? $"Set [{controlId}] {Describe(control)}"
            : $"Set [{controlId}] {Describe(control)}; it now shows \"{Shorten(now)}\"", now);
    });

    public UiActionResult Focus(int controlId) => Act(controlId, (element, control) =>
    {
        element.SetFocus();
        // Applications report the focus a moment after taking it.
        for (var i = 0; i < 10; i++)
        {
            if (element.CurrentHasKeyboardFocus != 0) return UiActionResult.Done($"Focused [{controlId}] {Describe(control)}");
            Thread.Sleep(30);
        }
        return UiActionResult.NotSupported($"[{controlId}] did not take the focus.");
    });

    public UiActionResult Press(int controlId) => Act(controlId, (element, control) =>
    {
        if (element.GetCurrentPattern(InvokePattern) is IUIAutomationInvokePattern invoke)
        {
            invoke.Invoke();
            return UiActionResult.Done($"Pressed [{controlId}] {Describe(control)}");
        }
        if (element.GetCurrentPattern(SelectionItemPattern) is IUIAutomationSelectionItemPattern item)
        {
            item.Select();
            return UiActionResult.Done($"Selected [{controlId}] {Describe(control)}");
        }
        if (element.GetCurrentPattern(TogglePattern) is IUIAutomationTogglePattern toggle)
        {
            toggle.Toggle();
            return UiActionResult.Done($"Toggled [{controlId}] {Describe(control)}");
        }
        if (element.GetCurrentPattern(ExpandCollapsePattern) is IUIAutomationExpandCollapsePattern expand)
        {
            var open = expand.CurrentExpandCollapseState == ExpandCollapseState.ExpandCollapseState_Collapsed;
            if (open) expand.Expand(); else expand.Collapse();
            return UiActionResult.Done($"{(open ? "Opened" : "Closed")} [{controlId}] {Describe(control)}");
        }
        return UiActionResult.NotSupported($"[{controlId}] cannot be pressed through UI Automation.");
    });

    public UiActionResult SetChecked(int controlId, bool isChecked) => Act(controlId, (element, control) =>
    {
        if (element.GetCurrentPattern(TogglePattern) is IUIAutomationTogglePattern toggle)
        {
            var want = isChecked ? ToggleState.ToggleState_On : ToggleState.ToggleState_Off;
            for (var i = 0; i < 3 && toggle.CurrentToggleState != want; i++) toggle.Toggle(); // three-state boxes may need two toggles
            return toggle.CurrentToggleState == want
                ? UiActionResult.Done($"{(isChecked ? "Checked" : "Unchecked")} [{controlId}] {Describe(control)}")
                : UiActionResult.Failed($"[{controlId}] {Describe(control)} did not change to {(isChecked ? "checked" : "unchecked")}.");
        }
        if (isChecked && element.GetCurrentPattern(SelectionItemPattern) is IUIAutomationSelectionItemPattern item)
        {
            item.Select(); // radio buttons
            return UiActionResult.Done($"Selected [{controlId}] {Describe(control)}");
        }
        return UiActionResult.NotSupported($"[{controlId}] cannot be checked through UI Automation.");
    });

    public UiActionResult SelectOption(int controlId, string option) => Act(controlId, (element, control) =>
    {
        var expand = element.GetCurrentPattern(ExpandCollapsePattern) as IUIAutomationExpandCollapsePattern;
        try
        {
            if (expand?.CurrentExpandCollapseState == ExpandCollapseState.ExpandCollapseState_Collapsed)
            {
                expand.Expand();
                Thread.Sleep(300); // let the list fill
            }

            var automation = _automation.Value!;
            var items = element.FindAll(TreeScope.TreeScope_Descendants, automation.CreatePropertyCondition(ControlType, ListItemType));
            var candidates = Enumerable.Range(0, items.Length).Select(i => items.GetElement(i)).Select(e => (Element: e, Name: e.CurrentName?.Trim() ?? "")).ToList();
            var match = candidates.FirstOrDefault(c => string.Equals(c.Name, option.Trim(), StringComparison.OrdinalIgnoreCase));
            if (match.Element is null)
            {
                var partial = candidates.Where(c => c.Name.Contains(option.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
                if (partial.Count == 1) match = partial[0];
                else if (partial.Count > 1)
                    return UiActionResult.Failed($"\"{Shorten(option)}\" matches several entries of [{controlId}]: {string.Join(", ", partial.Take(8).Select(p => $"\"{Shorten(p.Name)}\""))}.");
            }

            if (match.Element is not null)
            {
                if (match.Element.GetCurrentPattern(SelectionItemPattern) is IUIAutomationSelectionItemPattern item) item.Select();
                else if (match.Element.GetCurrentPattern(InvokePattern) is IUIAutomationInvokePattern invoke) invoke.Invoke();
                else return UiActionResult.NotSupported($"The entry \"{Shorten(match.Name)}\" cannot be selected through UI Automation.");
                return UiActionResult.Done($"Chose \"{Shorten(match.Name)}\" in [{controlId}] {Describe(control)}");
            }

            // Editable drop-downs without list items take the text as their value.
            if (element.GetCurrentPattern(ValuePattern) is IUIAutomationValuePattern value && value.CurrentIsReadOnly == 0)
            {
                value.SetValue(option);
                return UiActionResult.Done($"Set [{controlId}] {Describe(control)} to the given entry");
            }

            return candidates.Count == 0
                ? UiActionResult.NotSupported($"[{controlId}] does not list its entries through UI Automation.")
                : UiActionResult.Failed($"[{controlId}] has no entry \"{Shorten(option)}\". Entries: {string.Join(", ", candidates.Take(12).Select(c => $"\"{Shorten(c.Name)}\""))}.");
        }
        finally
        {
            try { if (expand?.CurrentExpandCollapseState == ExpandCollapseState.ExpandCollapseState_Expanded) expand.Collapse(); }
            catch (COMException) { /* the list closed by itself */ }
        }
    });

    /// <summary>
    /// Runs an action on a control from the latest snapshot, with a time limit: pressing a button that
    /// opens a modal dialog can block UI Automation until the dialog closes.
    /// </summary>
    private UiActionResult Act(int controlId, Func<IUIAutomationElement, UiControl, UiActionResult> action)
    {
        (IUIAutomationElement Element, UiControl Control) entry;
        lock (_gate)
        {
            if (!_elements.TryGetValue(controlId, out entry))
                return UiActionResult.Failed($"There is no control [{controlId}] in the latest list. Use a number from the newest list.");
        }
        if (!entry.Control.IsEnabled)
            return UiActionResult.Failed($"[{controlId}] {Describe(entry.Control)} is disabled.");

        var work = Task.Run(() => Run(controlId, entry.Element, entry.Control, action));
        try
        {
            return work.Wait(ActionTimeout)
                ? work.Result
                : UiActionResult.Done($"Acted on [{controlId}] {Describe(entry.Control)}; the application is still busy (it may be showing a dialog)");
        }
        catch (AggregateException ex)
        {
            _logger.LogWarning(ex.InnerException, "UI Automation action on control {ControlId} failed", controlId);
            return UiActionResult.Failed($"[{controlId}] could not be operated: {ex.InnerException?.Message}");
        }
    }

    private UiActionResult Run(int controlId, IUIAutomationElement element, UiControl control,
        Func<IUIAutomationElement, UiControl, UiActionResult> action)
    {
        try
        {
            return action(element, control);
        }
        catch (COMException ex) when (ex.HResult == ElementNotAvailable)
        {
            return UiActionResult.Failed($"[{controlId}] is no longer on screen. Look at the new screenshot and control list.");
        }
        catch (COMException ex) when (ex.HResult == ElementNotEnabled)
        {
            return UiActionResult.Failed($"[{controlId}] {Describe(control)} is disabled.");
        }
        catch (COMException ex) when (ex.HResult is NotSupported or InvalidOperation)
        {
            return UiActionResult.NotSupported($"[{controlId}] refused the action through UI Automation.");
        }
    }

    private static string Describe(UiControl control) =>
        control.Name.Length > 0 ? $"{control.Type} \"{Shorten(control.Name)}\"" : control.Type;

    private static string Shorten(string text) => text.Length <= 60 ? text : text[..60] + "…";

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
}
