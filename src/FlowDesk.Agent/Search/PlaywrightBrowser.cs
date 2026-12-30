using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Playwright;

namespace FlowDesk.Agent.Search;

public sealed class PlaywrightBrowserOptions
{
    /// <summary>FlowDesk's own browser profile (cookies, such as a site's consent choice). Never the person's profile.</summary>
    public string ProfileDirectory { get; init; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FlowDesk", "browser");

    /// <summary>
    /// The installed browsers to try, in order (Playwright channel names): Edge first on Windows, Chrome first
    /// elsewhere. Nothing is downloaded: FlowDesk uses a browser that is already there.
    /// </summary>
    public IReadOnlyList<string> Channels { get; init; } = OperatingSystem.IsWindows() ? ["msedge", "chrome"] : ["chrome", "msedge"];

    /// <summary>
    /// Other Chromium browsers to try, by program path, when no channel starts (Linux often has Chromium rather than
    /// Chrome). Only the ones that exist are tried.
    /// </summary>
    public IReadOnlyList<string> OtherBrowsers { get; init; } = DefaultOtherBrowsers();

    /// <summary>A browser program to use instead of the installed ones (tests, or a portable browser).</summary>
    public string? ExecutablePath { get; init; }

    /// <summary>Run without a window, so nothing appears over the person's work or a task.</summary>
    public bool Hidden { get; init; } = true;

    /// <summary>The browser is closed after this long without a search, to free its memory.</summary>
    public TimeSpan CloseWhenIdle { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>More start arguments (tests).</summary>
    internal IReadOnlyList<string> MoreArguments { get; init; } = [];

    private static string[] DefaultOtherBrowsers()
    {
        if (OperatingSystem.IsWindows())
        {
            string[] roots = [Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)];
            return [.. roots.Where(r => r.Length > 0).SelectMany(r => new[]
            {
                Path.Combine(r, "Chromium", "Application", "chrome.exe"),
                Path.Combine(r, "BraveSoftware", "Brave-Browser", "Application", "brave.exe"),
            })];
        }
        if (OperatingSystem.IsMacOS())
            return ["/Applications/Chromium.app/Contents/MacOS/Chromium", "/Applications/Brave Browser.app/Contents/MacOS/Brave Browser"];
        return ["/usr/bin/chromium", "/usr/bin/chromium-browser", "/snap/bin/chromium", "/usr/bin/brave-browser", "/usr/bin/brave"];
    }
}

/// <summary>
/// The installed Edge or Chrome, driven with Playwright, hidden and with FlowDesk's own profile. Pictures, videos and
/// fonts are not loaded: only the text matters, and pages load faster without them.
/// </summary>
public sealed class PlaywrightBrowser(PlaywrightBrowserOptions? options = null, ILogger? logger = null) : IWebBrowser, Routines.IRoutineBrowser
{
    private readonly PlaywrightBrowserOptions _options = options ?? new PlaywrightBrowserOptions();
    private readonly ILogger _log = logger ?? NullLogger.Instance;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IPlaywright? _playwright;
    private IBrowserContext? _context;
    private string? _userAgent;

    /// <summary>A page with this much text when it has loaded is read without waiting for its scripts.</summary>
    private const int MostlyLoadedText = 1500;

    private string UserAgentFile => Path.Combine(_options.ProfileDirectory, "flowdesk-user-agent.txt");

    public async Task WarmUpAsync(CancellationToken cancellationToken)
    {
        await ContextAsync(cancellationToken);
        if (Volatile.Read(ref _open) == 0) CloseLater();
    }
    private int _open;
    private CancellationTokenSource? _idle;

    public async Task<WebPageRead> ReadAsync(string url, string script, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var context = await ContextAsync(cancellationToken);
        Interlocked.Increment(ref _open);
        IPage? page = null;
        try
        {
            page = await context.NewPageAsync();
            page.SetDefaultTimeout((float)timeout.TotalMilliseconds);
            using var stop = cancellationToken.Register(() => _ = page.CloseAsync());
            await page.GotoAsync(url, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = (float)timeout.TotalMilliseconds });
            // A page whose text is there is read at once. One that a script still fills in gets up to 2 seconds to go quiet.
            if (await page.EvaluateAsync<int>("() => document.body ? document.body.innerText.length : 0") < MostlyLoadedText)
            {
                try
                {
                    await page.WaitForLoadStateAsync(LoadState.NetworkIdle, new PageWaitForLoadStateOptions { Timeout = 2000 });
                }
                catch (TimeoutException) { /* some pages never go quiet: read what is there */ }
            }
            cancellationToken.ThrowIfCancellationRequested();
            var json = await page.EvaluateAsync<string>(script);
            return new WebPageRead(page.Url, json ?? "null");
        }
        catch (PlaywrightException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        finally
        {
            if (page is not null)
                try { await page.CloseAsync(); } catch (PlaywrightException) { /* closed already */ }
            if (Interlocked.Decrement(ref _open) == 0) CloseLater();
        }
    }

    public async Task<IPage> OpenTabAsync(CancellationToken cancellationToken)
    {
        var context = await ContextAsync(cancellationToken);
        Interlocked.Increment(ref _open);
        try
        {
            return await context.NewPageAsync();
        }
        catch
        {
            if (Interlocked.Decrement(ref _open) == 0) CloseLater();
            throw;
        }
    }

    public async Task CloseTabAsync(IPage page)
    {
        try { await page.CloseAsync(); } catch (PlaywrightException) { /* closed already */ }
        if (Interlocked.Decrement(ref _open) == 0) CloseLater();
    }

    private async Task<IBrowserContext> ContextAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _idle?.Cancel();
            if (_context is not null) return _context;
            _playwright ??= await Playwright.CreateAsync();
            Directory.CreateDirectory(_options.ProfileDirectory);

            // A hidden browser says so in its user agent ("HeadlessChrome"), which search engines treat as a robot, so it
            // gets the user agent of the same browser with a window. That is only known once it runs: it is remembered,
            // and the browser is started a second time only the first time, or after the browser was updated.
            _userAgent ??= RememberedUserAgent();
            var context = await LaunchAsync(_userAgent);
            var own = await OwnUserAgentAsync(context);
            if (own is not null && own != _userAgent)
            {
                _userAgent = own;
                Remember(own);
                await context.CloseAsync();
                context = await LaunchAsync(_userAgent);
            }

            await context.RouteAsync("**/*", route =>
                route.Request.ResourceType is "image" or "media" or "font" ? route.AbortAsync() : route.ContinueAsync());
            context.Close += (_, _) => _context = null;
            _context = context;
            return context;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The browser's own user agent with "HeadlessChrome" made "Chrome" (whatever user agent it was given).</summary>
    private async Task<string?> OwnUserAgentAsync(IBrowserContext context)
    {
        try
        {
            var page = context.Pages.Count > 0 ? context.Pages[0] : await context.NewPageAsync();
            var session = await context.NewCDPSessionAsync(page);
            var version = await session.SendAsync("Browser.getVersion");
            await session.DetachAsync();
            var agent = version?.GetProperty("userAgent").GetString();
            return string.IsNullOrEmpty(agent) ? null : agent.Replace("HeadlessChrome", "Chrome", StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is PlaywrightException or KeyNotFoundException or InvalidOperationException)
        {
            _log.LogDebug(ex, "Could not read the browser's user agent");
            return null;
        }
    }

    private string? RememberedUserAgent()
    {
        try
        {
            return File.Exists(UserAgentFile) ? File.ReadAllText(UserAgentFile).Trim() is { Length: > 0 } agent ? agent : null : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void Remember(string userAgent)
    {
        try
        {
            File.WriteAllText(UserAgentFile, userAgent);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogDebug(ex, "Could not remember the browser's user agent");
        }
    }

    /// <summary>How many times the browser was started (for tests).</summary>
    internal int Launches => Volatile.Read(ref _launches);
    private int _launches;

    private async Task<IBrowserContext> LaunchAsync(string? userAgent)
    {
        Interlocked.Increment(ref _launches);
        var launch = new BrowserTypeLaunchPersistentContextOptions
        {
            Headless = _options.Hidden,
            ExecutablePath = _options.ExecutablePath,
            UserAgent = userAgent,
            ViewportSize = new ViewportSize { Width = 1366, Height = 900 },
            // Web routines save files that a button starts downloading; web search never clicks.
            AcceptDownloads = true,
            Args = ["--disable-blink-features=AutomationControlled", "--no-first-run", "--no-default-browser-check", .. _options.MoreArguments],
        };
        if (_options.ExecutablePath is not null)
            return await _playwright!.Chromium.LaunchPersistentContextAsync(_options.ProfileDirectory, launch);

        Exception? last = null;
        foreach (var channel in _options.Channels)
        {
            try
            {
                launch.Channel = channel;
                var context = await _playwright!.Chromium.LaunchPersistentContextAsync(_options.ProfileDirectory, launch);
                _log.LogInformation("Web search uses the installed browser {Channel}", channel);
                return context;
            }
            catch (PlaywrightException ex)
            {
                _log.LogDebug(ex, "Could not start the browser {Channel}", channel);
                last = ex;
            }
        }
        foreach (var program in _options.OtherBrowsers.Where(File.Exists))
        {
            try
            {
                launch.Channel = null;
                launch.ExecutablePath = program;
                var context = await _playwright!.Chromium.LaunchPersistentContextAsync(_options.ProfileDirectory, launch);
                _log.LogInformation("Web search uses the installed browser {Program}", program);
                return context;
            }
            catch (PlaywrightException ex)
            {
                _log.LogDebug(ex, "Could not start the browser {Program}", program);
                last = ex;
            }
        }
        throw new InvalidOperationException(
            "FlowDesk's web search and web routines need Microsoft Edge, Google Chrome or Chromium installed on this computer, and none could be started.", last);
    }

    private void CloseLater()
    {
        var idle = new CancellationTokenSource();
        Interlocked.Exchange(ref _idle, idle)?.Cancel();
        _ = Task.Delay(_options.CloseWhenIdle, idle.Token).ContinueWith(async t =>
        {
            if (t.IsCanceled || Volatile.Read(ref _open) > 0) return;
            await _gate.WaitAsync();
            try
            {
                if (_context is { } context && Volatile.Read(ref _open) == 0 && !idle.IsCancellationRequested)
                {
                    _context = null;
                    await context.CloseAsync();
                    _log.LogDebug("Closed the web search browser after {Minutes:0} idle minutes", _options.CloseWhenIdle.TotalMinutes);
                }
            }
            catch (PlaywrightException) { }
            finally
            {
                _gate.Release();
            }
        }, TaskScheduler.Default);
    }

    public async ValueTask DisposeAsync()
    {
        _idle?.Cancel();
        if (_context is { } context)
            try { await context.CloseAsync(); } catch (PlaywrightException) { }
        _playwright?.Dispose();
        _gate.Dispose();
    }
}
