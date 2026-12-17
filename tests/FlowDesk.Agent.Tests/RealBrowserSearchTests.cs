using FlowDesk.Agent.Search;
using FlowDesk.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FlowDesk.Agent.Tests;

/// <summary>
/// Runs with a real browser: set FLOWDESK_BROWSER_TESTS=1, and FLOWDESK_BROWSER_PATH to a Chrome or Chromium program
/// (otherwise the installed Edge or Chrome is used).
/// </summary>
public sealed class BrowserFactAttribute : FactAttribute
{
    public BrowserFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("FLOWDESK_BROWSER_TESTS") != "1")
            Skip = "Set FLOWDESK_BROWSER_TESTS=1 (and FLOWDESK_BROWSER_PATH if Edge or Chrome is not installed) to search with a real browser.";
    }
}

/// <summary>
/// Local pages built like the search engines' own (the same classes and layout), a captcha page, and result pages with
/// menus and footers around their text.
/// </summary>
public sealed class FakeSearchSite : IAsyncDisposable
{
    private WebApplication? _app;
    public string Base { get; private set; } = "";
    public int BingCalls;
    public int CaptchaCalls;
    public string? UserAgent { get; private set; }

    public async Task StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        _app = builder.Build();
        var app = _app;
        // Results point at "localhost", so they are not the engine's own pages (served as 127.0.0.1).
        string Page(HttpContext c) => $"http://localhost:{c.Connection.LocalPort}";
        app.MapGet("/ddg/html/", (HttpContext c) =>
        {
            UserAgent = c.Request.Headers.UserAgent;
            var q = c.Request.Query["q"].ToString();
            return Results.Content($$"""
                <html><head><title>{{q}} at DuckDuckGo</title></head><body>
                <div id="links" class="results">
                  <div class="result result--ad"><a class="result__a" href="https://ads.example.com/">Ad</a></div>
                  <div class="result results_links web-result"><div class="links_main">
                    <h2 class="result__title"><a class="result__a" href="//duckduckgo.com/l/?uddg={{Uri.EscapeDataString(Page(c) + "/tower")}}&rut=1">Eiffel Tower history</a></h2>
                    <a class="result__snippet" href="#">The tower was built from 1887 to 1889.</a></div></div>
                  <div class="result results_links web-result"><div class="links_main">
                    <h2 class="result__title"><a class="result__a" href="//duckduckgo.com/l/?uddg={{Uri.EscapeDataString(Page(c) + "/facts")}}&rut=2">Tower facts</a></h2>
                    <a class="result__snippet" href="#">330 metres tall.</a></div></div>
                </div></body></html>
                """, "text/html");
        });
        app.MapGet("/captcha/", () =>
        {
            Interlocked.Increment(ref CaptchaCalls);
            return Results.Content("<html><head><title>DuckDuckGo</title></head><body><form id=\"challenge-form\">" +
                                   "Unfortunately, bots use DuckDuckGo too. Please complete the following challenge.</form></body></html>", "text/html");
        });
        app.MapGet("/bing/search", (HttpContext c) =>
        {
            Interlocked.Increment(ref BingCalls);
            return Results.Content($$"""
                <html><body><ol id="b_results">
                  <li class="b_algo"><h2><a href="{{Page(c)}}/facts">Tower facts on Bing</a></h2><div class="b_caption"><p>Height and age.</p></div></li>
                  <li class="b_ad"><h2><a href="https://ads.example.com/">Ad</a></h2></li>
                </ol></body></html>
                """, "text/html");
        });
        app.MapGet("/tower", () => Results.Content("""
            <html><head><title>Eiffel Tower history</title></head><body>
            <header><nav><a href="/">Home</a> <a href="/shop">Shop our tower souvenirs</a></nav></header>
            <main><h1>The Eiffel Tower</h1>
              <p>The Eiffel Tower was built from 1887 to 1889 as the entrance arch to the 1889 World's Fair.</p>
              <p>It was designed by the engineering company of Gustave Eiffel.</p>
              <script>document.write('<p>Filled in by a script: it opened on 31 March 1889.</p>')</script>
            </main>
            <footer>Copyright and cookie notice</footer></body></html>
            """, "text/html"));
        app.MapGet("/facts", () => Results.Content(
            "<html><body><article><p>The tower is 330 metres tall and was the tallest man-made structure until 1930.</p></article></body></html>",
            "text/html"));
        await app.StartAsync();
        Base = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null) await _app.DisposeAsync();
    }


    public SearchEngine DuckDuckGo => SearchEngines.DuckDuckGo with { UrlTemplate = Base + "/ddg/html/?q={q}" };
    public SearchEngine Captcha => SearchEngines.DuckDuckGo with { UrlTemplate = Base + "/captcha/?q={q}" };
    public SearchEngine Bing => SearchEngines.Bing with { UrlTemplate = Base + "/bing/search?q={q}" };
}

/// <summary>
/// The real scripts in a real browser, against local pages built like the engines' own (the same classes and layout),
/// a captcha page, and result pages with menus and footers around their text. The engines themselves are not reached.
/// </summary>
public sealed class RealBrowserSearchTests : IAsyncLifetime
{
    private readonly FakeSearchSite _site = new();

    public Task InitializeAsync() => _site.StartAsync();

    public async Task DisposeAsync() => await _site.DisposeAsync();

    internal static PlaywrightBrowser Browser(string profile) => new(new PlaywrightBrowserOptions
    {
        ProfileDirectory = profile,
        ExecutablePath = Environment.GetEnvironmentVariable("FLOWDESK_BROWSER_PATH") is { Length: > 0 } path ? path : null,
    });

    internal static WebSearchOptions Options(params SearchEngine[] engines) =>
        new() { Engines = engines, BlockedRetryDelay = TimeSpan.FromMilliseconds(200), EngineSpacing = TimeSpan.Zero, AllowLocalPages = true };

    [BrowserFact]
    public async Task Finds_reads_and_cites_pages_with_the_real_scripts_in_a_real_browser()
    {
        var profile = Path.Combine(Path.GetTempPath(), $"flowdesk-browser-{Guid.NewGuid():N}");
        await using var browser = Browser(profile);
        try
        {
            var ddg = _site.DuckDuckGo;
            var writer = new ScriptedChatClient(ScriptedChatClient.Say("It was built from 1887 to 1889 [1] and is 330 metres tall [2]."));
            var searcher = new WebSearcher(browser, new FakeAgentFactory(new ScriptedChatClient(), writer), Options(ddg));

            var result = await searcher.SearchAsync(new WebSearchRequest
            {
                SearchId = "real", Query = "Eiffel Tower built",
                Llm = new LlmSettings { Provider = LlmProviders.OpenAICompatible, Model = "test-model", ApiKey = "" },
            }, CancellationToken.None);

            Assert.Equal(WebSearchOutcome.Succeeded, result.Outcome);
            Assert.Equal(["Eiffel Tower history", "Tower facts"], result.Sources.Select(s => s.Title)); // the ad is left out
            Assert.Equal(new Uri(_site.Base).Port, new Uri(result.Sources[0].Url).Port);
            Assert.EndsWith("/tower", result.Sources[0].Url); // DuckDuckGo's redirect link unwrapped
            Assert.All(result.Sources, s => Assert.True(s.Read));

            var prompt = Assert.Single(writer.Requests).Last().Text;
            Assert.Contains("The Eiffel Tower was built from 1887 to 1889 as the entrance arch", prompt);
            Assert.Contains("Filled in by a script: it opened on 31 March 1889.", prompt); // what a script wrote is read too
            Assert.DoesNotContain("souvenirs", prompt); // menus are left out
            Assert.DoesNotContain("cookie notice", prompt);
            Assert.Contains("330 metres tall", prompt);

            // The engine sees an ordinary browser, not "HeadlessChrome".
            Assert.NotNull(_site.UserAgent);
            Assert.DoesNotContain("Headless", _site.UserAgent);
            Assert.Contains("Chrome/", _site.UserAgent);
        }
        finally
        {
            await browser.DisposeAsync();
            try { Directory.Delete(profile, recursive: true); } catch (IOException) { }
        }
    }

    [BrowserFact]
    public async Task A_captcha_page_is_recognised_tried_again_and_the_next_engine_answers()
    {
        var profile = Path.Combine(Path.GetTempPath(), $"flowdesk-browser-{Guid.NewGuid():N}");
        await using var browser = Browser(profile);
        try
        {
            var blocked = _site.Captcha;
            var bing = _site.Bing;
            var result = await new WebSearcher(browser, new FakeAgentFactory(new ScriptedChatClient()), Options(blocked, bing))
                .SearchAsync(new WebSearchRequest { SearchId = "c", Query = "tower height" }, CancellationToken.None);

            Assert.Equal(2, _site.CaptchaCalls); // tried again once, quietly
            Assert.Equal(1, _site.BingCalls);
            Assert.Equal("Bing", result.Engine);
            Assert.Equal("Tower facts on Bing", Assert.Single(result.Sources).Title);
            Assert.StartsWith("Here is what the search found for \"tower height\":", result.Answer);
        }
        finally
        {
            await browser.DisposeAsync();
            try { Directory.Delete(profile, recursive: true); } catch (IOException) { }
        }
    }

    [BrowserFact]
    public async Task The_browser_starts_once_when_its_user_agent_is_remembered_and_warms_up_without_a_page()
    {
        var profile = Path.Combine(Path.GetTempPath(), $"flowdesk-browser-{Guid.NewGuid():N}");
        var file = Path.Combine(profile, "flowdesk-user-agent.txt");
        try
        {
            // First time: started, its own user agent read, started again with it, and remembered.
            await using (var first = Browser(profile))
            {
                await first.WarmUpAsync(CancellationToken.None);
                Assert.Equal(2, first.Launches);
                Assert.True(File.Exists(file));
                Assert.DoesNotContain("Headless", File.ReadAllText(file));
            }

            // Next time (FlowDesk restarted): started once, and the site sees the remembered user agent.
            await using (var second = Browser(profile))
            {
                await second.WarmUpAsync(CancellationToken.None);
                await second.WarmUpAsync(CancellationToken.None); // already open
                await second.ReadAsync(_site.Base + "/ddg/html/?q=x", SearchEngines.PageText, TimeSpan.FromSeconds(15), CancellationToken.None);
                Assert.Equal(1, second.Launches);
                Assert.Equal(File.ReadAllText(file), _site.UserAgent);
            }

            // A remembered user agent that is out of date (the browser was updated) is put right.
            File.WriteAllText(file, "Mozilla/5.0 HeadlessChrome/1.0 out of date");
            await using (var third = Browser(profile))
            {
                await third.ReadAsync(_site.Base + "/ddg/html/?q=x", SearchEngines.PageText, TimeSpan.FromSeconds(15), CancellationToken.None);
                Assert.Equal(2, third.Launches);
                Assert.DoesNotContain("Headless", _site.UserAgent);
                Assert.Equal(File.ReadAllText(file), _site.UserAgent);
            }
        }
        finally
        {
            try { Directory.Delete(profile, recursive: true); } catch (IOException) { }
        }
    }

    [BrowserFact]
    public async Task Without_Edge_or_Chrome_another_installed_Chromium_is_used()
    {
        var chromium = Environment.GetEnvironmentVariable("FLOWDESK_BROWSER_PATH");
        if (string.IsNullOrEmpty(chromium)) return; // needs a known Chromium program
        var profile = Path.Combine(Path.GetTempPath(), $"flowdesk-browser-{Guid.NewGuid():N}");
        await using var browser = new PlaywrightBrowser(new PlaywrightBrowserOptions
        {
            ProfileDirectory = profile,
            Channels = ["no-such-channel"],
            OtherBrowsers = ["/no/such/browser", chromium],
        });
        try
        {
            var page = await browser.ReadAsync(_site.Base + "/facts", SearchEngines.PageText, TimeSpan.FromSeconds(15), CancellationToken.None);
            Assert.Contains("330 metres tall", page.Json);
        }
        finally
        {
            await browser.DisposeAsync();
            try { Directory.Delete(profile, recursive: true); } catch (IOException) { }
        }

        await using var none = new PlaywrightBrowser(new PlaywrightBrowserOptions
        {
            ProfileDirectory = profile, Channels = ["no-such-channel"], OtherBrowsers = ["/no/such/browser"],
        });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            none.ReadAsync(_site.Base + "/facts", SearchEngines.PageText, TimeSpan.FromSeconds(15), CancellationToken.None));
        Assert.Contains("needs Microsoft Edge, Google Chrome or Chromium", error.Message);
    }
}
