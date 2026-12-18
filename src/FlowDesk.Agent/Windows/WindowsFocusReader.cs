using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Interop.UIAutomationClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowDesk.Agent.Windows;

/// <summary>
/// Reads the control that has the keyboard focus through Windows UI Automation, in any application that supports
/// it (Win32, WinForms, WPF, UWP, Office, browsers, Java with the access bridge): its kind, name, value, and for a
/// cell in a grid or spreadsheet its row and column. Every read has a time limit, because a busy application can
/// block UI Automation.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsFocusReader : IFocusReader
{
    // Property IDs from UIAutomationClient.h (checked against the interop assembly).
    private const int BoundingRectangle = 30001, ProcessId = 30002, LocalizedControlType = 30004, Name = 30005,
        IsPassword = 30019, IsGridItemAvailable = 30029, IsValueAvailable = 30043, ValueValue = 30045,
        GridItemRow = 30064, GridItemColumn = 30065, LegacyValue = 30093, IsTextPatternAvailable = 30040,
        ControlType = 30003, FrameworkId = 30024, ValueIsReadOnly = 30046;
    private const int DocumentType = 50030;
    private const int TextPatternId = 10014;

    /// <summary>A document's text is read up to this length, as on Linux: the model sees 200 characters at most.</summary>
    private const int MaxTextRead = 1000;

    private static readonly int[] CachedProperties =
    [
        BoundingRectangle, ProcessId, LocalizedControlType, Name, IsPassword, IsGridItemAvailable,
        IsValueAvailable, ValueValue, GridItemRow, GridItemColumn, LegacyValue, IsTextPatternAvailable,
        ControlType, FrameworkId, ValueIsReadOnly,
    ];

    private readonly ILogger _logger;
    private readonly Lazy<IUIAutomation?> _automation;

    public WindowsFocusReader(ILogger<WindowsFocusReader>? logger = null)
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
            _logger.LogInformation(ex, "UI Automation is not available, so FlowDesk cannot report the keyboard focus");
            return null;
        }
    }

    private Task<FocusedControl?>? _last;

    public FocusedControl? Read(TimeSpan timeout)
    {
        // One read at a time: if the last one is still stuck on an application that does not answer, skip this one.
        if (_last is { IsCompleted: false }) return null;
        var work = _last = Task.Run(ReadNow);
        try
        {
            if (work.Wait(timeout)) return work.Result;
            _logger.LogDebug("The focused control did not answer within {Ms:0} ms", timeout.TotalMilliseconds);
        }
        catch (AggregateException ex)
        {
            _logger.LogDebug(ex.InnerException, "Could not read the focused control");
        }
        return null;
    }

    private FocusedControl? ReadNow()
    {
        if (_automation.Value is not { } automation) return null;
        var cache = automation.CreateCacheRequest();
        foreach (var property in CachedProperties) cache.AddProperty(property);
        cache.TreeScope = TreeScope.TreeScope_Element;

        var element = automation.GetFocusedElementBuildCache(cache);
        if (element is null) return null;

        var password = element.GetCachedPropertyValue(IsPassword) is true;
        string? value = null;
        if (!password)
        {
            if (element.GetCachedPropertyValue(IsValueAvailable) is true)
                value = element.GetCachedPropertyValue(ValueValue) as string;
            // Older controls give their value through the MSAA bridge only.
            if (string.IsNullOrEmpty(value) && element.GetCachedPropertyValue(LegacyValue) is string legacy && legacy.Length > 0)
                value = legacy;
            // Document editors (Notepad, Word, WordPad and other rich text) give their text through the text pattern only.
            if (string.IsNullOrEmpty(value) && element.GetCachedPropertyValue(IsTextPatternAvailable) is true)
                value = DocumentText(element) ?? value;
        }

        int? row = null, column = null;
        if (element.GetCachedPropertyValue(IsGridItemAvailable) is true &&
            element.GetCachedPropertyValue(GridItemRow) is int r && element.GetCachedPropertyValue(GridItemColumn) is int c)
            (row, column) = (r, c);

        var rect = element.CachedBoundingRectangle;
        var bounds = new ScreenRect(rect.left, rect.top, rect.right - rect.left, rect.bottom - rect.top);
        var role = element.GetCachedPropertyValue(LocalizedControlType) as string;
        // A browser's page itself (Chromium's Edge and Chrome, Firefox) is a read-only document whose value is its address.
        var webPage = element.GetCachedPropertyValue(ControlType) is DocumentType &&
                      (WebPage.IsAddress(value) || (element.GetCachedPropertyValue(FrameworkId) is "Chrome" or "Gecko" &&
                                                    element.GetCachedPropertyValue(ValueIsReadOnly) is true));
        return new FocusedControl(
            ProcessId: element.CachedProcessId,
            Role: string.IsNullOrWhiteSpace(role) ? "control" : role.Trim(),
            Name: element.CachedName?.Trim() ?? "",
            Value: value,
            IsPassword: password,
            Row: row,
            Column: column,
            Bounds: bounds.IsEmpty ? null : bounds,
            IsWebPage: webPage);
    }

    private string? DocumentText(IUIAutomationElement element)
    {
        try
        {
            if (element.GetCurrentPattern(TextPatternId) is not IUIAutomationTextPattern pattern) return null;
            // Rich text ends its last paragraph with a line break of its own; an empty document reads as "".
            return pattern.DocumentRange?.GetText(MaxTextRead)?.TrimEnd('\r');
        }
        catch (COMException ex)
        {
            _logger.LogDebug(ex, "Could not read the focused document's text");
            return null;
        }
    }
}
