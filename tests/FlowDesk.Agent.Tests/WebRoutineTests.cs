using System.Text;
using System.Text.Json;
using FlowDesk.Agent.Hosting;
using FlowDesk.Agent.Routines;
using FlowDesk.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FlowDesk.Agent.Tests;

/// <summary>
/// A legislation page built like the ones routines are for: a Category dropdown and a Search button that replaces the list
/// in place (after a delay), an unfiltered list that already mixes every category, 10 rows a page with page numbers and a
/// Next link that does nothing before the last page, PDF links beside other links, a file that comes back as an error
/// page, and a button that starts a download.
/// </summary>
public sealed class FakeLegislationSite : IAsyncDisposable
{
    private WebApplication? _app;
    public string Base { get; private set; } = "";
    public string Page => Base + "/legislation";
    public int Searches;

    public sealed record Item(string Title, string Category, string File);

    public static readonly IReadOnlyList<Item> Items = Build();

    private static List<Item> Build()
    {
        var items = new List<Item>();
        for (var n = 23; n >= 1; n--) items.Add(new($"Corporate Tax Decision No. {n} of 2026", "Corporate Tax", $"CT-Decision-{n}.pdf"));
        for (var n = 12; n >= 1; n--) items.Add(new($"VAT Guide {n}", "VAT", n == 7 ? "VAT-Broken.pdf" : $"VAT Guide {n}.pdf"));
        for (var n = 5; n >= 1; n--) items.Add(new($"Excise Tax Notice {n}", "Excise Tax", $"Excise-{n}.pdf"));
        // Newest first, the categories mixed, as an unfiltered list shows them.
        return items.Select((item, i) => (item, key: (i * 7919) % 41)).OrderBy(p => p.key).Select(p => p.item).ToList();
    }

    public static IEnumerable<Item> In(string category) => Items.Where(i => i.Category == category);

    private const string Html = """
        <!DOCTYPE html>
        <html><head><title>Legislation</title></head><body>
        <header><nav><a href="/">Home</a> <a href="/about">About us</a> <a href="/contact">Contact</a></nav></header>
        <main>
          <h1>Legislation</h1>
          <div class="filters">
            <label for="ddlCategory">Category</label>
            <select id="ddlCategory"><option value="0">All</option><option value="VAT">VAT</option><option value="Excise Tax">Excise Tax</option><option value="Corporate Tax">Corporate Tax</option></select>
            <label for="kw">Keyword</label> <input id="kw" type="text">
            <input type="button" id="btnSearch" value="Search">
            <button id="export" type="button">Export CSV</button>
          </div>
          <p id="found"></p>
          <div class="results"><div class="row header"><span>Title</span> <span>Category</span></div></div>
          <div class="pager"></div>
        </main>
        <footer><a href="/privacy">Privacy policy</a></footer>
        <script>
          let cat = '0';
          async function load(c, p) {
            const r = await fetch('/api/items?cat=' + encodeURIComponent(c) + '&page=' + p);
            const d = await r.json();
            const list = document.querySelector('.results');
            [...list.querySelectorAll('.row:not(.header)')].forEach(e => e.remove());
            for (const it of d.items) {
              const div = document.createElement('div');
              div.className = 'row';
              div.innerHTML = '<div class="title">' + it.title + '</div> <span class="tag">' + it.category + '</span> <span class="size">120 KB</span> ' +
                '<a href="/files/' + encodeURIComponent(it.file) + '"><img src="/pdf.png" alt=""></a> <a href="javascript:void(0)" title="Comments">Comments</a>';
              list.appendChild(div);
            }
            document.getElementById('found').textContent = d.total + ' Items found';
            const pager = document.querySelector('.pager');
            pager.innerHTML = '';
            for (let n = 1; n <= d.pages; n++) {
              if (n === p) { const s = document.createElement('span'); s.className = 'current'; s.textContent = n; pager.appendChild(s); }
              else { const a = document.createElement('a'); a.href = '#'; a.textContent = n; a.onclick = e => { e.preventDefault(); load(cat, n); }; pager.appendChild(a); }
              pager.appendChild(document.createTextNode(' '));
            }
            const next = document.createElement('a');
            next.textContent = 'Next';
            next.id = 'next';
            if (p < d.pages) {
              next.href = '#';
              // Like some real sites, Next does nothing on the page before the last.
              next.onclick = e => { e.preventDefault(); if (p + 1 < d.pages) load(cat, p + 1); };
            } else next.className = 'disabled';
            pager.appendChild(next);
          }
          document.getElementById('btnSearch').onclick = () => { cat = document.getElementById('ddlCategory').value; load(cat, 1); };
          document.getElementById('export').onclick = () => { location.href = '/export.csv'; };
          load('0', 1);
        </script>
        </body></html>
        """;

    public async Task StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        _app = builder.Build();
        var app = _app;
        app.MapGet("/legislation", () => Results.Content(Html, "text/html"));
        app.MapGet("/api/items", async (string cat, int page) =>
        {
            if (cat != "0") Interlocked.Increment(ref Searches);
            await Task.Delay(cat == "0" ? 50 : 700); // a search takes a moment, and the list is replaced when it answers
            var all = cat == "0" ? Items : Items.Where(i => i.Category == cat).ToList();
            var pages = Math.Max(1, (all.Count + 9) / 10);
            return Results.Json(new { total = all.Count, pages, items = all.Skip((page - 1) * 10).Take(10) });
        });
        app.MapGet("/files/{name}", (string name) => name == "VAT-Broken.pdf"
            ? Results.Content("<!DOCTYPE html><html><body>Something went wrong</body></html>", "text/html")
            : Items.Any(i => i.File == name)
                ? Results.Bytes(Encoding.ASCII.GetBytes($"%PDF-1.4\n% {name}\n%%EOF\n"), "application/pdf")
                : Results.NotFound());
        app.MapGet("/export.csv", (HttpContext c) =>
        {
            c.Response.Headers.ContentDisposition = "attachment; filename=\"legislation.csv\"";
            return Results.Text("title,category\nCT 1,Corporate Tax\n", "text/csv");
        });
        await app.StartAsync();
        Base = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null) await _app.DisposeAsync();
    }
}

/// <summary>Web routines in a real browser against <see cref="FakeLegislationSite"/>: replays (no model) and learning (a scripted model).</summary>
public sealed class WebRoutineBrowserTests : IAsyncLifetime
{
    private readonly FakeLegislationSite _site = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"flowdesk-routines-{Guid.NewGuid():N}");

    public Task InitializeAsync() => _site.StartAsync();

    public async Task DisposeAsync()
    {
        await _site.DisposeAsync();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private WebRoutineOptions Options => new() { DownloadFolder = Path.Combine(_root, "downloads"), AllowLocalPages = true };

    private WebRoutine Routine(string? categoryTarget = null) => new()
    {
        Name = "Legislation PDFs",
        Inputs = [new WebRoutineInput { Name = "category", Default = "Corporate Tax", Label = "Category" }],
        Steps =
        [
            new() { Action = WebRoutineActions.Open, Url = _site.Page },
            new() { Action = WebRoutineActions.Choose, Target = categoryTarget ?? "#ddlCategory", Label = "Category", Kind = "dropdown", Value = "{category}" },
            new() { Action = WebRoutineActions.Click, Target = "#btnSearch", Label = "Search", Kind = "button" },
            new() { Action = WebRoutineActions.Collect, Target = "div.results > div.row:not(.header)", Where = "{category}", FileTypes = ["pdf"] },
            new() { Action = WebRoutineActions.Download },
        ],
    };

    private static void AssertSavedAre(WebRoutineResult result, IEnumerable<FakeLegislationSite.Item> expected)
    {
        var saved = result.Files.Where(f => f.Status != WebRoutineFileStatus.Failed).Select(f => f.Name).Order().ToList();
        Assert.Equal(expected.Select(i => i.File).Order().ToList(), saved);
        foreach (var name in saved) Assert.StartsWith("%PDF", File.ReadAllText(Path.Combine(result.Folder!, name)));
    }

    [BrowserFact]
    public async Task Replays_a_routine_without_a_model_and_downloads_only_the_chosen_category_from_every_page()
    {
        await using var browser = RealBrowserSearchTests.Browser(Path.Combine(_root, "profile"));
        var model = new RepeatingChatClient("unused");
        var runner = new WebRoutineRunner(browser, new FakeAgentFactory(model), Options);

        var result = await runner.RunAsync(new WebRoutineRequest { RunId = "r1", Routine = Routine() }, CancellationToken.None);

        Assert.True(result.Outcome == WebRoutineOutcome.Succeeded, result.Message + "\n" + string.Join("\n", result.Log));
        Assert.Equal(0, result.ModelCalls);
        Assert.Equal(0, model.Calls);
        AssertSavedAre(result, FakeLegislationSite.In("Corporate Tax")); // 23 files over 3 pages, Next not needed
        Assert.All(result.Files, f => Assert.Equal(WebRoutineFileStatus.Saved, f.Status));
        Assert.Equal(Path.Combine(_root, "downloads", "Legislation PDFs"), result.Folder);
        Assert.Contains("23 links from 23 rows on 3 page(s)", string.Join("\n", result.Log));
        Assert.Equal(23, result.Links.Count);

        // Run again: everything is already there and nothing is fetched twice.
        var again = await runner.RunAsync(new WebRoutineRequest { RunId = "r2", Routine = Routine() }, CancellationToken.None);
        Assert.Equal(WebRoutineOutcome.Succeeded, again.Outcome);
        Assert.All(again.Files, f => Assert.Equal(WebRoutineFileStatus.AlreadyThere, f.Status));
        Assert.Contains("23 already there", again.Message);
    }

    [BrowserFact]
    public async Task An_input_changes_the_category_and_a_file_that_is_not_a_pdf_is_reported_not_saved()
    {
        await using var browser = RealBrowserSearchTests.Browser(Path.Combine(_root, "profile"));
        var runner = new WebRoutineRunner(browser, new FakeAgentFactory(new RepeatingChatClient("unused")), Options);

        var result = await runner.RunAsync(new WebRoutineRequest
        {
            RunId = "r1", Routine = Routine(), Inputs = new Dictionary<string, string> { ["category"] = "VAT" }, Folder = "vat/2026",
        }, CancellationToken.None);

        Assert.True(result.Outcome == WebRoutineOutcome.Succeeded, result.Message);
        AssertSavedAre(result, FakeLegislationSite.In("VAT").Where(i => i.File != "VAT-Broken.pdf"));
        var broken = Assert.Single(result.Files, f => f.Status == WebRoutineFileStatus.Failed);
        Assert.Equal("VAT-Broken.pdf", broken.Name);
        Assert.Contains("web page instead of the PDF", broken.Error);
        Assert.Contains("1 failed", result.Message);
        Assert.Equal(Path.Combine(_root, "downloads", "vat", "2026"), result.Folder);
        Assert.False(File.Exists(Path.Combine(result.Folder!, "VAT-Broken.pdf")));
        Assert.Contains(result.Files, f => f.Name == "VAT Guide 3.pdf"); // the address's %20 made spaces again
    }

    [BrowserFact]
    public async Task Without_searching_rows_of_other_categories_in_the_list_are_left_out()
    {
        await using var browser = RealBrowserSearchTests.Browser(Path.Combine(_root, "profile"));
        var runner = new WebRoutineRunner(browser, new FakeAgentFactory(new RepeatingChatClient("unused")), Options);
        var routine = new WebRoutine
        {
            Name = "Excise from the full list",
            Steps =
            [
                new() { Action = WebRoutineActions.Open, Url = _site.Page },
                new() { Action = WebRoutineActions.Collect, Target = "div.results > div.row:not(.header)", Where = "Excise Tax", FileTypes = ["pdf"] },
            ],
        };

        var result = await runner.RunAsync(new WebRoutineRequest { RunId = "r1", Routine = routine }, CancellationToken.None);

        Assert.True(result.Outcome == WebRoutineOutcome.Succeeded, result.Message);
        Assert.Equal(FakeLegislationSite.In("Excise Tax").Select(i => "/files/" + i.File).Order(),
            result.Links.Select(l => new Uri(l.Url).AbsolutePath).Order());
        Assert.Contains("rows of other kinds left out", string.Join("\n", result.Log));
        Assert.Contains("on 4 page(s)", string.Join("\n", result.Log)); // 40 rows; Next does nothing on page 3, the number 4 does
        Assert.Empty(result.Files);
        Assert.Equal(0, _site.Searches);
    }

    [BrowserFact]
    public async Task A_changed_selector_is_found_again_by_its_label_and_a_missing_option_fails_at_its_step()
    {
        await using var browser = RealBrowserSearchTests.Browser(Path.Combine(_root, "profile"));
        var runner = new WebRoutineRunner(browser, new FakeAgentFactory(new RepeatingChatClient("unused")), Options);

        var found = await runner.RunAsync(new WebRoutineRequest { RunId = "r1", Routine = Routine("#ctl00_OldCategoryId") }, CancellationToken.None);
        Assert.True(found.Outcome == WebRoutineOutcome.Succeeded, found.Message);
        Assert.Equal(23, found.Files.Count);

        var missing = await runner.RunAsync(new WebRoutineRequest
        {
            RunId = "r2", Routine = Routine(), Inputs = new Dictionary<string, string> { ["category"] = "Customs" },
        }, CancellationToken.None);
        Assert.Equal(WebRoutineOutcome.Failed, missing.Outcome);
        Assert.Equal(2, missing.FailedStep);
        Assert.Contains("Step 2", missing.Message);
        Assert.Contains("no option \"Customs\"", missing.Message);
        Assert.Contains("Corporate Tax", missing.Message); // the options it does have
    }

    [BrowserFact]
    public async Task A_button_that_starts_a_download_saves_the_file()
    {
        await using var browser = RealBrowserSearchTests.Browser(Path.Combine(_root, "profile"));
        var runner = new WebRoutineRunner(browser, new FakeAgentFactory(new RepeatingChatClient("unused")), Options);
        var routine = new WebRoutine
        {
            Name = "Export",
            Steps = [new() { Action = WebRoutineActions.Open, Url = _site.Page }, new() { Action = WebRoutineActions.ClickDownload, Target = "#export", Label = "Export CSV" }],
        };

        var result = await runner.RunAsync(new WebRoutineRequest { RunId = "r1", Routine = routine }, CancellationToken.None);

        Assert.True(result.Outcome == WebRoutineOutcome.Succeeded, result.Message);
        var file = Assert.Single(result.Files);
        Assert.Equal("legislation.csv", file.Name);
        Assert.Contains("Corporate Tax", File.ReadAllText(Path.Combine(result.Folder!, "legislation.csv")));
    }

    [BrowserFact]
    public async Task Learns_a_routine_from_one_run_with_the_model_and_replays_it_for_another_category_without_it()
    {
        await using var browser = RealBrowserSearchTests.Browser(Path.Combine(_root, "profile"));
        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("open", new() { ["address"] = _site.Page }),
            ScriptedChatClient.Call("choose", new() { ["field"] = 1, ["option"] = "Corporate Tax" }),
            ScriptedChatClient.Call("click", new() { ["field"] = 3 }),
            ScriptedChatClient.Call("collect", new() { ["list"] = "L1", ["only_rows_with"] = "Corporate Tax", ["file_types"] = "pdf" }),
            ScriptedChatClient.Call("download", new()),
            ScriptedChatClient.Call("finish", new() { ["summary"] = "Downloaded the Corporate Tax PDFs." }));
        var runner = new WebRoutineRunner(browser, new FakeAgentFactory(model), Options);

        var learned = await runner.RunAsync(new WebRoutineRequest
        {
            RunId = "learn", Name = "Legislation PDFs", Llm = new LlmSettings { Provider = "openai", Model = "test-model", ApiKey = "test-key" },
            Learn = $"On {_site.Page} choose Category = Corporate Tax, click Search and download every PDF in the results.",
        }, CancellationToken.None);

        Assert.True(learned.Outcome == WebRoutineOutcome.Succeeded, learned.Message + "\n" + string.Join("\n", learned.Log));
        Assert.Equal(6, learned.ModelCalls);
        AssertSavedAre(learned, FakeLegislationSite.In("Corporate Tax"));
        var routine = learned.Learned!;
        Assert.Equal([WebRoutineActions.Open, WebRoutineActions.Choose, WebRoutineActions.Click, WebRoutineActions.Collect, WebRoutineActions.Download],
            routine.Steps.Select(s => s.Action));
        var input = Assert.Single(routine.Inputs);
        Assert.Equal(("category", "Corporate Tax", "Category"), (input.Name, input.Default, input.Label));
        Assert.Equal("{category}", routine.Steps[1].Value);
        Assert.Equal("#ddlCategory", routine.Steps[1].Target);
        Assert.Equal("{category}", routine.Steps[3].Where);
        Assert.Equal(["pdf"], routine.Steps[3].FileTypes);
        Assert.StartsWith("Learned \"Legislation PDFs\" in 5 steps.", learned.Message);
        Assert.DoesNotContain("approval", learned.Message); // the server says what happens to the steps

        // What the model saw: the short view, with the fields numbered and the list's sample rows, not the whole page.
        var view = string.Join("\n", model.Requests[1].SelectMany(m => m.Contents.OfType<FunctionResultContent>()).Select(r => r.Result?.ToString()));
        Assert.Contains("[1] dropdown \"Category\" (chosen: All) options: All | VAT | Excise Tax | Corporate Tax", view);
        Assert.Contains("[3] button \"Search\"", view);
        Assert.Contains("[L1] 10 rows; links in the rows: 10 pdf; pages 1, 2, 3, 4 (showing 1), more pages follow", view);
        Assert.Contains("Text: Legislation · 40 Items found", view);
        Assert.DoesNotContain("About us", view); // the menu is left out
        Assert.DoesNotContain("Privacy policy", view);

        // The learned routine replays without the model, for another category.
        var replay = await runner.RunAsync(new WebRoutineRequest
        {
            RunId = "replay", Routine = routine, Inputs = new Dictionary<string, string> { ["category"] = "Excise Tax" },
        }, CancellationToken.None);
        Assert.True(replay.Outcome == WebRoutineOutcome.Succeeded, replay.Message + "\n" + string.Join("\n", replay.Log));
        Assert.Equal(0, replay.ModelCalls);
        AssertSavedAre(replay, FakeLegislationSite.In("Excise Tax"));
        Assert.Equal(6, model.Requests.Count);
    }


    private static readonly LlmSettings Llm = new() { Provider = "openai", Model = "test-model", ApiKey = "test-key" };

    private Func<ChatResponse>[] LearnScript(string category) =>
    [
        ScriptedChatClient.Call("open", new() { ["address"] = _site.Page }),
        ScriptedChatClient.Call("choose", new() { ["field"] = 1, ["option"] = category }),
        ScriptedChatClient.Call("click", new() { ["field"] = 3 }),
        ScriptedChatClient.Call("collect", new() { ["list"] = "L1", ["only_rows_with"] = category, ["file_types"] = "pdf" }),
        ScriptedChatClient.Call("download", new()),
        ScriptedChatClient.Call("finish", new() { ["summary"] = $"Downloaded the {category} PDFs." }),
    ];

    [BrowserFact]
    public async Task A_list_that_gives_nothing_fails_at_its_step_and_says_why()
    {
        await using var browser = RealBrowserSearchTests.Browser(Path.Combine(_root, "profile"));
        var options = new WebRoutineOptions { DownloadFolder = Path.Combine(_root, "downloads"), AllowLocalPages = true, StepTimeout = TimeSpan.FromSeconds(2) };
        var runner = new WebRoutineRunner(browser, new FakeAgentFactory(new RepeatingChatClient("unused")), options);
        var lines = new List<string>();

        // The list's rows are not on the page (the site changed, or the routine points elsewhere).
        var wrong = Routine();
        wrong = new WebRoutine { Name = wrong.Name, Inputs = wrong.Inputs, Steps = [.. wrong.Steps.Select(s => s.Action == WebRoutineActions.Collect
            ? new WebRoutineStep { Action = s.Action, Target = "div.gone > div.row", Where = s.Where, FileTypes = s.FileTypes } : s)] };
        var result = await runner.RunAsync(new WebRoutineRequest { RunId = "r1", Routine = wrong }, CancellationToken.None, lines.Add);
        Assert.Equal(WebRoutineOutcome.Failed, result.Outcome);
        Assert.Equal(4, result.FailedStep);
        Assert.Contains("Step 4 of \"Legislation PDFs\" could not be done: the list was not found on the page", result.Message);
        Assert.Empty(result.Files);
        // Each step was reported while it ran, the failure too.
        Assert.Equal(["1. Open " + _site.Page, "2. Choose \"Corporate Tax\" in \"Category\"", "3. Click \"Search\""], lines.Take(3));
        Assert.StartsWith("4. Failed: the list was not found", lines[^1]);

        // The rows are there, but none shows the value.
        var none = await runner.RunAsync(new WebRoutineRequest
        {
            RunId = "r2", Routine = new WebRoutine
            {
                Name = "Customs", Steps = [new() { Action = WebRoutineActions.Open, Url = _site.Page },
                    new() { Action = WebRoutineActions.Collect, Target = "div.results > div.row:not(.header)", Where = "Customs Duty", FileTypes = ["pdf"] }],
            },
        }, CancellationToken.None);
        Assert.Equal(WebRoutineOutcome.Failed, none.Outcome);
        Assert.Contains("none showing \"Customs Duty\"", none.Message);
    }

    [BrowserFact]
    public async Task A_request_in_plain_words_runs_the_saved_routine_it_matches_with_one_model_call()
    {
        await using var browser = RealBrowserSearchTests.Browser(Path.Combine(_root, "profile"));
        var model = new ScriptedChatClient(ScriptedChatClient.Say("""
            ```json
            {"routine": "legislation pdfs", "inputs": {"category": "Excise Tax", "unknown": "x"}}
            ```
            """));
        var runner = new WebRoutineRunner(browser, new FakeAgentFactory(model, checker: model), Options);
        var lines = new List<string>();

        var result = await runner.RunAsync(new WebRoutineRequest
        {
            RunId = "p1", Prompt = $"Open {_site.Page}, select the category as Excise Tax, click Search and download the PDF files", Llm = Llm,
            Candidates = [Routine(), new WebRoutine { Name = "Other", Steps = [new() { Action = WebRoutineActions.Open, Url = "https://example.org/" }] }],
        }, CancellationToken.None, lines.Add);

        Assert.True(result.Outcome == WebRoutineOutcome.Succeeded, result.Message + "\n" + string.Join("\n", result.Log));
        Assert.Equal(1, result.ModelCalls);
        Assert.Equal("Legislation PDFs", result.Used);
        Assert.Equal(new Dictionary<string, string> { ["category"] = "Excise Tax" }, result.UsedInputs);
        Assert.Null(result.Learned);
        AssertSavedAre(result, FakeLegislationSite.In("Excise Tax"));
        Assert.Contains("Using the saved routine \"Legislation PDFs\" with category = Excise Tax: its steps run without the model.", lines);
        // The model saw the request and the routines, as data.
        var asked = string.Join("\n", model.Requests[0].Select(m => m.Text));
        Assert.Contains("select the category as Excise Tax", asked);
        Assert.Contains("Routine \"Legislation PDFs\"", asked);
        Assert.Contains("4. Collect the PDF links of the list in rows showing \"{category}\"", asked);
    }

    [BrowserFact]
    public async Task A_value_the_request_did_not_give_is_the_routines_last_one_and_the_run_says_so()
    {
        await using var browser = RealBrowserSearchTests.Browser(Path.Combine(_root, "profile"));
        var model = new ScriptedChatClient(ScriptedChatClient.Say("""{"routine": "Legislation PDFs", "inputs": {}}"""));
        var runner = new WebRoutineRunner(browser, new FakeAgentFactory(model, checker: model), Options);
        var lines = new List<string>();

        var result = await runner.RunAsync(new WebRoutineRequest
        {
            RunId = "p4", Prompt = $"Open {_site.Page}, search and download the PDF files", Llm = Llm, Candidates = [Routine()],
        }, CancellationToken.None, lines.Add);

        Assert.True(result.Outcome == WebRoutineOutcome.Succeeded, result.Message + "\n" + string.Join("\n", result.Log));
        Assert.Equal(new Dictionary<string, string> { ["category"] = "Corporate Tax" }, result.UsedInputs);
        Assert.Contains("Using the saved routine \"Legislation PDFs\" with category = Corporate Tax (as last time: the request did not say): its steps run without the model.", lines);
        AssertSavedAre(result, FakeLegislationSite.In("Corporate Tax"));
    }

    [BrowserFact]
    public async Task A_request_no_saved_routine_does_is_done_with_the_model_and_its_steps_come_back()
    {
        await using var browser = RealBrowserSearchTests.Browser(Path.Combine(_root, "profile"));
        var model = new ScriptedChatClient([ScriptedChatClient.Say("""{"routine": null}"""), .. LearnScript("VAT")]);
        var runner = new WebRoutineRunner(browser, new FakeAgentFactory(model, checker: model), Options);

        var result = await runner.RunAsync(new WebRoutineRequest
        {
            RunId = "p2", Prompt = $"On {_site.Page} choose VAT, search and download the PDFs", Llm = Llm,
            Candidates = [new WebRoutine { Name = "Something else", Steps = [new() { Action = WebRoutineActions.Open, Url = _site.Page }] }],
        }, CancellationToken.None);

        Assert.True(result.Outcome == WebRoutineOutcome.Succeeded, result.Message + "\n" + string.Join("\n", result.Log));
        Assert.Equal(7, result.ModelCalls); // 1 to match, 6 to do it
        Assert.Null(result.Used);
        Assert.NotNull(result.Learned);
        Assert.False(result.Replaces);
        Assert.Equal(11, result.Files.Count(f => f.Status == WebRoutineFileStatus.Saved)); // VAT-Broken.pdf is not a PDF
    }

    [BrowserFact]
    public async Task A_saved_routine_that_no_longer_works_is_done_again_with_the_model_and_replaced()
    {
        await using var browser = RealBrowserSearchTests.Browser(Path.Combine(_root, "profile"));
        var options = new WebRoutineOptions { DownloadFolder = Path.Combine(_root, "downloads"), AllowLocalPages = true, StepTimeout = TimeSpan.FromSeconds(2) };
        var model = new ScriptedChatClient([ScriptedChatClient.Say("""{"routine": "Legislation PDFs", "inputs": {"category": "Excise Tax"}}"""), .. LearnScript("Excise Tax")]);
        var runner = new WebRoutineRunner(browser, new FakeAgentFactory(model, checker: model), options);
        var broken = Routine();
        broken = new WebRoutine { Name = broken.Name, Inputs = broken.Inputs, Steps = [.. broken.Steps.Select(s => s.Action == WebRoutineActions.Collect
            ? new WebRoutineStep { Action = s.Action, Target = "div.old-list > div.row", Where = s.Where, FileTypes = s.FileTypes } : s)] };

        var result = await runner.RunAsync(new WebRoutineRequest
        {
            RunId = "p3", Prompt = $"Open {_site.Page}, choose Excise Tax, search and download the PDFs", Llm = Llm, Candidates = [broken],
        }, CancellationToken.None);

        Assert.True(result.Outcome == WebRoutineOutcome.Succeeded, result.Message + "\n" + string.Join("\n", result.Log));
        Assert.Equal("Legislation PDFs", result.Used);
        Assert.True(result.Replaces);
        Assert.Equal("Legislation PDFs", result.Learned!.Name);
        Assert.Equal("div.results > div.row:not(.header)", result.Learned.Steps.Single(s => s.Action == WebRoutineActions.Collect).Target);
        Assert.Contains("did not work this time", result.Message);
        AssertSavedAre(result, FakeLegislationSite.In("Excise Tax"));
        Assert.Equal(7, result.ModelCalls);
    }

    [BrowserFact]
    public async Task Learning_that_collects_nothing_keeps_no_routine()
    {
        await using var browser = RealBrowserSearchTests.Browser(Path.Combine(_root, "profile"));
        var model = new ScriptedChatClient(
            ScriptedChatClient.Call("open", new() { ["address"] = _site.Page }),
            ScriptedChatClient.Call("collect", new() { ["list"] = "L1", ["only_rows_with"] = "Customs Duty", ["file_types"] = "pdf" }),
            ScriptedChatClient.Call("finish", new() { ["summary"] = "Done." }));
        var runner = new WebRoutineRunner(browser, new FakeAgentFactory(model), Options);

        var result = await runner.RunAsync(new WebRoutineRequest { RunId = "l1", Learn = $"On {_site.Page} download the Customs Duty PDFs", Llm = Llm },
            CancellationToken.None);

        Assert.Equal(WebRoutineOutcome.Failed, result.Outcome);
        Assert.Null(result.Learned);
        Assert.Contains("nothing was collected or downloaded, so the steps are not kept", result.Message);
        // The model was told, and the empty collect was not recorded.
        var told = string.Join("\n", model.Requests[2].SelectMany(m => m.Contents.OfType<FunctionResultContent>()).Select(r => r.Result?.ToString()));
        Assert.Contains("Nothing was collected: the list had 40 row(s), but none showing \"Customs Duty\"", told);
    }

    [Fact]
    public void A_learned_routine_is_named_after_what_it_gets_and_where_not_the_words_of_the_request()
    {
        Assert.Equal("Download pdf, xlsx files from Federal Tax Authority - Legislation (tax.gov.ae)",
            WebRoutineLearner.NameFrom("Federal Tax Authority - Legislation", "https://www.tax.gov.ae/en/Legislation.aspx", ["pdf", "PDF", "xlsx"]));
        Assert.Equal("Web routine from Orders (shop.example.com)", WebRoutineLearner.NameFrom("Orders", "https://shop.example.com/orders", []));
        Assert.Equal("Download csv files from shop.example.com", WebRoutineLearner.NameFrom("", "https://shop.example.com/", ["csv"]));
        Assert.Equal("Web routine", WebRoutineLearner.NameFrom(null, null, []));
        Assert.Equal("Web routine from " + new string('a', 50) + "… (a.example)", WebRoutineLearner.NameFrom(new string('a', 80), "https://a.example/", []));
    }

    [Fact]
    public void The_models_match_is_checked_against_the_saved_routines()
    {
        var routines = new[] { Routine() };
        Assert.Equal("Legislation PDFs", WebRoutineRunner.ParseMatch("""Sure: {"routine":"Legislation PDFs","inputs":{"Category":"VAT","x":"y"}}""", routines).Routine!.Name);
        Assert.Equal(new Dictionary<string, string> { ["category"] = "VAT" },
            WebRoutineRunner.ParseMatch("""{"routine":"Legislation PDFs","inputs":{"Category":"VAT","x":"y"}}""", routines).Inputs);
        Assert.Null(WebRoutineRunner.ParseMatch("""{"routine": null}""", routines).Routine);
        Assert.Null(WebRoutineRunner.ParseMatch("""{"routine": "Made up"}""", routines).Routine);
        Assert.Null(WebRoutineRunner.ParseMatch("no JSON here", routines).Routine);
        Assert.Null(WebRoutineRunner.ParseMatch("{not json}", routines).Routine);
    }

    [BrowserFact]
    public async Task Pages_on_this_computers_network_are_not_opened_unless_allowed()
    {
        await using var browser = RealBrowserSearchTests.Browser(Path.Combine(_root, "profile"));
        var runner = new WebRoutineRunner(browser, new FakeAgentFactory(new RepeatingChatClient("unused")),
            new WebRoutineOptions { DownloadFolder = Path.Combine(_root, "downloads") });

        var result = await runner.RunAsync(new WebRoutineRequest { RunId = "r1", Routine = Routine() }, CancellationToken.None);

        Assert.Equal(WebRoutineOutcome.Failed, result.Outcome);
        Assert.Equal(1, result.FailedStep);
        Assert.Contains("own network", result.Message);
    }
}

public class WebRoutineRulesTests
{
    private static WebRoutine Valid(params WebRoutineStep[] more) => new()
    {
        Name = "R",
        Inputs = [new WebRoutineInput { Name = "category", Default = "VAT" }],
        Steps = [new() { Action = WebRoutineActions.Open, Url = "https://example.com/list" }, .. more],
    };

    [Fact]
    public void A_routine_is_checked_before_it_runs()
    {
        Assert.Null(WebRoutineRules.Problem(Valid(new WebRoutineStep { Action = WebRoutineActions.Choose, Target = "#c", Value = "{category}" })));
        Assert.Contains("one of", WebRoutineRules.Problem(Valid(new WebRoutineStep { Action = "runScript" })));
        Assert.Contains("not one of the routine's inputs",
            WebRoutineRules.Problem(Valid(new WebRoutineStep { Action = WebRoutineActions.Choose, Target = "#c", Value = "{year}" })));
        Assert.Contains("starts by opening", WebRoutineRules.Problem(new WebRoutine
        {
            Name = "R", Steps = [new() { Action = WebRoutineActions.Click, Target = "#b" }],
        }));
        Assert.Contains("web address", WebRoutineRules.Problem(new WebRoutine
        {
            Name = "R", Steps = [new() { Action = WebRoutineActions.Open, Url = "file:///etc/passwd" }],
        }));
        Assert.Contains("collect needs", WebRoutineRules.Problem(Valid(new WebRoutineStep { Action = WebRoutineActions.Collect })));
        Assert.Contains("no steps", WebRoutineRules.Problem(new WebRoutine { Name = "R", Steps = [] }));
    }

    [Fact]
    public void Inputs_take_their_defaults_unless_a_run_gives_them()
    {
        var routine = Valid();
        Assert.Equal("VAT", WebRoutineRules.Values(routine, null).Values!["category"]);
        Assert.Equal("Excise Tax", WebRoutineRules.Values(routine, new Dictionary<string, string> { ["Category"] = " Excise Tax " }).Values!["category"]);
        Assert.Contains("no input named year", WebRoutineRules.Values(routine, new Dictionary<string, string> { ["year"] = "2026" }).Problem);
        Assert.Contains("one line", WebRoutineRules.Values(routine, new Dictionary<string, string> { ["category"] = "a\nb" }).Problem);
        Assert.Equal("Rows with VAT", WebRoutineRules.Fill("Rows with {category}", new Dictionary<string, string> { ["category"] = "VAT" }));
    }

    [Fact]
    public void Input_names_come_from_labels()
    {
        var taken = new HashSet<string>();
        Assert.Equal("category", WebRoutineRules.NameFor("Category:", taken));
        Assert.Equal("from_date", WebRoutineRules.NameFor("From date", taken));
        Assert.Equal("value_2026", WebRoutineRules.NameFor("2026", taken));
        taken.Add("category");
        Assert.Equal("category_2", WebRoutineRules.NameFor("Category", taken));
    }

    [Fact]
    public void File_and_folder_names_are_safe_everywhere_and_stay_in_the_downloads_folder()
    {
        Assert.Equal("a_b_c_.pdf", WebRoutineRules.SafeName("a/b:c?.pdf"));
        Assert.Equal("_CON.pdf", WebRoutineRules.SafeName("CON.pdf"));
        Assert.Equal("download", WebRoutineRules.SafeName(" .. "));
        Assert.EndsWith(".pdf", WebRoutineRules.SafeName(new string('x', 400) + ".pdf"));
        Assert.True(WebRoutineRules.SafeName(new string('x', 400) + ".pdf").Length <= WebRoutineRules.MaxFileName);

        var root = Path.Combine(Path.GetTempPath(), "routine-root");
        Assert.Equal(Path.Combine(root, "My routine"), WebRoutineRules.FolderFor(root, null, "My routine"));
        Assert.Equal(Path.Combine(root, "etc", "passwd"), WebRoutineRules.FolderFor(root, "../../etc/passwd", "R"));
        Assert.Equal(Path.Combine(root, "C_", "Windows"), WebRoutineRules.FolderFor(root, "C:\\Windows", "R"));
        Assert.Equal(Path.Combine(root, "routine"), WebRoutineRules.FolderFor(root, "/", "R"));
    }

    [Fact]
    public void File_names_come_from_the_server_or_the_address()
    {
        Assert.Equal("Decision 15.pdf", WebRoutineRules.NameFromUrl("https://x.example/Files/Decision%2015.pdf?v=2"));
        Assert.Null(WebRoutineRules.NameFromUrl("https://x.example/download.ashx?id=3"));
        Assert.Null(WebRoutineRules.NameFromUrl("https://x.example/files/"));
        Assert.Equal("report.pdf", WebRoutineRules.NameFromDisposition("attachment; filename=\"report.pdf\""));
        Assert.Equal("résumé.pdf", WebRoutineRules.NameFromDisposition("attachment; filename*=UTF-8''r%C3%A9sum%C3%A9.pdf"));
        Assert.Equal("evil.pdf", WebRoutineRules.NameFromDisposition("attachment; filename=\"..\\..\\evil.pdf\""));
    }

    [Fact]
    public void Steps_are_described_in_words()
    {
        var routine = Valid(
            new WebRoutineStep { Action = WebRoutineActions.Choose, Target = "#c", Label = "Category", Value = "{category}" },
            new WebRoutineStep { Action = WebRoutineActions.Collect, Target = ".row", Where = "{category}", FileTypes = ["pdf"] });
        Assert.Equal(
            ["1. Open https://example.com/list", "2. Choose \"{category}\" in \"Category\"", "3. Collect the PDF links of the list in rows showing \"{category}\", all pages"],
            WebRoutineRules.Describe(routine));
    }

    [Fact]
    public void Routines_travel_in_the_socket_protocol()
    {
        var frame = new SocketMessage
        {
            Type = AgentSocketProtocol.MessageTypes.RoutineStart,
            Routine = new WebRoutineRequest { RunId = "1", Routine = Valid(), Inputs = new Dictionary<string, string> { ["category"] = "VAT" } },
        };
        var json = JsonSerializer.Serialize(frame, AgentSocketProtocol.JsonOptions);
        Assert.Contains("\"type\":\"routine.start\"", json);
        Assert.Contains("\"action\":\"open\"", json);
        var back = JsonSerializer.Deserialize<SocketMessage>(json, AgentSocketProtocol.JsonOptions)!;
        Assert.Equal("VAT", back.Routine!.Inputs!["category"]);
        var result = JsonSerializer.Serialize(new WebRoutineResult { RunId = "1", Outcome = WebRoutineOutcome.Succeeded, Message = "ok" }, AgentSocketProtocol.JsonOptions);
        Assert.Contains("\"outcome\":\"succeeded\"", result);
    }

    [Fact]
    public void Older_page_views_are_shortened_in_the_conversation()
    {
        var history = new List<ChatMessage>
        {
            new(ChatRole.Tool, [new FunctionResultContent("1", "Opened x.\n\n" + LearnTools.ViewHeading + "\nPage: A\n[1] dropdown")]),
            new(ChatRole.Tool, [new FunctionResultContent("2", "Chose y.\n\n" + LearnTools.ViewHeading + "\nPage: B")]),
        };
        WebRoutineLearner.ShortenOldViews(history);
        Assert.Equal("Opened x. [Older view of the page removed.]", ((FunctionResultContent)history[0].Contents[0]).Result);
        Assert.Contains("Page: B", ((FunctionResultContent)history[1].Contents[0]).Result!.ToString());
    }
}

/// <summary>Runs against a real public website: set FLOWDESK_LIVE_SITE_TESTS=1 (with FLOWDESK_BROWSER_PATH if Edge or Chrome is not installed).</summary>
public sealed class LiveSiteFactAttribute : FactAttribute
{
    public LiveSiteFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("FLOWDESK_LIVE_SITE_TESTS") != "1")
            Skip = "Set FLOWDESK_LIVE_SITE_TESTS=1 to learn and replay a routine on a real website.";
    }
}

/// <summary>
/// The UAE Federal Tax Authority's Legislation page: an ASP.NET page whose Search replaces the list in place, whose
/// unfiltered list mixes every category, and whose Next link does not always work. The "model" here is scripted, but it
/// reads the same short view a real model gets, and takes the numbers of the fields from it.
/// </summary>
public sealed class LiveSiteRoutineTests
{
    private const string Legislation = "https://tax.gov.ae/en/Legislation.aspx";

    [LiveSiteFact]
    public async Task Learns_the_corporate_tax_pdfs_on_the_real_site_and_replays_another_category_without_the_model()
    {
        var root = Path.Combine(Path.GetTempPath(), $"flowdesk-live-{Guid.NewGuid():N}");
        await using var browser = RealBrowserSearchTests.Browser(Path.Combine(root, "profile"));
        ScriptedChatClient? model = null;
        string LastView() => model!.Requests[^1].SelectMany(m => m.Contents.OfType<FunctionResultContent>()).Last().Result!.ToString()!;
        int Number(string kind, string label) =>
            int.Parse(System.Text.RegularExpressions.Regex.Match(LastView(), $@"\[(\d+)\] {kind} ""{label}""").Groups[1].Value);
        string PdfList() => System.Text.RegularExpressions.Regex.Match(LastView(), @"\[(L\d+)\] \d+ rows; links in the rows: [^\n]*pdf").Groups[1].Value;
        Func<ChatResponse> Later(string name, Func<Dictionary<string, object?>> args) => () => ScriptedChatClient.Call(name, args())();
        model = new ScriptedChatClient(
            ScriptedChatClient.Call("open", new() { ["address"] = Legislation }),
            Later("choose", () => new() { ["field"] = Number("dropdown", "Category"), ["option"] = "Corporate Tax" }),
            Later("click", () => new() { ["field"] = Number("button", "Search") }),
            Later("collect", () => new() { ["list"] = PdfList(), ["only_rows_with"] = "Corporate Tax", ["file_types"] = "pdf" }),
            ScriptedChatClient.Call("download", new()),
            ScriptedChatClient.Call("finish", new() { ["summary"] = "Downloaded the Corporate Tax legislation." }));
        var runner = new WebRoutineRunner(browser, new FakeAgentFactory(model), new WebRoutineOptions { DownloadFolder = Path.Combine(root, "downloads") });
        try
        {
            var learned = await runner.RunAsync(new WebRoutineRequest
            {
                RunId = "learn", Name = "FTA legislation PDFs", Llm = new LlmSettings { Provider = "openai", Model = "test-model", ApiKey = "test-key" },
                Learn = $"On {Legislation} choose Category = Corporate Tax, click Search, and download every PDF in the results, all pages.",
            }, CancellationToken.None);

            Assert.True(learned.Outcome == WebRoutineOutcome.Succeeded, learned.Message + "\n" + string.Join("\n", learned.Log));
            var saved = learned.Files.Where(f => f.Status == WebRoutineFileStatus.Saved).ToList();
            Assert.True(saved.Count > 30, $"Only {saved.Count} files: {learned.Message}");
            Assert.Equal(learned.Links.Count, learned.Files.Count);
            Assert.All(saved, f => Assert.StartsWith("%PDF", File.ReadAllText(Path.Combine(learned.Folder!, f.Name))[..4]));
            var routine = learned.Learned!;
            Assert.Equal("{category}", routine.Steps.Single(s => s.Action == WebRoutineActions.Collect).Where);
            Console.WriteLine(string.Join("\n", WebRoutineRules.Describe(routine)));
            Console.WriteLine(JsonSerializer.Serialize(routine, AgentSocketProtocol.JsonOptions));
            Console.WriteLine(learned.Message);

            var replay = await runner.RunAsync(new WebRoutineRequest
            {
                RunId = "replay", Routine = routine, Inputs = new Dictionary<string, string> { ["category"] = "Excise Tax" },
            }, CancellationToken.None);
            Assert.True(replay.Outcome == WebRoutineOutcome.Succeeded, replay.Message + "\n" + string.Join("\n", replay.Log));
            Assert.Equal(0, replay.ModelCalls);
            Assert.NotEmpty(replay.Files);
            Assert.All(replay.Files, f => Assert.NotEqual(WebRoutineFileStatus.Failed, f.Status));
            Console.WriteLine(replay.Message);
            Console.WriteLine(string.Join("\n", replay.Log));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }
}

public class WebRoutineHostTests
{
    private sealed class NoBrowser : IRoutineBrowser
    {
        public Task<Microsoft.Playwright.IPage> OpenTabAsync(CancellationToken cancellationToken) =>
            throw new InvalidOperationException("No browser in this test.");
        public Task CloseTabAsync(Microsoft.Playwright.IPage page) => Task.CompletedTask;
    }

    [Fact]
    public async Task Routines_run_in_their_own_lane_and_their_result_goes_back_to_the_server()
    {
        await using var server = await FakeSocketServer.StartAsync();
        var runner = new WebRoutineRunner(new NoBrowser(), new FakeAgentFactory(new ScriptedChatClient()));
        await using var host = new SocketAgentHost(new SocketAgentHostOptions { ServerUrl = server.Url, DeviceToken = FakeSocketServer.Token },
            new ComputerUseAgent(new FakeComputer(), new FakeAgentFactory(new ScriptedChatClient()), new NoAppsLauncher()), new NoAppsLauncher(),
            routines: runner);
        await host.StartAsync();
        Assert.Contains(AgentSocketProtocol.Features.WebRoutines, (await server.NextAsync(AgentSocketProtocol.MessageTypes.Hello)).Status!.Features);

        await server.SendAsync(new SocketMessage
        {
            Type = AgentSocketProtocol.MessageTypes.RoutineStart,
            Routine = new WebRoutineRequest
            {
                RunId = "run1",
                Routine = new WebRoutine { Name = "R", Steps = [new() { Action = WebRoutineActions.Open, Url = "https://example.com/" }] },
            },
        });
        var result = (await server.NextAsync(AgentSocketProtocol.MessageTypes.RoutineResult)).RoutineResult!;
        Assert.Equal("run1", result.RunId);
        Assert.Equal(WebRoutineOutcome.Failed, result.Outcome);
        Assert.Contains("could not start: No browser in this test.", result.Message);
    }

    /// <summary>A model that answers only when stopped.</summary>
    private sealed class HangingChatClient : IChatClient
    {
        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("unreachable");
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task A_routine_reports_its_progress_and_the_server_can_stop_it()
    {
        await using var server = await FakeSocketServer.StartAsync();
        var model = new HangingChatClient();
        var runner = new WebRoutineRunner(new NoBrowser(), new FakeAgentFactory(model, checker: model));
        await using var host = new SocketAgentHost(new SocketAgentHostOptions { ServerUrl = server.Url, DeviceToken = FakeSocketServer.Token },
            new ComputerUseAgent(new FakeComputer(), new FakeAgentFactory(new ScriptedChatClient()), new NoAppsLauncher()), new NoAppsLauncher(),
            routines: runner);
        await host.StartAsync();
        Assert.Contains(AgentSocketProtocol.Features.WebRoutinePrompts, (await server.NextAsync(AgentSocketProtocol.MessageTypes.Hello)).Status!.Features);

        await server.SendAsync(new SocketMessage
        {
            Type = AgentSocketProtocol.MessageTypes.RoutineStart,
            Routine = new WebRoutineRequest
            {
                RunId = "run3", Prompt = "Open https://example.com/ and download the PDFs",
                Llm = new LlmSettings { Provider = "openai", Model = "test-model", ApiKey = "test-key" },
                Candidates = [new WebRoutine { Name = "R", Steps = [new() { Action = WebRoutineActions.Open, Url = "https://example.com/" }] }],
            },
        });
        var progress = (await server.NextAsync(AgentSocketProtocol.MessageTypes.RoutineProgress)).RoutineProgress!;
        Assert.Equal("run3", progress.RunId);
        Assert.StartsWith("Checking the saved routines", progress.Text);

        await server.SendAsync(new SocketMessage { Type = AgentSocketProtocol.MessageTypes.RoutineCancel, RunId = "run3" });
        var result = (await server.NextAsync(AgentSocketProtocol.MessageTypes.RoutineResult)).RoutineResult!;
        Assert.Equal(("run3", WebRoutineOutcome.Cancelled), (result.RunId, result.Outcome));
    }

    [Fact]
    public async Task A_FlowDesk_without_routines_says_so()
    {
        await using var server = await FakeSocketServer.StartAsync();
        await using var host = new SocketAgentHost(new SocketAgentHostOptions { ServerUrl = server.Url, DeviceToken = FakeSocketServer.Token },
            new ComputerUseAgent(new FakeComputer(), new FakeAgentFactory(new ScriptedChatClient()), new NoAppsLauncher()), new NoAppsLauncher());
        await host.StartAsync();
        Assert.DoesNotContain(AgentSocketProtocol.Features.WebRoutines, (await server.NextAsync(AgentSocketProtocol.MessageTypes.Hello)).Status!.Features);

        await server.SendAsync(new SocketMessage
        {
            Type = AgentSocketProtocol.MessageTypes.RoutineStart,
            Routine = new WebRoutineRequest { RunId = "run2", Learn = "Do something." },
        });
        var result = (await server.NextAsync(AgentSocketProtocol.MessageTypes.RoutineResult)).RoutineResult!;
        Assert.Equal(WebRoutineOutcome.Failed, result.Outcome);
        Assert.Contains("not available", result.Message);
    }

    [Fact]
    public void The_routine_frames_are_what_the_python_server_sends_and_reads()
    {
        // As flowdesk_server/routines.py sends it.
        var start = JsonSerializer.Deserialize<SocketMessage>("""
            {"type":"routine.start","routine":{"runId":"r9","inputs":{"category":"VAT"},"folder":"vat",
             "routine":{"name":"Legislation","inputs":[{"name":"category","default":"Corporate Tax","label":"Category"}],
                        "steps":[{"action":"open","url":"https://example.com/"},{"action":"collect","target":".row","where":"{category}","fileTypes":["pdf"],"allPages":true}]}}}
            """, AgentSocketProtocol.JsonOptions)!;
        Assert.Equal(AgentSocketProtocol.MessageTypes.RoutineStart, start.Type);
        Assert.Equal("VAT", start.Routine!.Inputs!["category"]);
        Assert.Equal(["pdf"], start.Routine.Routine!.Steps[1].FileTypes);

        var prompt = JsonSerializer.Deserialize<SocketMessage>("""
            {"type":"routine.start","routine":{"runId":"r10","prompt":"Open https://example.com/ and get the PDFs",
             "llm":{"provider":"openai","model":"test-model","apiKey":"k"},
             "candidates":[{"name":"Legislation","inputs":[],"steps":[{"action":"open","url":"https://example.com/"}]}]}}
            """, AgentSocketProtocol.JsonOptions)!;
        Assert.Equal("Legislation", Assert.Single(prompt.Routine!.Candidates!).Name);
        var cancel = JsonSerializer.Deserialize<SocketMessage>("""{"type":"routine.cancel","runId":"r10"}""", AgentSocketProtocol.JsonOptions)!;
        Assert.Equal("r10", cancel.RunId);
        using var progress = JsonDocument.Parse(JsonSerializer.Serialize(new SocketMessage
        {
            Type = AgentSocketProtocol.MessageTypes.RoutineProgress, RoutineProgress = new WebRoutineProgress { RunId = "r10", Text = "1. Open" },
        }, AgentSocketProtocol.JsonOptions));
        Assert.Equal("1. Open", progress.RootElement.GetProperty("routineProgress").GetProperty("text").GetString());
        using var used = JsonDocument.Parse(JsonSerializer.Serialize(new WebRoutineResult
        {
            RunId = "r10", Outcome = WebRoutineOutcome.Succeeded, Message = "ok", Used = "Legislation", Replaces = true,
            UsedInputs = new Dictionary<string, string> { ["category"] = "VAT" },
        }, AgentSocketProtocol.JsonOptions));
        Assert.Equal(("Legislation", true, "VAT"), (used.RootElement.GetProperty("used").GetString(), used.RootElement.GetProperty("replaces").GetBoolean(),
            used.RootElement.GetProperty("usedInputs").GetProperty("category").GetString()));

        var json = JsonSerializer.Serialize(new SocketMessage
        {
            Type = AgentSocketProtocol.MessageTypes.RoutineResult,
            RoutineResult = new WebRoutineResult
            {
                RunId = "r9", Outcome = WebRoutineOutcome.Succeeded, Message = "ok", Folder = "/d", Duration = TimeSpan.FromSeconds(3.5),
                Files = [new WebRoutineFile { Name = "a.pdf", Url = "https://e.org/a.pdf", Status = WebRoutineFileStatus.AlreadyThere, Bytes = 10 }],
            },
        }, AgentSocketProtocol.JsonOptions);
        using var doc = JsonDocument.Parse(json);
        var result = doc.RootElement.GetProperty("routineResult");
        Assert.Equal("routine.result", doc.RootElement.GetProperty("type").GetString());
        Assert.Equal("alreadyThere", result.GetProperty("files")[0].GetProperty("status").GetString());
        Assert.Equal("00:00:03.5000000", result.GetProperty("duration").GetString());
    }
}
