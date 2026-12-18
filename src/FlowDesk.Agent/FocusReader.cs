using FlowDesk.Agent.Tools;

namespace FlowDesk.Agent;

/// <summary>
/// The control that has the keyboard focus, as the system's accessibility interface reports it: UI Automation on
/// Windows, the Accessibility API on a Mac, AT-SPI on Linux. It works the same in every application that supports
/// accessibility, so FlowDesk can tell which cell or field it is in, and what it holds, without reading pixels.
/// </summary>
/// <param name="ProcessId">The process the control belongs to.</param>
/// <param name="Role">What kind of control it is, in plain words ("cell", "edit", "text field", "combo box").</param>
/// <param name="Name">Its accessible name or label (for a spreadsheet cell, usually its address).</param>
/// <param name="Value">Its value or text; null when it has none or it could not be read. Never read for a password field.</param>
/// <param name="IsPassword">A password field: its value is never read.</param>
/// <param name="Row">For a table or grid cell, its row, counted from 0.</param>
/// <param name="Column">For a table or grid cell, its column, counted from 0.</param>
/// <param name="Bounds">Where it is on the screen, in physical pixels relative to the primary monitor (like screenshots).</param>
/// <param name="IsWebPage">The focus is a web page itself, not a field in it: a click on a label, text or the background
/// leaves it there. Typing goes to no field, and Ctrl+A would select the whole page.</param>
public sealed record FocusedControl(
    int ProcessId,
    string Role,
    string Name,
    string? Value,
    bool IsPassword = false,
    int? Row = null,
    int? Column = null,
    ScreenRect? Bounds = null,
    bool IsWebPage = false);

/// <summary>Reads which control has the keyboard focus, on whatever kind of computer FlowDesk runs.</summary>
public interface IFocusReader
{
    /// <summary>The focused control, or null when nothing has the focus or it could not be read within the timeout.</summary>
    FocusedControl? Read(TimeSpan timeout);
}

/// <summary>Telling a web page itself from a field in it, the same way on every platform.</summary>
internal static class WebPage
{
    /// <summary>A page's address, which browsers give as the value of the page itself.</summary>
    public static bool IsAddress(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.IndexOfAny([' ', '\n']) < 0 &&
        Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) &&
        // Written with its scheme: .NET also reads a path such as C:\Users as a file address.
        value.TrimStart().StartsWith(uri.Scheme + ":", StringComparison.OrdinalIgnoreCase) &&
        uri.Scheme is "http" or "https" or "file" or "about" or "chrome" or "edge" or "brave" or "opera" or "vivaldi" or "data" or "blob";
}

/// <summary>The line the model reads with each screenshot about the keyboard focus.</summary>
internal static class FocusDescription
{
    /// <summary>The start of the line, before the platform wording; also how earlier copies are found and removed.</summary>
    public const string Prefix = "Keyboard focus (";

    private const string Heading = "Keyboard focus (from Windows, not the screenshot): ";

    /// <summary>Values are shown up to this many characters, on one line.</summary>
    public const int MaxValueLength = 200;

    public static string Format(FocusedControl focus, ScreenScaler scaler, DesktopPlatform platform)
    {
        var role = Clean(focus.Role, 40);
        var text = role.Length > 0 ? role : "control";
        var name = Clean(focus.Name, 80);
        if (name.Length > 0) text += $" \"{name}\"";

        if (focus.Row is >= 0 && focus.Column is >= 0)
            text += $" (row {focus.Row + 1}, column {focus.Column + 1}{ColumnLetters(focus.Column.Value)})";

        if (focus.IsPassword)
            text += ", a password field (its value is not read)";
        else if (focus.Value is { } value)
            text += value.Length == 0 ? ", empty" : $", value \"{Clean(value, MaxValueLength)}\"";

        if (focus.Bounds is { IsEmpty: false } bounds)
        {
            var centre = bounds.Center;
            if (centre.X >= 0 && centre.Y >= 0 && centre.X < scaler.Physical.Width && centre.Y < scaler.Physical.Height)
            {
                var at = scaler.ToScaled(centre);
                text += $", at ({at.X}, {at.Y})";
            }
        }

        return PlatformText.For(platform, Heading) + text;
    }


    /// <summary>Spreadsheet column letters for a column index, as a hint: " (B)" for 1. Up to XFD, the last Excel column.</summary>
    private static string ColumnLetters(int column)
    {
        if (column >= 16_384) return "";
        var letters = "";
        for (var n = column + 1; n > 0; n = (n - 1) / 26)
            letters = (char)('A' + (n - 1) % 26) + letters;
        return $", {letters} in a spreadsheet";
    }

    /// <summary>One line, without control characters, cut to a length.</summary>
    private static string Clean(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var oneLine = new string(text.Select(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t') ? ' ' : c).ToArray()).Trim();
        return ComputerTools.Abbreviate(oneLine.Replace("\t", " "), max);
    }
}
