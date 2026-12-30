using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using FlowDesk.Agent.Routines;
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
/// A list on one address, its files on another whose certificate only the browser trusts, as on a computer whose company
/// has its own certificate, or for a site that leaves out a part the browser finds by itself.
/// </summary>
public sealed class DownloadCertificateTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"flowdesk-certificate-{Guid.NewGuid():N}");
    private readonly ConcurrentQueue<string> _asked = new();
    private readonly byte[] _large = [.. "%PDF-1.4\n"u8, .. RandomNumberGenerator.GetBytes(3_000_000)];
    private WebApplication? _app;
    private string _page = "";
    private string _trust = "";

    public async Task InitializeAsync()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=files.example.org", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var certificate = X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), null);
        _trust = "--ignore-certificate-errors-spki-list=" + Convert.ToBase64String(SHA256.HashData(key.ExportSubjectPublicKeyInfo()));

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseKestrelHttpsConfiguration();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Listen(IPAddress.Loopback, 0);
            k.Listen(IPAddress.Loopback, 0, o => o.UseHttps(certificate));
        });
        builder.Logging.ClearProviders();
        _app = builder.Build();
        var files = "";
        _app.MapGet("/", () => Results.Content($"""
            <!DOCTYPE html><html><head><title>Lakeside papers</title></head><body><h1>Papers</h1><ul>
            <li>One <a href="{files}/one.pdf">Full text</a></li><li>Two <a href="{files}/two.pdf">Full text</a></li>
            <li>Three <a href="{files}/gone.pdf">Full text</a></li></ul></body></html>
            """, "text/html"));
        _app.MapGet("/{name}", (string name) =>
        {
            _asked.Enqueue(name);
            return name switch
            {
                "one.pdf" => Results.Bytes(_large, "application/pdf"),
                "two.pdf" => Results.Bytes(Encoding.ASCII.GetBytes("%PDF-1.4\n"), "application/pdf"),
                _ => Results.NotFound(),
            };
        });
        await _app.StartAsync();
        var places = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
        _page = places.First(a => a.StartsWith("http:", StringComparison.Ordinal));
        files = places.First(a => a.StartsWith("https:", StringComparison.Ordinal));
    }

    public async Task DisposeAsync()
    {
        if (_app is not null) await _app.DisposeAsync();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private async Task<WebRoutineResult> RunAsync(long? limit = null, params string[] arguments)
    {
        await using var browser = RealBrowserSearchTests.Browser(Path.Combine(_root, "profile"), arguments);
        var options = new WebRoutineOptions { DownloadFolder = Path.Combine(_root, "downloads"), AllowLocalPages = true };
        if (limit is { } bytes) options = new WebRoutineOptions { DownloadFolder = options.DownloadFolder, AllowLocalPages = true, MaxFileBytes = bytes };
        return await new WebRoutineRunner(browser, new FakeAgentFactory(new RepeatingChatClient("unused")), options).RunAsync(new WebRoutineRequest
        {
            RunId = "c1", Routine = new WebRoutine
            {
                Name = "Papers", Steps =
                [
                    new() { Action = WebRoutineActions.Open, Url = _page },
                    new() { Action = WebRoutineActions.Collect, Target = "ul > li", FileTypes = ["pdf"] },
                    new() { Action = WebRoutineActions.Download },
                ],
            },
        }, CancellationToken.None);
    }

    [BrowserFact]
    public async Task Files_whose_certificate_only_the_browser_trusts_are_downloaded_by_the_browser()
    {
        var result = await RunAsync(null, _trust);

        var saved = result.Files.Where(f => f.Status == WebRoutineFileStatus.Saved).Select(f => f.Name).Order();
        Assert.True(saved.SequenceEqual(["one.pdf", "two.pdf"]), result.Message + "\n" + string.Join("\n", result.Log));
        Assert.Equal(_large, await File.ReadAllBytesAsync(Path.Combine(result.Folder!, "one.pdf")));
        Assert.Equal("the site answered 404", Assert.Single(result.Files, f => f.Status == WebRoutineFileStatus.Failed).Error);
    }

    [BrowserFact]
    public async Task A_file_over_the_limit_is_refused_by_the_browser_too()
    {
        var result = await RunAsync(1_048_576, _trust);

        Assert.Equal("it is bigger than 1 MB", Assert.Single(result.Files, f => f.Name == "one.pdf").Error);
        Assert.Equal(WebRoutineFileStatus.Saved, Assert.Single(result.Files, f => f.Name == "two.pdf").Status);
    }

    [BrowserFact]
    public async Task A_certificate_the_browser_does_not_trust_is_never_accepted()
    {
        var result = await RunAsync();

        Assert.All(result.Files, f => Assert.Contains("the browser does not trust the site's certificate either (net::ERR_CERT_", f.Error));
        Assert.Equal(3, result.Files.Count);
        Assert.Empty(_asked);
    }
}
