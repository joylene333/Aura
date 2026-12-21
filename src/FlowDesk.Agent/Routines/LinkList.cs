using System.Text;

namespace FlowDesk.Agent.Routines;

/// <summary>
/// The links a routine collected without downloading files (a list of results), saved as links.csv in the routine's
/// folder, so that such a run leaves something on the computer as a download run does. Each run writes it anew.
/// </summary>
internal static class LinkList
{
    public const string FileName = "links.csv";

    /// <summary>
    /// Writes the links (title, address) and returns the file's path. The folder is the run's, from
    /// <see cref="WebRoutineRules.FolderFor"/>: inside the computer's download folder, never a page's or a model's text.
    /// </summary>
    internal static string Save(string folder, IReadOnlyList<CollectedLink> links)
    {
        Directory.CreateDirectory(folder);
        var text = new StringBuilder("Title,Link\r\n");
        foreach (var link in links) text.Append(Cell(link.Title ?? "")).Append(',').Append(Cell(link.Url)).Append("\r\n");
        var path = Path.Combine(folder, FileName);
        var temporary = path + ".tmp";
        // With a byte order mark, so that Excel reads the titles' accents and other scripts right.
        File.WriteAllText(temporary, text.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        File.Move(temporary, path, overwrite: true);
        return path;
    }

    /// <summary>
    /// A CSV cell: quoted when needed. Text from a web page that starts like a formula (=, +, -, @) gets a leading quote
    /// mark, so a spreadsheet shows it rather than running it.
    /// </summary>
    internal static string Cell(string value)
    {
        value = value.Replace("\r", " ").Replace("\n", " ").Trim();
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t') value = "'" + value;
        return value.IndexOfAny([',', '"']) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
    }
}
