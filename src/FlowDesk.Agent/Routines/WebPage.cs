using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FlowDesk.Agent.Search;
using FlowDesk.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;

namespace FlowDesk.Agent.Routines;

/// <summary>A step that could not be done, with a reason a person can act on.</summary>
public sealed class RoutineStepException(string message) : Exception(message);

[Obfuscation(Exclude = true, ApplyToMembers = true)]
internal sealed record PageField(string Kind, string Label, string Css, IReadOnlyList<string>? Options, int? OptionCount, string? Value);

[Obfuscation(Exclude = true, ApplyToMembers = true)]
internal sealed record PagerInfo(IReadOnlyList<int> Pages, int? Current, bool HasNext);

[Obfuscation(Exclude = true, ApplyToMembers = true)]
internal sealed record PageList(int Rows, string RowsCss, Dictionary<string, int> Links, IReadOnlyList<string> Sample, PagerInfo? Pager);

[Obfuscation(Exclude = true, ApplyToMembers = true)]
internal sealed record PageView(string Title, string Url, IReadOnlyList<PageField> Fields, IReadOnlyList<PageList> Lists, string Text);

internal sealed record CollectedLink(string Url, string? Title, string Type);

/// <param name="FoundAgain">The list's rows selector, when the list was not where the step said and FlowDesk found it again.</param>
internal sealed record CollectResult(List<CollectedLink> Links, int Rows, int Skipped, int Pages, string? Note, string? FoundAgain = null);

internal sealed record ClickResult(bool Changed, IReadOnlyList<IDownload> Downloads, string? NewTab);

/// <summary>
/// One tab of FlowDesk's hidden browser, driven the way a careful person would: after every click or choice it waits
/// until the page has finished changing (its own requests answered, its content still for a moment), however the site
/// updates (a new page, or a list replaced in place). Lists are read row by row and page by page. Files are fetched the
/// way the page itself would, with its cookies and through the computer's proxy.
/// </summary>
internal sealed class WebPage : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly IRoutineBrowser _browser;
    private readonly WebRoutineOptions _options;
    private readonly ILogger _log;
    private readonly ConcurrentDictionary<IRequest, DateTime> _inflight = new();
    private readonly List<IDownload> _downloads = [];
    private readonly List<IPage> _popups = [];
    private int _navigations;
    private bool _helperFailed;
    private static readonly TimeSpan DownloadLimit = TimeSpan.FromMinutes(2);

    public IPage Page { get; }

    private WebPage(IRoutineBrowser browser, IPage page, WebRoutineOptions options, ILogger log)
    {
        _browser = browser;
        Page = page;
        _options = options;
        _log = log;
        page.SetDefaultTimeout((float)options.StepTimeout.TotalMilliseconds);
        page.SetDefaultNavigationTimeout((float)options.StepTimeout.TotalMilliseconds);
        page.Request += (_, request) =>
        {
            if (request.ResourceType is "document" or "xhr" or "fetch" && SameSite(request.Url, page.Url)) _inflight[request] = DateTime.UtcNow;
        };
        page.RequestFinished += (_, request) => _inflight.TryRemove(request, out DateTime _);
        page.RequestFailed += (_, request) => _inflight.TryRemove(request, out DateTime _);
        page.FrameNavigated += (_, frame) =>
        {
            if (frame == page.MainFrame) Interlocked.Increment(ref _navigations);
        };
        page.Download += (_, download) => { lock (_downloads) _downloads.Add(download); };
        page.Popup += (_, popup) => { lock (_popups) _popups.Add(popup); };
    }

    public static async Task<WebPage> OpenAsync(IRoutineBrowser browser, WebRoutineOptions options, ILogger log, CancellationToken cancellationToken)
    {
        var page = new WebPage(browser, await browser.OpenTabAsync(cancellationToken), options, log);
        // When the run is being recorded, the recording takes a picture of this tab after each step.
        page._recording = WebRunRecording.Current?.Watch(page.PictureAsync);
        return page;
    }

    private IAsyncDisposable? _recording;

    /// <summary>A picture of what the tab shows (its visible part), for the run's recording.</summary>
    private async Task<byte[]> PictureAsync(CancellationToken cancellationToken) =>
        await Page.ScreenshotAsync(new PageScreenshotOptions { Type = ScreenshotType.Jpeg, Quality = 70, Animations = ScreenshotAnimations.Disabled })
            .WaitAsync(cancellationToken);

    public async ValueTask DisposeAsync()
    {
        if (_recording is not null)
        {
            try { await _recording.DisposeAsync(); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { _log.LogDebug(ex, "Could not take the last picture of the page"); }
        }
        List<IPage> popups;
        lock (_popups) popups = [.. _popups];
        foreach (var popup in popups)
            try { await popup.CloseAsync(); } catch (PlaywrightException) { }
        await _browser.CloseTabAsync(Page);
    }

    private static bool SameSite(string url, string pageUrl)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var a) || !Uri.TryCreate(pageUrl, UriKind.Absolute, out var b)) return true;
        static string Site(string host)
        {
            var parts = host.Split('.');
            return parts.Length <= 2 ? host : string.Join('.', parts[^2..]);
        }
        return Site(a.Host).Equals(Site(b.Host), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A request of the page's own still waiting for an answer (requests open for long, such as live updates, do not count).</summary>
    private bool Busy()
    {
        var now = DateTime.UtcNow;
        foreach (var (request, since) in _inflight)
        {
            if (now - since > TimeSpan.FromSeconds(60)) _inflight.TryRemove(request, out _);
            else if (now - since < TimeSpan.FromSeconds(10)) return true;
        }
        return false;
    }

    public void CheckAddress(string url)
    {
        if (!WebRoutineRules.IsWebAddress(url))
            throw new RoutineStepException($"\"{url}\" is not a web address (it must start with https:// or http://).");
        if (!_options.AllowLocalPages && WebSearcher.IsLocal(new Uri(url)))
            throw new RoutineStepException($"{new Uri(url).Host} is on this computer or its own network, which FlowDesk's routines do not open.");
    }

    public async Task GoAsync(string url, CancellationToken cancellationToken)
    {
        CheckAddress(url);
        var navigations = Volatile.Read(ref _navigations);
        try
        {
            await Page.GotoAsync(url, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded }).WaitAsync(cancellationToken);
        }
        catch (TimeoutException)
        {
            throw new RoutineStepException($"{url} did not load within {_options.StepTimeout.TotalSeconds:0} seconds.");
        }
        catch (PlaywrightException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new RoutineStepException($"{url} could not be opened: {FirstLine(ex.Message)}");
        }
        // Scripts often fill the page in after it has loaded: wait until it is still.
        await SettleAsync(navigations, TimeSpan.Zero, TimeSpan.FromSeconds(15), cancellationToken);
    }

    private async Task HelperAsync()
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await Page.EvaluateAsync(PageScripts.Helper);
                return;
            }
            catch (PlaywrightException) when (attempt < 4)
            {
                // The page was being replaced: wait for the new one.
                try { await Page.WaitForLoadStateAsync(LoadState.DOMContentLoaded, new PageWaitForLoadStateOptions { Timeout = 10_000 }); }
                catch (Exception ex) when (ex is PlaywrightException or TimeoutException) { await Task.Delay(300); }
            }
        }
    }

    private async Task<string?> CallAsync(string expression, object? argument = null)
    {
        await HelperAsync();
        try
        {
            return await Page.EvaluateAsync<string?>(expression, argument);
        }
        catch (PlaywrightException)
        {
            await HelperAsync();
            return await Page.EvaluateAsync<string?>(expression, argument);
        }
    }

    private static T? Parse<T>(string? json) => string.IsNullOrEmpty(json) ? default : JsonSerializer.Deserialize<T>(json, Json);

    public async Task<PageView> ViewAsync(bool everything)
    {
        var view = Parse<PageView>(await CallAsync("all => window.__flowdesk.view(all)", everything));
        return view ?? new PageView("", Page.Url, [], [], "");
    }

    private static string Name(string? label, string? kind, string? target) =>
        !string.IsNullOrWhiteSpace(label) ? $"the {kind ?? "element"} \"{label}\"" : $"the element {target}";

    /// <summary>The element: by its selector, else by its kind and label (the site changed). Waits for it to appear.</summary>
    private async Task<ILocator> LocateAsync(string? target, string? label, string? kind, CancellationToken cancellationToken)
    {
        var wait = Stopwatch.StartNew();
        var limit = _options.StepTimeout < TimeSpan.FromSeconds(20) ? _options.StepTimeout : TimeSpan.FromSeconds(20);
        while (true)
        {
            if (!string.IsNullOrWhiteSpace(target))
            {
                var found = Page.Locator("css=" + target);
                int count;
                try { count = await found.CountAsync(); }
                catch (PlaywrightException ex) when (ex.Message.Contains("selector", StringComparison.OrdinalIgnoreCase))
                {
                    throw new RoutineStepException($"The selector {target} is not valid CSS.");
                }
                if (count == 1) return found;
                for (var i = 0; i < Math.Min(count, 5); i++)
                    if (await found.Nth(i).IsVisibleAsync()) return found.Nth(i);
                if (count > 0) return found.First;
            }
            if (!string.IsNullOrWhiteSpace(label))
            {
                var css = await CallAsync("([kind, label]) => window.__flowdesk.find(kind, label)", new object[] { kind ?? "", label });
                if (css is not null)
                {
                    if (!string.IsNullOrWhiteSpace(target))
                        _log.LogInformation("Found {Element} by its label: its selector {Target} no longer matches", Name(label, kind, target), target);
                    return Page.Locator("css=" + css).First;
                }
            }
            if (wait.Elapsed > limit) throw new RoutineStepException($"Could not find {Name(label, kind, target)} on the page ({Page.Url}).");
            await Task.Delay(300, cancellationToken);
        }
    }

    /// <summary>Does something to the page, then waits until it has finished changing. True when it changed.</summary>
    private async Task<bool> ChangeAsync(Func<Task> action, CancellationToken cancellationToken)
    {
        await HelperAsync();
        await Page.EvaluateAsync("() => window.__flowdesk.watch()");
        var navigations = Volatile.Read(ref _navigations);
        await action();
        return await SettleAsync(navigations, TimeSpan.FromSeconds(2.5), _options.ChangeTimeout, cancellationToken);
    }

    /// <summary>
    /// Waits until the page is still: no request of its own open, and no change to its content for a moment. When nothing
    /// changes at all, it waits <paramref name="nothingChangedAfter"/> before going on (a click that only starts a
    /// request is answered later).
    /// </summary>
    private async Task<bool> SettleAsync(int navigations, TimeSpan nothingChangedAfter, TimeSpan limit, CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        var changed = false;
        while (timer.Elapsed < limit)
        {
            await Task.Delay(100, cancellationToken);
            var now = Volatile.Read(ref _navigations);
            if (now != navigations)
            {
                changed = true;
                navigations = now;
                try { await Page.WaitForLoadStateAsync(LoadState.DOMContentLoaded); }
                catch (Exception ex) when (ex is PlaywrightException or TimeoutException) { }
                continue;
            }
            string? json;
            try { json = await Page.EvaluateAsync<string?>("() => window.__flowdesk ? window.__flowdesk.quiet() : null"); }
            catch (PlaywrightException) { continue; } // being replaced
            if (json is null)
            {
                changed = true; // a new document
                try { await HelperAsync(); await Page.EvaluateAsync("() => window.__flowdesk.watch()"); }
                catch (PlaywrightException) { }
                continue;
            }
            var quiet = Parse<Quiet>(json)!;
            if (quiet.Mutations > 0) changed = true;
            if (Busy()) continue;
            if (quiet.Idle >= _options.QuietTime.TotalMilliseconds && timer.Elapsed >= TimeSpan.FromMilliseconds(400) &&
                (changed || timer.Elapsed >= nothingChangedAfter))
                return changed;
        }
        _log.LogInformation("The page was still changing after {Seconds:0}s; going on", limit.TotalSeconds);
        return changed;
    }

    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    internal sealed record Quiet(int Mutations, double Idle);

    /// <summary>Chooses an option in a dropdown, by its text. Returns the option's text as the page has it.</summary>
    public async Task<string> ChooseAsync(string? target, string? label, string value, CancellationToken cancellationToken)
    {
        var element = await LocateAsync(target, label, "dropdown", cancellationToken);
        var tag = await element.EvaluateAsync<string>("e => e.tagName");
        if (tag == "SELECT")
        {
            var options = Parse<List<string>>(await element.EvaluateAsync<string>(
                @"e => JSON.stringify([...e.options].map(o => o.text.replace(/\s+/g, ' ').trim()))")) ?? [];
            var index = options.FindIndex(o => o.Equals(value.Trim(), StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                var near = options.Select((o, i) => (o, i)).Where(p => p.o.Contains(value.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
                if (near.Count == 1) index = near[0].i;
            }
            if (index < 0)
                throw new RoutineStepException($"{Capital(Name(label, "dropdown", target))} has no option \"{value}\". Its options are: " +
                                               string.Join(", ", options.Take(40)) + (options.Count > 40 ? ", …" : "") + ".");
            var shown = await element.IsVisibleAsync();
            await ChangeAsync(() => element.SelectOptionAsync(new SelectOptionValue { Index = index }, new LocatorSelectOptionOptions { Force = !shown }),
                cancellationToken);
            return options[index];
        }

        // A dropdown drawn by the site's scripts: open it, then click the option.
        await ChangeAsync(() => element.ClickAsync(), cancellationToken);
        var exact = new Regex($@"^\s*{Regex.Escape(value.Trim())}\s*$", RegexOptions.IgnoreCase, RegexLimits.Timeout);
        foreach (var candidates in new[]
                 {
                     Page.GetByRole(AriaRole.Option).Filter(new LocatorFilterOptions { HasTextRegex = exact }),
                     Page.Locator("li, [role=menuitem], [role=treeitem], .option, .item").Filter(new LocatorFilterOptions { HasTextRegex = exact }),
                 })
        {
            var count = await candidates.CountAsync();
            for (var i = 0; i < Math.Min(count, 10); i++)
            {
                if (!await candidates.Nth(i).IsVisibleAsync()) continue;
                var option = candidates.Nth(i);
                await ChangeAsync(() => option.ClickAsync(), cancellationToken);
                return value.Trim();
            }
        }
        try { await Page.Keyboard.PressAsync("Escape"); } catch (PlaywrightException) { }
        throw new RoutineStepException($"{Capital(Name(label, "dropdown", target))} opened, but it has no option \"{value}\".");
    }

    public async Task FillAsync(string? target, string? label, string value, CancellationToken cancellationToken)
    {
        var element = await LocateAsync(target, label, "textbox", cancellationToken);
        if (await element.EvaluateAsync<string>("e => (e.getAttribute('type') || '').toLowerCase()") == "password")
            throw new RoutineStepException("Web routines never type passwords: FlowDesk does not keep them.");
        await ChangeAsync(() => element.FillAsync(value), cancellationToken);
    }

    public async Task<ClickResult> ClickAsync(string? target, string? label, string? kind, CancellationToken cancellationToken)
    {
        var element = await LocateAsync(target, label, kind, cancellationToken);
        int downloads, popups;
        lock (_downloads) downloads = _downloads.Count;
        lock (_popups) popups = _popups.Count;
        var changed = await ChangeAsync(async () =>
        {
            try
            {
                await element.ClickAsync(new LocatorClickOptions { Timeout = 10_000 });
            }
            catch (TimeoutException)
            {
                // Something covers it (a cookie banner, a chat button): click it anyway.
                await element.ClickAsync(new LocatorClickOptions { Force = true, Timeout = 5_000 });
            }
        }, cancellationToken);
        List<IDownload> started;
        lock (_downloads) started = _downloads.Skip(downloads).ToList();
        string? newTab = null;
        lock (_popups)
            if (_popups.Count > popups) newTab = _popups[^1].Url;
        return new ClickResult(changed, started, newTab);
    }

    public async Task<IDownload> ClickDownloadAsync(string? target, string? label, CancellationToken cancellationToken)
    {
        var element = await LocateAsync(target, label, null, cancellationToken);
        try
        {
            return await Page.RunAndWaitForDownloadAsync(() => element.ClickAsync(),
                new PageRunAndWaitForDownloadOptions { Timeout = (float)_options.ChangeTimeout.TotalMilliseconds });
        }
        catch (TimeoutException)
        {
            throw new RoutineStepException($"Clicking {Name(label, null, target)} did not start a download.");
        }
    }

    public async Task WaitForAsync(string? target, string? text, CancellationToken cancellationToken)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(target))
                await Page.Locator("css=" + target).First.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
            if (!string.IsNullOrWhiteSpace(text))
                await Page.GetByText(text).First.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        }
        catch (TimeoutException)
        {
            throw new RoutineStepException($"{(string.IsNullOrWhiteSpace(text) ? target : $"\"{text}\"")} did not appear within " +
                                           $"{_options.StepTimeout.TotalSeconds:0} seconds.");
        }
        await SettleAsync(Volatile.Read(ref _navigations), TimeSpan.Zero, TimeSpan.FromSeconds(10), cancellationToken);
    }

    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    internal sealed record RowLink(string Href, string? Text, string Type);

    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    internal sealed record Row(string Title, bool Match, IReadOnlyList<RowLink> Links, int Main = -1);

    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    internal sealed record RowsJson(IReadOnlyList<Row>? Rows, string? Error);

    private async Task<IReadOnlyList<Row>> ReadRowsAsync(string rowsCss, string? linksCss, string? where)
    {
        var rows = Parse<RowsJson>(await CallAsync("([rows, links, where]) => window.__flowdesk.rows(rows, links, where)",
            new object?[] { rowsCss, linksCss, where ?? "" }));
        if (rows?.Error is { } error) throw new RoutineStepException(error);
        return rows?.Rows ?? [];
    }

    private async Task<string> SignatureAsync(string rowsCss) =>
        await CallAsync("rows => window.__flowdesk.signature(rows)", rowsCss) ?? "";

    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    internal sealed record NextPage(string? Number, string? Next, int? Current);

    /// <summary>
    /// The links of a list's rows, page after page. Rows without a part whose whole text is <paramref name="where"/> are
    /// left out (and counted). Waits for the list first: when the rows shown do not match yet, the list may still be on
    /// its way (a search that updates the page in place), so it waits a little for it to change. When nothing matches
    /// the rows selector (the site changed its page), FlowDesk looks for the list again among the page's lists: the one
    /// with the file types and the rows asked for (<see cref="FindListAgainAsync"/>).
    /// </summary>
    /// <param name="mainLink">Only each row's main link (its title link, or first link to a page): a list of results.</param>
    public async Task<CollectResult> CollectAsync(string rowsCss, string? linksCss, string? where, IReadOnlyCollection<string> fileTypes,
        bool allPages, int maxPages, Action<string> report, CancellationToken cancellationToken, bool mainLink = false)
    {
        var links = new List<CollectedLink>();
        var seenLinks = new HashSet<string>(StringComparer.Ordinal);
        var seenPages = new HashSet<string>(StringComparer.Ordinal);
        var (matched, skipped, pages) = (0, 0, 0);
        string? note = null;
        maxPages = Math.Clamp(maxPages, 1, _options.MaxPages);

        var (rows, foundAgain) = await RowsWhenThereAsync(rowsCss, linksCss, where, fileTypes, cancellationToken);
        if (foundAgain is not null) rowsCss = foundAgain;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            pages++;
            foreach (var row in rows)
            {
                if (!row.Match)
                {
                    skipped++;
                    continue;
                }
                matched++;
                var own = !mainLink ? row.Links
                    : fileTypes.Count > 0 ? row.Links.Where(l => fileTypes.Contains(l.Type, StringComparer.OrdinalIgnoreCase)).Take(1).ToList()
                    : row.Main >= 0 && row.Main < row.Links.Count ? [row.Links[row.Main]] : [];
                foreach (var link in own)
                {
                    if (fileTypes.Count > 0 && !fileTypes.Contains(link.Type, StringComparer.OrdinalIgnoreCase)) continue;
                    if (!WebRoutineRules.IsWebAddress(link.Href) || !seenLinks.Add(link.Href)) continue;
                    if (links.Count < _options.MaxFiles * 2) links.Add(new CollectedLink(link.Href, row.Title, link.Type));
                }
            }
            report($"Page {pages} of the list: {rows.Count} rows" + (string.IsNullOrWhiteSpace(where) ? "" : $", {rows.Count(r => r.Match)} showing \"{where}\""));
            if (!allPages || pages >= maxPages) break;

            var signature = await SignatureAsync(rowsCss);
            seenPages.Add(signature);
            var next = Parse<NextPage>(await CallAsync("rows => window.__flowdesk.nextPage(rows)", rowsCss));
            var ways = new[] { next?.Number, next?.Next }.Where(c => c is not null).Distinct().ToList();
            if (ways.Count == 0) break; // the last page

            var moved = false;
            foreach (var way in ways)
            {
                await ChangeAsync(() => Page.Locator("css=" + way).First.ClickAsync(new LocatorClickOptions { Timeout = 10_000 }), cancellationToken);
                if (moved = await NewRowsAsync(rowsCss, signature, cancellationToken)) break;
                _log.LogInformation("The list did not move on after clicking {Way}", way == next?.Number ? "the next page number" : "Next");
            }
            if (!moved)
            {
                note = $"Page {pages + 1} of the list did not appear, so FlowDesk stopped after page {pages}.";
                break;
            }
            if (!seenPages.Add(await SignatureAsync(rowsCss)))
            {
                note = "The list showed a page it had already shown, so FlowDesk stopped there.";
                break;
            }
            rows = await ReadRowsAsync(rowsCss, linksCss, where);
        }
        return new CollectResult(links, matched, skipped, pages, note, foundAgain);
    }

    private async Task<(IReadOnlyList<Row> Rows, string? FoundAgain)> RowsWhenThereAsync(string rowsCss, string? linksCss, string? where,
        IReadOnlyCollection<string> fileTypes, CancellationToken cancellationToken)
    {
        var wait = Stopwatch.StartNew();
        var lastLook = TimeSpan.Zero;
        IReadOnlyList<Row> rows;
        string? foundAgain = null;
        while ((rows = await ReadRowsAsync(rowsCss, linksCss, where)).Count == 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Nothing matches the selector yet: the page may still be loading, or the site changed it. After a while,
            // and then every few seconds, look for the list again.
            if (wait.Elapsed >= _options.FindListAfter && wait.Elapsed - lastLook >= TimeSpan.FromSeconds(3))
            {
                lastLook = wait.Elapsed;
                if (await FindListAgainAsync(rowsCss, linksCss, where, fileTypes) is { } found)
                {
                    _log.LogInformation("The list's rows selector {Old} no longer matches; found the list again: {New}", rowsCss, found);
                    rowsCss = foundAgain = found;
                    continue;
                }
            }
            if (wait.Elapsed > _options.StepTimeout) return (rows, null); // an empty list: nothing found
            await Task.Delay(300, cancellationToken);
        }
        if (string.IsNullOrWhiteSpace(where) || rows.Any(r => r.Match)) return (rows, foundAgain);
        // None of the rows shows it yet: the list may be about to be replaced by the filtered one.
        var signature = await SignatureAsync(rowsCss);
        var waiting = Stopwatch.StartNew();
        while (waiting.Elapsed < TimeSpan.FromSeconds(10))
        {
            await Task.Delay(300, cancellationToken);
            if (await SignatureAsync(rowsCss) != signature)
            {
                await SettleAsync(Volatile.Read(ref _navigations), TimeSpan.Zero, _options.ChangeTimeout, cancellationToken);
                return (await ReadRowsAsync(rowsCss, linksCss, where), foundAgain);
            }
        }
        return (rows, foundAgain);
    }

    /// <summary>
    /// The rows selector of the list a collect step meant, when its own selector matches nothing: among the lists on the
    /// page, those with links to the file types asked for and, when rows are kept by a value, with rows showing it. The
    /// one most like the old selector wins (same tag, classes and ids), then the one with most such rows. Null when no
    /// list fits, so a wrong list is never read: with neither file types nor a value, only a list like the old one fits.
    /// </summary>
    internal async Task<string?> FindListAgainAsync(string oldCss, string? linksCss, string? where, IReadOnlyCollection<string> fileTypes)
    {
        PageView view;
        try { view = await ViewAsync(false); }
        catch (PlaywrightException) { return null; } // being replaced
        var filtered = !string.IsNullOrWhiteSpace(where);
        (string Css, int Alike, int Rows)? best = null;
        foreach (var list in view.Lists)
        {
            if (list.RowsCss == oldCss) continue;
            if (fileTypes.Count > 0 && !list.Links.Keys.Any(k => fileTypes.Contains(k, StringComparer.OrdinalIgnoreCase))) continue;
            var alike = Alike(oldCss, list.RowsCss);
            if (fileTypes.Count == 0 && !filtered && alike == 0) continue;
            var rows = await ReadRowsAsync(list.RowsCss, linksCss, where);
            var fitting = rows.Count(r => r.Match);
            if (fitting == 0) continue;
            if (best is null || alike > best.Value.Alike || (alike == best.Value.Alike && fitting > best.Value.Rows))
                best = (list.RowsCss, alike, fitting);
        }
        return best?.Css;
    }

    /// <summary>How many of the old selector's names (tags, classes, ids) the new one has.</summary>
    internal static int Alike(string oldCss, string newCss)
    {
        static HashSet<string> Names(string css) => css.Split([' ', '>', '+', '~', '(', ')', ':', ','], StringSplitOptions.RemoveEmptyEntries)
            .SelectMany(part => part.Replace("#", " #").Replace(".", " .").Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Where(n => n is not ("not" or "nth-child" or "nth-of-type"))
            .ToHashSet(StringComparer.Ordinal);
        var old = Names(oldCss);
        return Names(newCss).Count(old.Contains);
    }

    private async Task<bool> NewRowsAsync(string rowsCss, string before, CancellationToken cancellationToken)
    {
        var wait = Stopwatch.StartNew();
        while (wait.Elapsed < TimeSpan.FromSeconds(15))
        {
            var now = await SignatureAsync(rowsCss);
            if (now != before && !now.StartsWith("0|", StringComparison.Ordinal))
            {
                await SettleAsync(Volatile.Read(ref _navigations), TimeSpan.Zero, TimeSpan.FromSeconds(10), cancellationToken);
                return true;
            }
            await Task.Delay(250, cancellationToken);
        }
        return false;
    }

    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    internal sealed record Fetched(int Status, string? Type, string? Disposition, string? Url, string? Data, bool TooBig, string? Error);

    /// <summary>Downloads each link into the folder, skipping files already there. Never throws for one file.</summary>
    public async Task<List<WebRoutineFile>> DownloadAsync(IReadOnlyList<CollectedLink> links, string folder, Dictionary<string, string> namesThisRun,
        Action<WebRoutineFile> saved, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(folder);
        var files = new List<WebRoutineFile>();
        foreach (var link in links.Take(_options.MaxFiles))
        {
            cancellationToken.ThrowIfCancellationRequested();
            WebRoutineFile file;
            try
            {
                file = await DownloadOneAsync(link, folder, namesThisRun, cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlaywrightException or FormatException)
            {
                file = new WebRoutineFile { Name = WebRoutineRules.NameFromUrl(link.Url) ?? "?", Url = link.Url, Title = link.Title,
                    Status = WebRoutineFileStatus.Failed, Error = FirstLine(ex.Message) };
            }
            files.Add(file);
            saved(file);
        }
        return files;
    }

    private async Task<WebRoutineFile> DownloadOneAsync(CollectedLink link, string folder, Dictionary<string, string> namesThisRun,
        CancellationToken cancellationToken)
    {
        WebRoutineFile Failed(string why, string? name = null) => new()
        {
            Name = name ?? WebRoutineRules.NameFromUrl(link.Url) ?? "?", Url = link.Url, Title = link.Title, Status = WebRoutineFileStatus.Failed, Error = why,
        };

        if (!_options.AllowLocalPages && WebSearcher.IsLocal(new Uri(link.Url)))
            return Failed("it is on this computer or its own network, which FlowDesk's routines do not download from");
        var guess = WebRoutineRules.NameFromUrl(link.Url);
        if (guess is not null && !namesThisRun.ContainsKey(guess) && File.Exists(Path.Combine(folder, guess)) && new FileInfo(Path.Combine(folder, guess)).Length > 0)
        {
            namesThisRun[guess] = link.Url;
            return new WebRoutineFile { Name = guess, Url = link.Url, Title = link.Title, Status = WebRoutineFileStatus.AlreadyThere,
                Bytes = new FileInfo(Path.Combine(folder, guess)).Length };
        }

        var got = await FetchAsync(link.Url, cancellationToken);
        if (got.Error is { } error) return Failed(error, guess);
        if (got.TooBig) return Failed($"it is bigger than {_options.MaxFileBytes / (1024 * 1024)} MB", guess);
        if (got.Status is < 200 or > 299) return Failed($"the site answered {got.Status}", guess);
        var bytes = Convert.FromBase64String(got.Data ?? "");
        if (bytes.Length == 0) return Failed("the site sent an empty file", guess);
        var html = (got.Type ?? "").StartsWith("text/html", StringComparison.OrdinalIgnoreCase) || LooksLikeHtml(bytes);
        if (link.Type == "pdf" && !bytes.AsSpan().StartsWith("%PDF"u8))
            return Failed(html ? "the site sent a web page instead of the PDF (an error or sign-in page?)" : "the file is not a PDF", guess);
        if (html && link.Type is not ("page" or "action"))
            return Failed("the site sent a web page instead of the file (an error or sign-in page?)", guess);

        var name = WebRoutineRules.NameFromDisposition(got.Disposition) ?? guess ??
                   WebRoutineRules.SafeName(string.IsNullOrWhiteSpace(link.Title) ? "download" : link.Title[..Math.Min(link.Title.Length, 100)]);
        if (Path.GetExtension(name).Length == 0)
            name += link.Type is "page" or "action" or "file" ? (html ? ".html" : "") : "." + link.Type;
        name = WebRoutineRules.SafeName(name);
        // Two different files with one name in the same run: the second gets a number.
        if (namesThisRun.TryGetValue(name, out var other) && other != link.Url)
        {
            var (stem, extension) = (Path.GetFileNameWithoutExtension(name), Path.GetExtension(name));
            for (var n = 2; namesThisRun.ContainsKey(name); n++) name = $"{stem} ({n}){extension}";
        }
        namesThisRun[name] = link.Url;
        var path = Path.Combine(folder, name);
        var part = Path.Combine(folder, "." + name + ".part");
        await File.WriteAllBytesAsync(part, bytes, cancellationToken);
        File.Move(part, path, overwrite: true);
        return new WebRoutineFile { Name = name, Url = link.Url, Title = link.Title, Status = WebRoutineFileStatus.Saved, Bytes = bytes.Length };
    }

    private static bool LooksLikeHtml(byte[] bytes)
    {
        var start = Encoding.ASCII.GetString(bytes, 0, Math.Min(bytes.Length, 512)).TrimStart().ToLowerInvariant();
        return start.StartsWith("<!doctype html", StringComparison.Ordinal) || start.StartsWith("<html", StringComparison.Ordinal);
    }

    /// <summary>
    /// Through the page (its cookies and proxy); where the site does not allow that, such as for files on another address,
    /// through Playwright's helper program. That one has its own list of trusted certificates and does not know the
    /// computer's proxy, so where it cannot reach the file the browser itself downloads it, as for a person.
    /// </summary>
    private async Task<Fetched> FetchAsync(string url, CancellationToken cancellationToken)
    {
        Fetched? got = null;
        try
        {
            got = Parse<Fetched>(await Page.EvaluateAsync<string>(PageScripts.Fetch, new object[] { url, _options.MaxFileBytes }));
        }
        catch (PlaywrightException ex)
        {
            _log.LogDebug(ex, "Fetching in the page failed");
        }
        if (got is not null && got.Error is null) return got;

        cancellationToken.ThrowIfCancellationRequested();
        // Where the browser had to do it once, the helper is not tried again: each try could take minutes.
        if (_helperFailed) return await FetchByBrowserAsync(url, cancellationToken);
        try
        {
            var response = await Page.Context.APIRequest.GetAsync(url, new APIRequestContextOptions
            {
                Timeout = (float)DownloadLimit.TotalMilliseconds, MaxRedirects = 5, FailOnStatusCode = false,
            });
            var headers = response.Headers;
            if (headers.TryGetValue("content-length", out var length) && long.TryParse(length, out var size) && size > _options.MaxFileBytes)
                return new Fetched(response.Status, null, null, url, null, true, null);
            var body = await response.BodyAsync();
            if (body.Length > _options.MaxFileBytes) return new Fetched(response.Status, null, null, url, null, true, null);
            return new Fetched(response.Status, headers.GetValueOrDefault("content-type"), headers.GetValueOrDefault("content-disposition"), url,
                Convert.ToBase64String(body), false, null);
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
            _log.LogDebug(ex, "Fetching with the helper failed");
            cancellationToken.ThrowIfCancellationRequested();
            var last = await FetchByBrowserAsync(url, cancellationToken);
            _helperFailed = last.Error is null;
            return last;
        }
    }

    /// <summary>
    /// The browser's own download: the certificates the computer trusts (a company's own among them), its proxy and its
    /// cookies. A certificate the browser does not trust is refused here too.
    /// </summary>
    private async Task<Fetched> FetchByBrowserAsync(string url, CancellationToken cancellationToken)
    {
        Fetched Failed(string why) => new(0, null, null, url, null, false, "it could not be downloaded: " + why);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address) || address.Scheme is not ("http" or "https")) return Failed("it is not a web address");
        ICDPSession? session = null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(DownloadLimit);
        try
        {
            session = await Page.Context.NewCDPSessionAsync(Page).WaitAsync(limit.Token);
            async Task<JsonElement> Ask(string method, Dictionary<string, object>? about = null) =>
                await session.SendAsync(method, about).WaitAsync(limit.Token) ?? throw new PlaywrightException($"{method} gave no answer");

            var frame = (await Ask("Page.getFrameTree")).GetProperty("frameTree").GetProperty("frame").GetProperty("id").GetString()!;
            var got = (await Ask("Network.loadNetworkResource", new()
            {
                ["frameId"] = frame, ["url"] = url,
                ["options"] = new Dictionary<string, object> { ["disableCache"] = false, ["includeCredentials"] = true },
            })).GetProperty("resource");
            var status = got.TryGetProperty("httpStatusCode", out var code) ? (int)code.GetDouble() : 0;
            if (!got.GetProperty("success").GetBoolean())
                return status > 0 ? new Fetched(status, null, null, url, null, false, null)
                    : Failed(got.TryGetProperty("netErrorName", out var why) ? BrowserSays(why.GetString() ?? "") : "the browser could not reach it");

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (got.TryGetProperty("headers", out var sent))
                foreach (var header in sent.EnumerateObject()) headers[header.Name] = header.Value.ToString();
            using var body = new MemoryStream();
            if (got.TryGetProperty("stream", out var stream))
            {
                var handle = new Dictionary<string, object> { ["handle"] = stream.GetString()! };
                for (var ended = false; !ended && body.Length <= _options.MaxFileBytes;)
                {
                    var part = await Ask("IO.read", new(handle) { ["size"] = 1024 * 1024 });
                    var data = part.GetProperty("data").GetString() ?? "";
                    var encoded = part.TryGetProperty("base64Encoded", out var is64) && is64.GetBoolean();
                    body.Write(encoded ? Convert.FromBase64String(data) : Encoding.UTF8.GetBytes(data));
                    ended = part.GetProperty("eof").GetBoolean();
                }
                await Ask("IO.close", handle);
            }
            if (body.Length > _options.MaxFileBytes) return new Fetched(status, null, null, url, null, true, null);
            return new Fetched(status, headers.GetValueOrDefault("content-type"), headers.GetValueOrDefault("content-disposition"), url,
                Convert.ToBase64String(body.GetBuffer(), 0, (int)body.Length), false, null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Failed($"it took longer than {DownloadLimit.TotalMinutes:0} minutes");
        }
        catch (Exception ex) when (ex is PlaywrightException or KeyNotFoundException or InvalidOperationException)
        {
            return Failed(FirstLine(ex.Message));
        }
        finally
        {
            if (session is not null)
                try { await session.DetachAsync(); } catch (PlaywrightException) { /* the tab is closed already */ }
        }
    }

    private static string BrowserSays(string error) => error.Contains("CERT", StringComparison.Ordinal)
        ? $"the browser does not trust the site's certificate either ({error})" : $"the browser could not reach it ({error})";

    /// <summary>Saves a file the site started downloading (after a click).</summary>
    public async Task<WebRoutineFile> SaveAsync(IDownload download, string folder, Dictionary<string, string> namesThisRun)
    {
        Directory.CreateDirectory(folder);
        var name = WebRoutineRules.SafeName(download.SuggestedFilename);
        if (namesThisRun.TryGetValue(name, out var other) && other != download.Url)
        {
            var (stem, extension) = (Path.GetFileNameWithoutExtension(name), Path.GetExtension(name));
            for (var n = 2; namesThisRun.ContainsKey(name); n++) name = $"{stem} ({n}){extension}";
        }
        namesThisRun[name] = download.Url;
        var part = Path.Combine(folder, "." + name + ".part");
        try
        {
            await download.SaveAsAsync(part);
            var size = new FileInfo(part).Length;
            if (size > _options.MaxFileBytes)
            {
                File.Delete(part);
                return new WebRoutineFile { Name = name, Url = download.Url, Status = WebRoutineFileStatus.Failed,
                    Error = $"it is bigger than {_options.MaxFileBytes / (1024 * 1024)} MB" };
            }
            File.Move(part, Path.Combine(folder, name), overwrite: true);
            return new WebRoutineFile { Name = name, Url = download.Url, Status = WebRoutineFileStatus.Saved, Bytes = size };
        }
        catch (Exception ex) when (ex is PlaywrightException or IOException or UnauthorizedAccessException)
        {
            return new WebRoutineFile { Name = name, Url = download.Url, Status = WebRoutineFileStatus.Failed, Error = FirstLine(ex.Message) };
        }
    }

    private static string FirstLine(string text) => text.Split('\n')[0].Trim();

    private static string Capital(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
}
