namespace FlowDesk.Agent.Search;

/// <summary>FlowDesk's own browser for web searches: separate from the person's browser, their profile and their screen.</summary>
public interface IWebBrowser : IAsyncDisposable
{
    /// <summary>
    /// Opens the address in a new tab, waits for it to load, runs <paramref name="script"/> (a JavaScript function that
    /// returns a JSON string) in it, closes the tab, and returns the address it ended at with the script's result.
    /// </summary>
    Task<WebPageRead> ReadAsync(string url, string script, TimeSpan timeout, CancellationToken cancellationToken);

    /// <summary>Starts the browser if it is not running, so the next read does not wait for it.</summary>
    Task WarmUpAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <param name="Url">Where the page ended up, after redirects.</param>
/// <param name="Json">What the script returned.</param>
public sealed record WebPageRead(string Url, string Json);
