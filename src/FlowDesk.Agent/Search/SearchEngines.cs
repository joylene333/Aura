namespace FlowDesk.Agent.Search;

/// <summary>
/// A place to search: the address with the query put in, and the fixed script that reads the results off the page.
/// Scripts are FlowDesk's own, never written by a model, so a page cannot make FlowDesk run anything else.
/// </summary>
/// <param name="ResultsOnOwnSite">The results are pages of the same site (Wikipedia); otherwise links back to the engine are dropped.</param>
public sealed record SearchEngine(string Name, string UrlTemplate, string ResultsScript, bool ResultsOnOwnSite = false)
{
    public string UrlFor(string query) => UrlTemplate.Replace("{q}", Uri.EscapeDataString(query.Trim()), StringComparison.Ordinal);
}

public static class SearchEngines
{
    /// <summary>
    /// True when the page is a "prove you are a person" check (a captcha, an "unusual traffic" page or a bot challenge)
    /// rather than what was asked for. Shared by every script.
    /// </summary>
    public const string BlockedCheck = """
        const blocked = (() => {
          const text = ((document.title || '') + ' ' + (document.body ? document.body.innerText.slice(0, 3000) : '')).toLowerCase();
          if (/captcha|unusual traffic|verify (that )?you are (a )?human|are you a robot|not a robot|bots use duckduckgo|automated queries|confirm you are human|checking your browser|one last step/.test(text)) return true;
          if (location.pathname.includes('/sorry/') || location.pathname.includes('anomaly')) return true;
          return !!document.querySelector('iframe[src*="recaptcha"], iframe[src*="hcaptcha"], iframe[src*="challenges.cloudflare"], #challenge-form, .g-recaptcha, .h-captcha');
        })();
        """;

    private static string Results(string body) => $$"""
        () => {
          {{BlockedCheck}}
          const clean = s => (s || '').replace(/\s+/g, ' ').trim();
          const results = [];
          if (!blocked) {
            {{body}}
          }
          return JSON.stringify({ blocked, results });
        }
        """;

    /// <summary>DuckDuckGo's plain HTML page: no JavaScript needed, and the least quick to ask for a captcha.</summary>
    public static readonly SearchEngine DuckDuckGo = new("DuckDuckGo", "https://html.duckduckgo.com/html/?q={q}", Results("""
        for (const r of document.querySelectorAll('#links .result, .results .result')) {
          if (r.classList.contains('result--ad')) continue;
          const a = r.querySelector('a.result__a');
          if (!a) continue;
          let url = a.href;
          try { const u = new URL(a.href, location.href); url = u.searchParams.get('uddg') || u.href; } catch (e) {}
          results.push({ title: clean(a.innerText), url, snippet: clean(r.querySelector('.result__snippet')?.innerText) });
        }
        """));

    public static readonly SearchEngine Bing = new("Bing", "https://www.bing.com/search?q={q}&setlang=en", Results("""
        for (const r of document.querySelectorAll('#b_results > li.b_algo')) {
          const a = r.querySelector('h2 a');
          if (!a) continue;
          const snippet = r.querySelector('.b_caption p, .b_lineclamp2, .b_lineclamp3, .b_lineclamp4, .b_algoSlug, p');
          results.push({ title: clean(a.innerText), url: a.href, snippet: clean(snippet?.innerText) });
        }
        """));

    public static readonly SearchEngine Wikipedia = new("Wikipedia",
        "https://en.wikipedia.org/w/index.php?search={q}&fulltext=1&ns0=1", Results("""
        for (const r of document.querySelectorAll('.mw-search-result')) {
          const a = r.querySelector('.mw-search-result-heading a');
          if (!a) continue;
          results.push({ title: clean(a.innerText), url: a.href, snippet: clean(r.querySelector('.searchresult')?.innerText) });
        }
        """), ResultsOnOwnSite: true);

    /// <summary>The order FlowDesk tries them in: the next one only when the one before was blocked or found nothing.</summary>
    public static IReadOnlyList<SearchEngine> Default { get; } = [Bing, DuckDuckGo, Wikipedia];

    /// <summary>
    /// Reads a result page's own text: its title, and the headings, paragraphs, list items and table cells of its main
    /// part, without menus, headers, footers and side bars. Returns blocked for a bot check instead.
    /// </summary>
    public static readonly string PageText = $$"""
        () => {
          {{BlockedCheck}}
          if (blocked) return JSON.stringify({ blocked, title: document.title, text: '' });
          const main = document.querySelector('article, main, [role=main], #mw-content-text, #content, #main') || document.body;
          const skip = 'nav, header, footer, aside, form, [role=navigation], [role=banner], [role=contentinfo], [aria-hidden=true], .navbox, .reflist, .references';
          const lines = [];
          for (const el of main.querySelectorAll('h1, h2, h3, h4, p, li, td, th, pre, blockquote, dt, dd, figcaption')) {
            if (el.closest(skip)) continue;
            if (el.querySelector('p, li, td')) continue; // its own blocks are read on their own
            const t = (el.innerText || '').replace(/\s+/g, ' ').trim();
            if (t.length >= 3) lines.push(t);
          }
          let text = lines.join('\n');
          if (text.length < 200) text = (main.innerText || '').replace(/[ \t]+/g, ' ').replace(/\n\s*\n+/g, '\n').trim();
          return JSON.stringify({ blocked, title: document.title, text: text.slice(0, 30000) });
        }
        """;
}
