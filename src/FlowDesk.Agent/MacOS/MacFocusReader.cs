using System.Globalization;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using static FlowDesk.Agent.MacOS.MacNative;

namespace FlowDesk.Agent.MacOS;

/// <summary>
/// Reads the control that has the keyboard focus through the macOS Accessibility API, in any application that
/// supports it (AppKit and SwiftUI apps, Office, iWork, browsers, Java and Electron apps): its kind, name, value,
/// and for a cell in a table or spreadsheet its row and column. It needs the Accessibility permission FlowDesk
/// already asks for to operate the computer; without it, nothing is reported.
/// </summary>
[SupportedOSPlatform("macos")]
public sealed class MacFocusReader(ILogger<MacFocusReader>? logger = null) : IFocusReader
{
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    private Task<FocusedControl?>? _last;

    public FocusedControl? Read(TimeSpan timeout)
    {
        if (!AXIsProcessTrusted()) return null;
        // One read at a time: if the last one is still stuck on an application that does not answer, skip this one.
        if (_last is { IsCompleted: false }) return null;
        var work = _last = Task.Run(() => ReadNow(timeout));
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

    private static FocusedControl? ReadNow(TimeSpan timeout)
    {
        using var system = new CfObject(AXUIElementCreateSystemWide());
        if (system.IsNull) return null;
        // An application that does not answer would otherwise hold each call for the system's default of six seconds.
        AXUIElementSetMessagingTimeout(system.Handle, (float)Math.Max(0.1, timeout.TotalSeconds));

        using var focused = Copy(system.Handle, "AXFocusedUIElement");
        if (focused.IsNull || AXUIElementGetPid(focused.Handle, out var pid) != AXSuccess) return null;
        MacWebContent.Enable(pid);

        // A table or spreadsheet can keep the focus itself and mark one cell as selected.
        using var cell = SelectedCell(focused.Handle);
        var element = cell.IsNull ? focused.Handle : cell.Handle;

        var role = String(element, "AXRole") ?? "";
        var subrole = String(element, "AXSubrole") ?? "";
        var password = role == "AXSecureTextField" || subrole == "AXSecureTextField";
        var roleText = String(element, "AXRoleDescription");
        if (string.IsNullOrWhiteSpace(roleText)) roleText = role.StartsWith("AX", StringComparison.Ordinal) ? role[2..] : role;

        var name = String(element, "AXTitle");
        if (string.IsNullOrWhiteSpace(name)) name = String(element, "AXDescription");

        var (row, column) = (Index(element, "AXRowIndexRange"), Index(element, "AXColumnIndexRange"));
        return new FocusedControl(
            ProcessId: pid,
            Role: string.IsNullOrWhiteSpace(roleText) ? "control" : roleText.Trim(),
            Name: name?.Trim() ?? "",
            Value: password ? null : Value(element),
            IsPassword: password,
            Row: row is not null && column is not null ? row : null,
            Column: row is not null && column is not null ? column : null,
            Bounds: Bounds(element),
            // The page itself (Safari, Chrome, Edge, Firefox): a click on a label or the background leaves the focus there.
            IsWebPage: role == "AXWebArea");
    }

    /// <summary>The single selected cell of a focused table, if that is what has the focus.</summary>
    private static CfObject SelectedCell(IntPtr element)
    {
        using var cells = Copy(element, "AXSelectedCells");
        if (!IsType(cells.Handle, CFArrayGetTypeID()) || CFArrayGetCount(cells.Handle) != 1) return default;
        var cell = CFArrayGetValueAtIndex(cells.Handle, 0);
        // Held by the array only: retain it so it outlives the array.
        return cell == IntPtr.Zero ? default : new CfObject(CFRetain(cell));
    }

    internal static CfObject Copy(IntPtr element, string attribute)
    {
        using var name = new CfString(attribute);
        return AXUIElementCopyAttributeValue(element, name.Handle, out var value) == AXSuccess ? new CfObject(value) : default;
    }

    internal static string? String(IntPtr element, string attribute)
    {
        using var value = Copy(element, attribute);
        return ReadString(value.Handle);
    }

    internal static string? Value(IntPtr element)
    {
        using var value = Copy(element, "AXValue");
        if (value.IsNull) return null;
        if (ReadString(value.Handle) is { } text) return text;
        if (IsType(value.Handle, CFNumberGetTypeID()))
            return ReadDouble(value.Handle)?.ToString("G15", CultureInfo.InvariantCulture);
        return null; // check states, AXValue structs and other objects are not a value to show
    }

    private static int? Index(IntPtr element, string attribute)
    {
        using var value = Copy(element, attribute);
        return IsType(value.Handle, AXValueGetTypeID()) && AXValueGetValue(value.Handle, AXValueCFRange, out CFRange range) && range.Location >= 0
            ? (int)range.Location
            : null;
    }

    /// <summary>Where the control is, in pixels of the main display (the Accessibility API uses points).</summary>
    internal static ScreenRect? Bounds(IntPtr element)
    {
        using var position = Copy(element, "AXPosition");
        using var size = Copy(element, "AXSize");
        if (!IsType(position.Handle, AXValueGetTypeID()) || !IsType(size.Handle, AXValueGetTypeID())) return null;
        if (!AXValueGetValue(position.Handle, AXValueCGPoint, out CGPoint point) || !AXValueGetValue(size.Handle, AXValueCGSize, out CGSize extent))
            return null;
        var scale = MacComputer.DisplayScale();
        var rect = new ScreenRect((int)Math.Round(point.X * scale), (int)Math.Round(point.Y * scale),
            (int)Math.Round(extent.Width * scale), (int)Math.Round(extent.Height * scale));
        return rect.IsEmpty ? null : rect;
    }
}
