using System.Text;
using System.Text.RegularExpressions;
using FlowDesk.Contracts;

namespace FlowDesk.Agent.Routines;

/// <summary>What a routine may contain, how its inputs are filled in, and where its files may go.</summary>
public static partial class WebRoutineRules
{
    public const int MaxSteps = 60;
    public const int MaxInputs = 20;
    public const int MaxText = 2000;
    public const int MaxInputValue = 500;
    public const int MaxFileName = 150;

    [GeneratedRegex(@"\{([A-Za-z_][A-Za-z0-9_]{0,39})\}", RegexOptions.None, RegexLimits.Milliseconds)]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,39}$", RegexOptions.None, RegexLimits.Milliseconds)]
    private static partial Regex InputName();

    /// <summary>What is wrong with a routine, or null when it can run.</summary>
    public static string? Problem(WebRoutine? routine)
    {
        if (routine is null) return "No routine was given.";
        if (string.IsNullOrWhiteSpace(routine.Name) || routine.Name.Length > 100) return "A routine needs a name of at most 100 characters.";
        if (routine.Steps is null || routine.Steps.Count == 0) return "The routine has no steps.";
        if (routine.Steps.Count > MaxSteps) return $"A routine has at most {MaxSteps} steps.";
        if ((routine.Inputs?.Count ?? 0) > MaxInputs) return $"A routine has at most {MaxInputs} inputs.";
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var input in routine.Inputs ?? [])
        {
            if (input is null || !RegexLimits.Or(() => InputName().IsMatch(input.Name ?? ""), false)) return "Input names are letters, digits and underscores, such as category.";
            if (!names.Add(input.Name!)) return $"The input {input.Name} is named twice.";
            if ((input.Default?.Length ?? 0) > MaxInputValue) return $"The default of {input.Name} is too long.";
        }
        for (var i = 0; i < routine.Steps.Count; i++)
        {
            var step = routine.Steps[i];
            var at = $"Step {i + 1}";
            if (step is null || !WebRoutineActions.All.Contains(step.Action)) return $"{at}: the action must be one of {string.Join(", ", WebRoutineActions.All)}.";
            foreach (var text in new[] { step.Url, step.Target, step.Label, step.Kind, step.Value, step.Text, step.Where, step.Links })
                if (text?.Length > MaxText) return $"{at} is too long.";
            var used = RegexLimits.Or(() => Placeholder().Matches(string.Join("\n", step.Url, step.Value, step.Where, step.Text))
                .Select(m => m.Groups[1].Value).ToList(), null);
            if (used is null) return $"{at} could not be checked in time.";
            foreach (var name in used)
                if (!names.Contains(name)) return $"{at} uses {{{name}}}, which is not one of the routine's inputs.";
            switch (step.Action)
            {
                case WebRoutineActions.Open when !IsWebAddress(Fill(step.Url ?? "", Defaults(routine))):
                    return $"{at}: open needs a web address starting with https:// or http://.";
                case WebRoutineActions.Fill or WebRoutineActions.Choose when step.Value is null:
                    return $"{at}: {step.Action} needs a value.";
                case WebRoutineActions.Fill or WebRoutineActions.Choose or WebRoutineActions.Click or WebRoutineActions.ClickDownload
                    when string.IsNullOrWhiteSpace(step.Target) && string.IsNullOrWhiteSpace(step.Label):
                    return $"{at}: {step.Action} needs the element's selector or label.";
                case WebRoutineActions.WaitFor when string.IsNullOrWhiteSpace(step.Target) && string.IsNullOrWhiteSpace(step.Text):
                    return $"{at}: waitFor needs a selector or a text.";
                case WebRoutineActions.Collect when string.IsNullOrWhiteSpace(step.Target):
                    return $"{at}: collect needs the list's rows (a CSS selector).";
                case WebRoutineActions.Collect when step.MaxPages is < 1:
                    return $"{at}: maxPages must be 1 or more.";
            }
        }
        if (routine.Steps[0].Action != WebRoutineActions.Open) return "A routine starts by opening a page.";
        return null;
    }

    public static bool IsWebAddress(string? url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && !string.IsNullOrEmpty(uri.Host);

    public static Dictionary<string, string> Defaults(WebRoutine routine) =>
        (routine.Inputs ?? []).ToDictionary(i => i.Name, i => i.Default ?? "", StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The values a run uses: the routine's defaults, replaced by the run's own. A value for an input the routine does
    /// not have, or one without a value, is a problem.
    /// </summary>
    public static (Dictionary<string, string>? Values, string? Problem) Values(WebRoutine routine, IReadOnlyDictionary<string, string>? given)
    {
        var values = Defaults(routine);
        foreach (var (name, value) in given ?? new Dictionary<string, string>())
        {
            if (!values.ContainsKey(name))
                return (null, $"The routine has no input named {name}. Its inputs are: {Names(routine)}.");
            if (value is null || value.Length > MaxInputValue || value.Contains('\n'))
                return (null, $"The value of {name} must be one line of at most {MaxInputValue} characters.");
            values[name] = value.Trim();
        }
        var missing = values.Where(v => string.IsNullOrWhiteSpace(v.Value)).Select(v => v.Key).ToList();
        return missing.Count > 0 ? (null, $"Give a value for {string.Join(", ", missing)}.") : (values, null);
    }

    private static string Names(WebRoutine routine) =>
        routine.Inputs is { Count: > 0 } inputs ? string.Join(", ", inputs.Select(i => i.Name)) : "(none)";

    /// <summary>The text with each {name} replaced by its value.</summary>
    public static string Fill(string text, IReadOnlyDictionary<string, string> values) =>
        RegexLimits.Or(() => Placeholder().Replace(text, m => values.TryGetValue(m.Groups[1].Value, out var v) ? v : m.Value), text);

    /// <summary>An input's name made from a field's label: "Category" → category, "From date" → from_date.</summary>
    public static string NameFor(string? label, ICollection<string> taken)
    {
        var builder = new StringBuilder();
        foreach (var c in (label ?? "").Trim().ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(c)) builder.Append(c);
            else if (builder.Length > 0 && builder[^1] != '_') builder.Append('_');
            if (builder.Length >= 30) break;
        }
        var name = builder.ToString().Trim('_');
        if (name.Length == 0 || char.IsAsciiDigit(name[0])) name = "value" + (name.Length > 0 ? "_" + name : "");
        var unique = name;
        for (var n = 2; taken.Contains(unique); n++) unique = $"{name}_{n}";
        return unique;
    }

    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>A name that is safe for a file or folder on Windows, macOS and Linux alike.</summary>
    public static string SafeName(string? name, string fallback = "download")
    {
        var builder = new StringBuilder();
        foreach (var c in name ?? "")
            builder.Append(c < 32 || "<>:\"/\\|?*".Contains(c) ? '_' : c);
        var safe = builder.ToString().Trim().Trim('.', ' ');
        if (safe.Length == 0) safe = fallback;
        if (safe.Length > MaxFileName)
        {
            var extension = Path.GetExtension(safe);
            safe = extension.Length is > 0 and <= 8
                ? safe[..(MaxFileName - extension.Length)].TrimEnd('.', ' ') + extension
                : safe[..MaxFileName].TrimEnd('.', ' ');
        }
        var stem = safe.Split('.')[0];
        return Reserved.Contains(stem) ? "_" + safe : safe;
    }

    /// <summary>
    /// The folder a run saves to: a folder inside <paramref name="root"/>, named by the run (or after the routine). It is
    /// always inside the root, whatever the name says.
    /// </summary>
    public static string FolderFor(string root, string? requested, string routineName)
    {
        var parts = (string.IsNullOrWhiteSpace(requested) ? routineName : requested)
            .Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
            .Where(p => p.Trim() is not ("." or ".."))
            .Select(p => SafeName(p, "routine"))
            .Take(3)
            .ToList();
        if (parts.Count == 0) parts.Add("routine");
        var fullRoot = Path.GetFullPath(root);
        var folder = Path.GetFullPath(Path.Combine([fullRoot, .. parts]));
        var inside = fullRoot.EndsWith(Path.DirectorySeparatorChar) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
        if (!folder.StartsWith(inside, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The folder must be inside the folder for routine downloads.");
        return folder;
    }

    /// <summary>The file name in a link's address ("…/Files/Decision%2015.pdf" → "Decision 15.pdf"), or null.</summary>
    public static string? NameFromUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        var last = Uri.UnescapeDataString(uri.AbsolutePath.TrimEnd('/').Split('/').LastOrDefault() ?? "");
        // download.ashx?id=3 names the site's script, not the file: the server's own name for it is used instead.
        var extension = Path.GetExtension(last).TrimStart('.').ToLowerInvariant();
        if (extension is "ashx" or "aspx" or "asp" or "php" or "jsp" or "jspx" or "cgi" or "do" or "action" or "py" or "pl" or "axd") return null;
        return last.Contains('.') && last.Length > 2 ? SafeName(last) : null;
    }

    /// <summary>The file name a server gives in Content-Disposition, or null.</summary>
    public static string? NameFromDisposition(string? disposition)
    {
        if (string.IsNullOrWhiteSpace(disposition)) return null;
        var star = RegexLimits.Or(() => Regex.Match(disposition, @"filename\*\s*=\s*(?:UTF-8|utf-8)?''([^;]+)", RegexOptions.IgnoreCase,
            RegexLimits.Timeout), Match.Empty);
        if (star.Success)
        {
            try { return SafeName(Uri.UnescapeDataString(star.Groups[1].Value.Trim().Trim('"'))); }
            catch (UriFormatException) { }
        }
        var plain = RegexLimits.Or(() => Regex.Match(disposition, "filename\\s*=\\s*\"?([^\";]+)\"?", RegexOptions.IgnoreCase,
            RegexLimits.Timeout), Match.Empty);
        return plain.Success ? SafeName(Path.GetFileName(plain.Groups[1].Value.Trim().Replace('\\', '/'))) : null;
    }

    /// <summary>The routine's steps in words, one line each, for people (and the admin page).</summary>
    public static IEnumerable<string> Describe(WebRoutine routine) => routine.Steps.Select((s, i) => $"{i + 1}. {Describe(s)}");

    public static string Describe(WebRoutineStep step)
    {
        var what = string.IsNullOrWhiteSpace(step.Label) ? step.Target : $"\"{step.Label}\"";
        return step.Action switch
        {
            WebRoutineActions.Open => $"Open {step.Url}",
            WebRoutineActions.Fill => $"Type \"{step.Value}\" in {what}",
            WebRoutineActions.Choose => $"Choose \"{step.Value}\" in {what}",
            WebRoutineActions.Click => $"Click {what}",
            WebRoutineActions.ClickDownload => $"Click {what} and save the file",
            WebRoutineActions.WaitFor => step.Text is { Length: > 0 } t ? $"Wait for \"{t}\"" : $"Wait for {what}",
            WebRoutineActions.Collect =>
                "Collect the " + (step.FileTypes is { Count: > 0 } types ? string.Join("/", types).ToUpperInvariant() + " " : "") +
                (step.MainLink == true ? "main link of each row of the list" : "links of the list") + (string.IsNullOrWhiteSpace(step.Where) ? "" : $" in rows showing \"{step.Where}\"") +
                (step.AllPages == false ? " (first page only)" : ", all pages"),
            WebRoutineActions.Download => "Download the collected files",
            _ => step.Action,
        };
    }
}
