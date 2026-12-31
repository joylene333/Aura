namespace FlowDesk.Services;

/// <summary>How FlowDesk's window looks. A choice of the person at this computer: the server does not set it.</summary>
public enum WindowTheme
{
    Light,
    Dark,

    /// <summary>As the computer is set.</summary>
    System,
}

/// <summary>The theme in the settings file. Written out here, so that it reads the same in an obfuscated build.</summary>
public static class WindowThemes
{
    public static string ToText(WindowTheme theme) => theme switch
    {
        WindowTheme.Dark => "dark",
        WindowTheme.System => "system",
        _ => "light",
    };

    /// <summary>Light for a file without a theme, or with one FlowDesk does not know.</summary>
    public static WindowTheme FromText(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        "dark" => WindowTheme.Dark,
        "system" => WindowTheme.System,
        _ => WindowTheme.Light,
    };
}
