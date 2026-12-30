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
    public string? BingQuery { get; private set; }
    public int CaptchaCalls;
    public string? UserAgent { get; private set; }

    public async Task StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls($"http://{System.Net.IPAddress.Loopback}:0");
        builder.Logging.ClearProviders();
        _app = builder.Build();
        var app = _app;
        // Results point at this computer by its name, so they are not the engine's own pages (served by its address).
        string Page(HttpContext c) => $"http://{new Uri("http://loopback").Host}:{c.Connection.LocalPort}";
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
            BingQuery = c.Request.QueryString.Value;
            if (c.Request.Query["q"].ToString().Contains("rate", StringComparison.OrdinalIgnoreCase))
                return Results.Content($$"""
                    <html><body><ol id="b_results">
                      <li class="b_algo"><h2><a href="{{Page(c)}}/rates">Silver rate today in Lakeside</a></h2><div class="b_caption"><p>Silver was 88.00 a gram last week.</p></div></li>
                    </ol></body></html>
                    """, "text/html");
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
        app.MapGet("/rates", () => Results.Content(RatesPage, "text/html"));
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


    /// <summary>A page of prices built like many: today's rates in a table at the top, then a long table of earlier days
    /// (which repeats the question's words far more often), and tables used for layout.</summary>
    public const string RatesPage = """
        <html><head><title>Silver rate today in Lakeside</title></head><body>
        <nav><a href="/">Home</a> <a href="/gold">Gold rate</a></nav>
        <main><h1>Silver rate today in Lakeside</h1>
          <table><caption>Silver rate in Lakeside today</caption>
            <thead><tr><th>Weight</th><th>Today</th><th>Yesterday</th><th>Change</th></tr></thead>
            <tbody><tr><td>1 gram</td><td>95.40</td><td>94.10</td><td>+1.30</td></tr>
                   <tr><td>10 grams</td><td>954.00</td><td>941.00</td><td>+13.00</td></tr></tbody></table>
          <h2>Silver rate in Lakeside for the last 10 days</h2>
          <table><tr><th>Date</th><th>Silver rate per gram</th><th>Silver rate per 10 grams</th></tr>
            <tr><td>20 Dec</td><td>94.10 per gram</td><td>941.00 per 10 grams</td></tr>
            <tr><td>19 Dec</td><td>93.80 per gram</td><td>938.00 per 10 grams</td></tr>
            <tr><td>18 Dec</td><td>93.00 per gram</td><td>930.00 per 10 grams</td></tr>
            <tr><td>17 Dec</td><td>92.70 per gram</td><td>927.00 per 10 grams</td></tr>
            <tr><td>16 Dec</td><td>92.20 per gram</td><td>922.00 per 10 grams</td></tr>
            <tr><td>15 Dec</td><td>91.90 per gram</td><td>919.00 per 10 grams</td></tr>
            <tr><td>14 Dec</td><td>91.50 per gram</td><td>915.00 per 10 grams</td></tr>
            <tr><td>13 Dec</td><td>91.00 per gram</td><td>910.00 per 10 grams</td></tr>
            <tr><td>12 Dec</td><td>90.60 per gram</td><td>906.00 per 10 grams</td></tr>
            <tr><td>11 Dec</td><td>90.20 per gram</td><td>902.00 per 10 grams</td></tr></table>
          <p>The silver rate in Lakeside per gram changes every day: the silver rate per gram today in Lakeside is above.</p>
          <p>Silver rate per gram in Lakeside, silver rate per 10 grams in Lakeside, and the silver rate history in Lakeside.</p>
          <table class="layout"><tr><td><p>How the silver rate is set.</p><p>Rates follow the market.</p></td><td>Side note</td></tr></table>
          <table><tr><td><p>Wrapped value</p></td><td>Plain</td></tr></table>
        </main></body></html>
        """;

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

    internal static PlaywrightBrowser Browser(string profile, params string[] arguments) => new(new PlaywrightBrowserOptions
    {
        ProfileDirectory = profile, MoreArguments = arguments,
        ExecutablePath = Environment.GetEnvironmentVariable("FLOWDESK_BROWSER_PATH") is { Length: > 0 } path ? path : null,
    });

    internal static WebSearchOptions Options(params SearchEngine[] engines) =>
        new() { Engines = engines, BlockedRetryDelay = TimeSpan.FromMilliseconds(200), EngineSpacing = TimeSpan.Zero, AllowLocalPages = true };

    [BrowserFact]
    public async Task A_table_is_read_a_row_at_a_line_with_its_column_headings()
    {
        var profile = Path.Combine(Path.GetTempPath(), $"flowdesk-browser-{Guid.NewGuid():N}");
        await using var browser = Browser(profile);
        try
        {
            var read = await browser.ReadAsync(_site.Base + "/rates", SearchEngines.PageText, TimeSpan.FromSeconds(15), CancellationToken.None);
            var lines = System.Text.Json.JsonDocument.Parse(read.Json).RootElement.GetProperty("text").GetString()!.Split('\n');

            Assert.Equal("Silver rate today in Lakeside", lines[0]);
            Assert.Equal(["Silver rate in Lakeside today", "Weight | Today | Yesterday | Change",
                          "Weight: 1 gram | Today: 95.40 | Yesterday: 94.10 | Change: +1.30",
                          "Weight: 10 grams | Today: 954.00 | Yesterday: 941.00 | Change: +13.00"], lines[1..5]);
            Assert.Contains("Date: 18 Dec | Silver rate per gram: 93.00 per gram | Silver rate per 10 grams: 930.00 per 10 grams", lines);
            // A layout table: its paragraphs on their own, its plain cells together. One paragraph in a cell is its value.
            Assert.Contains("How the silver rate is set.", lines);
            Assert.Contains("Side note", lines);
            Assert.Contains("Wrapped value | Plain", lines);
            Assert.DoesNotContain("Wrapped value", lines);
            Assert.DoesNotContain(lines, l => l.Contains("Gold rate")); // the menu
        }
        finally
        {
            await browser.DisposeAsync();
            try { Directory.Delete(profile, recursive: true); } catch (IOException) { }
        }
    }

    [BrowserFact]
    public async Task Todays_value_at_the_top_of_a_page_reaches_the_model_and_the_search_asks_for_the_computers_country()
    {
        var profile = Path.Combine(Path.GetTempPath(), $"flowdesk-browser-{Guid.NewGuid():N}");
        await using var browser = Browser(profile);
        try
        {
            var writer = new ScriptedChatClient(ScriptedChatClient.Say("Silver is 95.40 a gram today [1]."));
            var options = Options(_site.Bing);
            var searcher = new WebSearcher(browser, new FakeAgentFactory(new ScriptedChatClient(), writer), new WebSearchOptions
            {
                Engines = options.Engines, BlockedRetryDelay = options.BlockedRetryDelay, EngineSpacing = TimeSpan.Zero,
                AllowLocalPages = true, Region = "IN", Passages = 3,
            });

            var result = await searcher.SearchAsync(new WebSearchRequest
            {
                SearchId = "rates", Query = "What is today's silver rate per gram in Lakeside",
                Llm = new LlmSettings { Provider = LlmProviders.OpenAICompatible, Model = "test-model", ApiKey = "" },
            }, CancellationToken.None);

            Assert.Equal(WebSearchOutcome.Succeeded, result.Outcome);
            Assert.EndsWith("&cc=IN", _site.BingQuery);
            var prompt = Assert.Single(writer.Requests).Last().Text;
            Assert.Contains("[1] Silver rate today in Lakeside (" + result.Sources[0].Url + "), the page, read now:", prompt);
            Assert.Contains("Weight: 1 gram | Today: 95.40 | Yesterday: 94.10", prompt); // the top, though the history repeats the words more
            Assert.DoesNotContain("88.00", prompt); // the engine's older summary is not needed: the page was read
        }
        finally
        {
            await browser.DisposeAsync();
            try { Directory.Delete(profile, recursive: true); } catch (IOException) { }
        }
    }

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
        Assert.Contains("need Microsoft Edge, Google Chrome or Chromium", error.Message);
    }
}
