using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using FlowDesk.Agent.Hosting;
using FlowDesk.Agent.Logging;
using FlowDesk.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowDesk.Agent;

/// <summary>Records what a web search or web routine did, for checking a run afterwards.</summary>
public interface IWebRunRecorder
{
    /// <param name="request">What was asked, without any API key; written as <c>request.json</c>.</param>
    IWebRunRecording Start(WebRunKind kind, string runId, object request);
}

public interface IWebRunRecording : IDisposable
{
    /// <summary>A line of what the run does. A picture of the page the run is on is taken with it, when there is one.</summary>
    void Line(string text);

    /// <summary>
    /// Takes pictures of a page with each line, until the returned handle is disposed, which takes a last one. The
    /// page is the run's own tab in FlowDesk's hidden browser, never the screen.
    /// </summary>
    IAsyncDisposable Watch(Func<CancellationToken, Task<byte[]>> picture);

    /// <param name="result">The result the server gets; written as <c>result.json</c>.</param>
    void Finish(string outcome, string summary, object result);
}

/// <summary>The recording of the web run going on in this flow of work, for the page it opens to take pictures with.</summary>
public static class WebRunRecording
{
    private static readonly AsyncLocal<IWebRunRecording?> CurrentRecording = new();

    /// <summary>Set by the host for the run it is doing; it flows into everything the run awaits.</summary>
    public static IWebRunRecording? Current
    {
        get => CurrentRecording.Value;
        set => CurrentRecording.Value = value;
    }
}

internal sealed class NullWebRunRecording : IWebRunRecording, IAsyncDisposable
{
    public static NullWebRunRecording Instance { get; } = new();
    public void Line(string text) { }
    public IAsyncDisposable Watch(Func<CancellationToken, Task<byte[]>> picture) => this;
    public void Finish(string outcome, string summary, object result) { }
    public void Dispose() { }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// Writes each web search and web routine to its own folder beside the desktop task recordings:
/// <c>request.json</c> (what was asked, never an API key), <c>steps.jsonl</c> (one line per thing the run did),
/// a JPEG of the run's page after each step (routines; the same picture twice is kept once) and <c>result.json</c>.
/// Folders older than <see cref="RetainDays"/> are deleted when a new recording starts.
/// </summary>
/// <remarks>
/// Like desktop recordings, these show what was on the pages, customer data included; they are only made when
/// recording is on, stay in the user's local profile and never leave the computer. Secrets are masked in every text.
/// </remarks>
public sealed class FileWebRunRecorder(string directory, ILogger<FileWebRunRecorder>? logger = null) : IWebRunRecorder
{
    public int RetainDays { get; init; } = 7;
    public int JpegQuality { get; init; } = 70;

    /// <summary>How long a picture may take before it is skipped, so a slow page never holds up a run.</summary>
    public TimeSpan PictureTimeout { get; init; } = TimeSpan.FromSeconds(5);

    public Func<DateTimeOffset> Clock { get; init; } = () => DateTimeOffset.Now;

    public string Directory { get; } = directory;

    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    private static readonly JsonSerializerOptions Json = new(AgentSocketProtocol.JsonOptions) { WriteIndented = true };
    private static readonly JsonSerializerOptions LineJson = AgentSocketProtocol.JsonOptions;

    public IWebRunRecording Start(WebRunKind kind, string runId, object request)
    {
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            FileSessionRecorder.DeleteOld(Directory, Clock().AddDays(-RetainDays).UtcDateTime, _logger);

            var now = Clock();
            var name = $"{now:yyyyMMdd-HHmmss}-web-{WebRunText.Name(kind)}-{WebRunText.ShortId(runId)}";
            var folder = Path.Combine(Directory, name);
            for (var n = 2; System.IO.Directory.Exists(folder); n++) folder = Path.Combine(Directory, $"{name}-{n}");
            System.IO.Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "request.json"), LogRedactor.RedactSecrets(JsonSerializer.Serialize(request, Json)));
            _logger.LogInformation("Recording this web {Kind} to {Folder}", WebRunText.Name(kind), folder);
            return new Recording(this, folder);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not start recording the web {Kind}", WebRunText.Name(kind));
            return NullWebRunRecording.Instance;
        }
    }

    private sealed class Recording(FileWebRunRecorder owner, string folder) : IWebRunRecording
    {
        private readonly StreamWriter _steps = new(Path.Combine(folder, "steps.jsonl"), append: true) { AutoFlush = true };
        private readonly Lock _gate = new();
        private readonly SemaphoreSlim _camera = new(1, 1);
        private Func<CancellationToken, Task<byte[]>>? _picture;
        private byte[]? _lastHash;
        private int _step;
        private bool _failed, _disposed;

        public string Folder => folder;

        public void Line(string text)
        {
            var step = Interlocked.Increment(ref _step);
            Safely(() => Write(step, "line", LogRedactor.RedactSecrets(text)));
            // A picture of the page as this step left it; when one is still being taken, this step goes without.
            if (Volatile.Read(ref _picture) is { } picture && _camera.Wait(0))
                _ = Task.Run(async () =>
                {
                    try { await PictureAsync(step, picture); }
                    finally { _camera.Release(); }
                });
        }

        public IAsyncDisposable Watch(Func<CancellationToken, Task<byte[]>> picture)
        {
            Volatile.Write(ref _picture, picture);
            return new Watching(this, picture);
        }

        private async Task EndWatchAsync(Func<CancellationToken, Task<byte[]>> picture)
        {
            // Wait for a picture under way, then take the last one: how the page was when the run left it.
            if (!await _camera.WaitAsync(owner.PictureTimeout)) return;
            try
            {
                if (Interlocked.CompareExchange(ref _picture, null, picture) != picture) return;
                await PictureAsync(Volatile.Read(ref _step), picture);
            }
            finally { _camera.Release(); }
        }

        private async Task PictureAsync(int step, Func<CancellationToken, Task<byte[]>> picture)
        {
            if (_failed || _disposed) return;
            try
            {
                using var timeout = new CancellationTokenSource(owner.PictureTimeout);
                var bytes = await picture(timeout.Token).WaitAsync(timeout.Token);
                if (bytes.Length == 0) return;
                var hash = SHA256.HashData(bytes);
                lock (_gate)
                {
                    if (_lastHash is not null && _lastHash.AsSpan().SequenceEqual(hash)) return; // the page did not change
                    _lastHash = hash;
                }
                var name = $"{step:0000}.jpg";
                for (var n = 2; File.Exists(Path.Combine(folder, name)); n++) name = $"{step:0000}-{n}.jpg";
                await File.WriteAllBytesAsync(Path.Combine(folder, name), bytes);
                Safely(() => Write(step, "picture", name));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // The page was closing or changing, or did not answer in time: this step goes without a picture.
                owner._logger.LogDebug(ex, "Could not take a picture of the page for the recording");
            }
        }

        public void Finish(string outcome, string summary, object result) => Safely(() =>
        {
            File.WriteAllText(Path.Combine(folder, "result.json"), LogRedactor.RedactSecrets(JsonSerializer.Serialize(result, Json)));
            Write(Volatile.Read(ref _step), "result", $"{outcome}: {LogRedactor.RedactSecrets(summary)}");
        });

        private void Write(int step, string kind, string message)
        {
            var line = JsonSerializer.Serialize(new
            {
                Time = owner.Clock().ToString("O", CultureInfo.InvariantCulture),
                Step = step,
                Kind = kind,
                Message = message,
            }, LineJson);
            lock (_gate)
            {
                if (!_disposed) _steps.WriteLine(line);
            }
        }

        /// <summary>A full disk must not stop the run: warn once and stop recording.</summary>
        private void Safely(Action action)
        {
            if (_failed) return;
            try { action(); }
            catch (Exception ex)
            {
                _failed = true;
                owner._logger.LogWarning(ex, "Recording stopped: could not write to {Folder}", folder);
            }
        }

        public void Dispose()
        {
            Volatile.Write(ref _picture, null);
            lock (_gate)
            {
                _disposed = true;
                _steps.Dispose();
            }
        }

        private sealed class Watching(Recording recording, Func<CancellationToken, Task<byte[]>> picture) : IAsyncDisposable
        {
            private int _done;

            public async ValueTask DisposeAsync()
            {
                if (Interlocked.Exchange(ref _done, 1) == 0) await recording.EndWatchAsync(picture);
            }
        }
    }
}
