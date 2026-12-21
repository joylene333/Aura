using System.Diagnostics;
using FlowDesk.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;

namespace FlowDesk.Agent.Routines;

/// <summary>
/// Replays a routine in FlowDesk's hidden browser, step by step, without any model. A step that cannot be done
/// stops the run with the step's number and the reason ("could not find the dropdown Category"), so a person knows
/// what to fix; nothing is guessed. The one repair it makes itself: a list whose rows selector no longer matches (the
/// site changed its page) is found again by its look and its rows, and the run's result then carries the routine with
/// the new selector (<see cref="WebRoutineResult.Learned"/>, <see cref="WebRoutineResult.Replaces"/>) for next time.
/// </summary>
internal sealed class WebRoutinePlayer(IRoutineBrowser browser, WebRoutineOptions options, ILogger logger)
{
    /// <param name="progress">Called with each step's line as it is done, and with each page of a list.</param>
    public async Task<WebRoutineResult> RunAsync(WebRoutineRequest request, CancellationToken cancellationToken, Action<string>? progress = null)
    {
        var timer = Stopwatch.StartNew();
        var routine = request.Routine!;
        var log = new List<string>();
        void Note(string line)
        {
            log.Add(line);
            progress?.Invoke(line);
        }
        WebRoutineResult Finish(WebRoutineOutcome outcome, string message, string? folder = null, List<WebRoutineFile>? files = null,
            List<CollectedLink>? links = null, int? failedStep = null) => new()
        {
            RunId = request.RunId, Outcome = outcome, Message = message, Folder = folder, Files = files ?? [],
            Links = (links ?? []).Take(500).Select(l => new WebRoutineLink { Url = l.Url, Title = l.Title }).ToList(),
            FailedStep = failedStep, Log = log, Duration = timer.Elapsed,
        };

        if (WebRoutineRules.Problem(routine) is { } problem) return Finish(WebRoutineOutcome.Failed, problem);
        var (values, inputProblem) = WebRoutineRules.Values(routine, request.Inputs);
        if (values is null) return Finish(WebRoutineOutcome.Failed, inputProblem!);

        var folder = WebRoutineRules.FolderFor(options.DownloadFolder, request.Folder, routine.Name);
        var collected = new List<CollectedLink>();
        var files = new List<WebRoutineFile>();
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var notes = new List<string>();
        var repaired = new Dictionary<int, string>();
        var step = 0;
        try
        {
            await using var page = await WebPage.OpenAsync(browser, options, logger, cancellationToken);
            foreach (var s in routine.Steps)
            {
                step++;
                cancellationToken.ThrowIfCancellationRequested();
                string Value(string? text) => WebRoutineRules.Fill(text ?? "", values);
                var line = $"{step}. {WebRoutineRules.Describe(new WebRoutineStep
                {
                    Action = s.Action, Url = Value(s.Url), Target = s.Target, Label = s.Label, Value = Value(s.Value), Text = Value(s.Text),
                    Where = Value(s.Where), FileTypes = s.FileTypes, AllPages = s.AllPages, MainLink = s.MainLink,
                })}";
                logger.LogInformation("Routine {Routine}, step {Line}", routine.Name, line);
                switch (s.Action)
                {
                    case WebRoutineActions.Open:
                        await page.GoAsync(Value(s.Url).Trim(), cancellationToken);
                        break;
                    case WebRoutineActions.Fill:
                        await page.FillAsync(s.Target, s.Label, Value(s.Value), cancellationToken);
                        break;
                    case WebRoutineActions.Choose:
                        await page.ChooseAsync(s.Target, s.Label, Value(s.Value), cancellationToken);
                        break;
                    case WebRoutineActions.Click:
                        var click = await page.ClickAsync(s.Target, s.Label, s.Kind, cancellationToken);
                        foreach (var download in click.Downloads)
                        {
                            var file = await page.SaveAsync(download, folder, names);
                            files.Add(file);
                            line += $" (saved {file.Name})";
                        }
                        break;
                    case WebRoutineActions.ClickDownload:
                        var saved = await page.SaveAsync(await page.ClickDownloadAsync(s.Target, s.Label, cancellationToken), folder, names);
                        files.Add(saved);
                        if (saved.Status == WebRoutineFileStatus.Failed) throw new RoutineStepException($"The file could not be saved: {saved.Error}");
                        line += $" ({saved.Name})";
                        break;
                    case WebRoutineActions.WaitFor:
                        await page.WaitForAsync(s.Target, Value(s.Text), cancellationToken);
                        break;
                    case WebRoutineActions.Collect:
                        var result = await page.CollectAsync(s.Target!, s.Links, Value(s.Where), s.FileTypes ?? [], s.AllPages ?? true,
                            s.MaxPages ?? options.MaxPages, text =>
                            {
                                logger.LogInformation("{Text}", text);
                                progress?.Invoke(text);
                            }, cancellationToken, s.MainLink == true);
                        if (EmptyList(result, Value(s.Where), s.FileTypes ?? [], options) is { } empty) throw new RoutineStepException(empty);
                        if (result.FoundAgain is { } css)
                        {
                            repaired[step - 1] = css;
                            Note($"{step}. The list on the page had changed: FlowDesk found it again, and keeps the new way to find it for next time.");
                        }
                        foreach (var link in result.Links.Where(l => collected.All(c => c.Url != l.Url))) collected.Add(link);
                        line += $": {result.Links.Count} links from {result.Rows} rows on {result.Pages} page(s)" +
                                (result.Skipped > 0 ? $", {result.Skipped} rows of other kinds left out" : "");
                        if (result.Note is { } note) notes.Add(note);
                        break;
                    case WebRoutineActions.Download:
                        var got = await page.DownloadAsync(collected, folder, names, f =>
                            logger.LogInformation("{Status} {Name}{Error}", f.Status, f.Name, f.Error is null ? "" : ": " + f.Error), cancellationToken);
                        files.AddRange(got);
                        line += $": {got.Count(f => f.Status == WebRoutineFileStatus.Saved)} saved, " +
                                $"{got.Count(f => f.Status == WebRoutineFileStatus.AlreadyThere)} already there, " +
                                $"{got.Count(f => f.Status == WebRoutineFileStatus.Failed)} failed";
                        break;
                }
                Note(line);
            }
        }
        catch (RoutineStepException ex)
        {
            Note($"{step}. Failed: {ex.Message}");
            return Finish(WebRoutineOutcome.Failed, $"Step {step} of \"{routine.Name}\" could not be done: {ex.Message}",
                files.Count > 0 ? folder : null, files, collected, step);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Finish(WebRoutineOutcome.Cancelled, $"\"{routine.Name}\" was stopped at step {step}.", files.Count > 0 ? folder : null, files, collected, step);
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Routine {Routine} failed at step {Step}", routine.Name, step);
            var why = ex.Message.Split('\n')[0];
            Note($"{step}. Failed: {why}");
            return Finish(WebRoutineOutcome.Failed, step == 0 ? $"\"{routine.Name}\" could not start: {why}" : $"Step {step} of \"{routine.Name}\" failed: {why}",
                files.Count > 0 ? folder : null, files, collected, step);
        }

        // A list of results, with no files: the links are kept in links.csv in the routine's folder.
        var list = files.Count == 0 && collected.Count > 0 ? SaveLinks(folder, collected, logger) : null;
        var done = Finish(WebRoutineOutcome.Succeeded, Summary(routine.Name, files, collected, folder, notes) + LinksSaved(list),
            files.Count > 0 || list is not null ? folder : null, files, collected);
        return repaired.Count == 0 ? done : new WebRoutineResult
        {
            RunId = done.RunId, Outcome = done.Outcome, Message = done.Message, Folder = done.Folder, Files = done.Files, Links = done.Links,
            Log = done.Log, Duration = done.Duration, Used = routine.Name, Replaces = true, Learned = Repaired(routine, repaired),
        };
    }

    /// <summary>The routine with new rows selectors for the lists that were found again (step index to selector).</summary>
    internal static WebRoutine Repaired(WebRoutine routine, IReadOnlyDictionary<int, string> targets) => new()
    {
        Name = routine.Name, Description = routine.Description, Inputs = routine.Inputs,
        Steps = routine.Steps.Select((s, i) => !targets.TryGetValue(i, out var css) ? s : new WebRoutineStep
        {
            Action = s.Action, Url = s.Url, Target = css, Label = s.Label, Kind = s.Kind, Value = s.Value, Text = s.Text, Where = s.Where,
            Links = s.Links, FileTypes = s.FileTypes, AllPages = s.AllPages, MaxPages = s.MaxPages, MainLink = s.MainLink,
        }).ToList(),
    };

    /// <summary>
    /// Why a list gave nothing, or null when it gave links. A routine that collects nothing is not a success: the site
    /// may have changed, or the steps point at the wrong part of the page, and "Done, 0 files" would hide that.
    /// </summary>
    internal static string? EmptyList(CollectResult result, string? where, IReadOnlyCollection<string> fileTypes, WebRoutineOptions options)
    {
        if (result.Links.Count > 0) return null;
        if (result.Rows == 0 && result.Skipped == 0)
            return $"the list was not found on the page (nothing matched its rows after waiting {options.StepTimeout.TotalSeconds:0} s). " +
                   "The site may have changed, or the routine points at the wrong part of the page.";
        if (result.Rows == 0)
            return $"the list had {result.Skipped} row(s), but none showing \"{where}\" on {result.Pages} page(s).";
        var kinds = fileTypes.Count > 0 ? string.Join("/", fileTypes) + " " : "";
        return $"{result.Rows} row(s) of the list" + (string.IsNullOrWhiteSpace(where) ? "" : $" showing \"{where}\"") +
               $" had no {kinds}links.";
    }

    /// <summary>Saves a run's links as links.csv in the folder; the file's path, or null when it could not be written.</summary>
    internal static string? SaveLinks(string folder, IReadOnlyList<CollectedLink> links, ILogger logger)
    {
        try
        {
            return LinkList.Save(folder, links);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not save the collected links in {Folder}", folder);
            return null;
        }
    }

    internal static string LinksSaved(string? path) => path is null ? "" : $" The links are saved in {path}.";

    internal static string Summary(string name, IReadOnlyList<WebRoutineFile> files, IReadOnlyList<CollectedLink> links, string folder, IReadOnlyList<string> notes)
    {
        var saved = files.Count(f => f.Status == WebRoutineFileStatus.Saved);
        var there = files.Count(f => f.Status == WebRoutineFileStatus.AlreadyThere);
        var failed = files.Where(f => f.Status == WebRoutineFileStatus.Failed).ToList();
        var text = files.Count > 0
            ? $"\"{name}\" finished: {saved} file(s) saved" + (there > 0 ? $", {there} already there" : "") +
              (failed.Count > 0 ? $", {failed.Count} failed" : "") + $", in {folder}."
            : links.Count > 0 ? $"\"{name}\" finished: {links.Count} link(s) collected." : $"\"{name}\" finished.";
        if (failed.Count > 0)
            text += " Failed: " + string.Join("; ", failed.Take(5).Select(f => $"{f.Name} ({f.Error})")) + (failed.Count > 5 ? "; …" : "") + ".";
        foreach (var note in notes) text += " " + note;
        return text;
    }
}
