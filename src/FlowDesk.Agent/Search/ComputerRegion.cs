using System.Globalization;
using System.Runtime.InteropServices;

namespace FlowDesk.Agent.Search;

/// <summary>
/// The country this computer is set to, so that a search engine ranks that country's sites first (prices, rates and
/// news are local). Windows: the "Country or region" in Windows' settings. Mac: the region in macOS' settings. Linux:
/// the region of the language setting (LANG, such as en_IN.UTF-8). Null when none is set (as with LANG=C).
/// </summary>
public static class ComputerRegion
{
    /// <summary>The computer's country as two capital letters (IN, GB, US…), or null.</summary>
    public static string? Current()
    {
        try
        {
            if (OperatingSystem.IsWindows() && Valid(WindowsCountry()) is { } country) return country;
            return FromCulture(CultureInfo.CurrentCulture);
        }
        catch (Exception ex) when (ex is ArgumentException or ExternalException or EntryPointNotFoundException or DllNotFoundException)
        {
            return null;
        }
    }

    /// <summary>The country of a language setting such as en-IN, or null for one without a country (en, or the invariant one).</summary>
    public static string? FromCulture(CultureInfo culture)
    {
        if (culture.IsNeutralCulture || string.IsNullOrEmpty(culture.Name)) return null;
        try
        {
            return Valid(new RegionInfo(culture.Name).TwoLetterISORegionName);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Two letters, in capitals, or null: anything else is never put in an address.</summary>
    public static string? Valid(string? region) =>
        region is { Length: 2 } && region.All(char.IsAsciiLetter) ? region.ToUpperInvariant() : null;

    private static string? WindowsCountry()
    {
        var buffer = new char[16];
        var length = GetUserDefaultGeoName(buffer, buffer.Length); // Windows 10 1709 and later
        return length > 1 ? new string(buffer, 0, length - 1) : null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetUserDefaultGeoName([Out] char[] geoName, int geoNameCount);
}
