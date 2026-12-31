using System.Globalization;
using System.Text.Json;
using FlowDesk.Agent.Logging;
using FlowDesk.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowDesk.Agent;

/// <summary>Records what happened during a task, for audits and debugging.</summary>
public interface ISessionRecorder
{
    ISessionRecording Start(ComputerUseTaskRequest request);
}

public interface ISessionRecording : IDisposable
{
    /// <summary>The screen the model saw at this step.</summary>
    void Screenshot(int step, RawScreenshot screenshot);

    /// <summary>A step: an action, the model's message, a question, a refusal, ...</summary>
    void Event(int step, string kind, string message);

    void Finish(TaskResult result);
}

internal sealed class NullSessionRecording : ISessionRecording
{
    public static NullSessionRecording Instance { get; } = new();
    public void Screenshot(int step, RawScreenshot screenshot) { }
    public void Event(int step, string kind, string message) { }
    public void Finish(TaskResult result) { }
    public void Dispose() { }
}

/// <summary>
/// Writes each task to its own folder: <c>task.json</c> (the request without its API key),
/// <c>steps.jsonl</c> (one line per event), a JPEG per screenshot, and <c>result.json</c>.
/// Folders older than <see cref="RetainDays"/> are deleted when a new recording starts.
/// </summary>
/// <remarks>
/// Recordings show customer data, as the screen did; they are kept in the user's local profile and
/// never leave the PC. Secrets are masked in every text written.
/// </remarks>
public sealed class FileSessionRecorder(string directory, ILogger<FileSessionRecorder>? logger = null) : ISessionRecorder
{
    public int RetainDays { get; init; } = 7;
    public int ScreenshotMaxWidth { get; init; } = 1280;
    public int JpegQuality { get; init; } = 75;
    public Func<DateTimeOffset> Clock { get; init; } = () => DateTimeOffset.Now;

    public string Directory { get; } = directory;

    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    private static readonly JsonSerializerOptions Json = new(AgentSocketProtocol.JsonOptions) { WriteIndented = true };
    private static readonly JsonSerializerOptions Line = AgentSocketProtocol.JsonOptions;

    public ISessionRecording Start(ComputerUseTaskRequest request)
    {
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            DeleteOld();

            var now = Clock();
            var safeId = new string(request.TaskId.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_').Take(16).ToArray());
            var folder = Path.Combine(Directory, $"{now:yyyyMMdd-HHmmss}-{(safeId.Length > 0 ? safeId : "task")}");
            for (var n = 2; System.IO.Directory.Exists(folder); n++) folder = Path.Combine(Directory, $"{now:yyyyMMdd-HHmmss}-{safeId}-{n}");
            PrivateFiles.CreateFolder(folder);

            var task = NamedValues.Of(
                ("taskId", request.TaskId),
                ("startedAt", now),
                ("instructions", request.Instructions),
                ("application", request.Application),
                ("data", request.Data),
                ("llm", NamedValues.Of(request.Llm)),
                ("maxSteps", request.MaxSteps),
                ("timeoutSeconds", request.TimeoutSeconds),
                ("allowUserInput", request.AllowUserInput),
                ("requireApproval", request.RequireApproval));
            File.WriteAllText(Path.Combine(folder, "task.json"), LogRedactor.RedactSecrets(JsonSerializer.Serialize(task, Json)));
            _logger.LogInformation("Recording this task to {Folder}", folder);
            return new Recording(this, folder);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not start recording the task");
            return NullSessionRecording.Instance;
        }
    }

    private void DeleteOld() => DeleteOld(Directory, Clock().AddDays(-RetainDays).UtcDateTime, _logger);

    /// <summary>Deletes the recordings in <paramref name="directory"/> last written before <paramref name="cutoff"/> (desktop tasks and web runs alike).</summary>
    internal static void DeleteOld(string directory, DateTime cutoff, ILogger logger)
    {
        foreach (var folder in System.IO.Directory.EnumerateDirectories(directory))
        {
            try
            {
                if (System.IO.Directory.GetLastWriteTimeUtc(folder) < cutoff) System.IO.Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug(ex, "Could not delete the old recording {Folder}", folder);
            }
        }
    }

    private sealed class Recording(FileSessionRecorder owner, string folder) : ISessionRecording
    {
        private readonly StreamWriter _steps = new(Path.Combine(folder, "steps.jsonl"), append: true) { AutoFlush = true };
        private readonly Lock _gate = new();
        private int _screenshots;
        private bool _failed;

        public void Screenshot(int step, RawScreenshot screenshot) => Safely(() =>
        {
            var name = $"{Interlocked.Increment(ref _screenshots):0000}.jpg";
            var size = new ScreenScaler(screenshot.Size, owner.ScreenshotMaxWidth, int.MaxValue).Scaled;
            File.WriteAllBytes(Path.Combine(folder, name), ImageEncoder.ToJpeg(screenshot, size, owner.JpegQuality));
            Write(step, "screenshot", name);
        });

        public void Event(int step, string kind, string message) => Safely(() => Write(step, kind, LogRedactor.RedactSecrets(message)));

        public void Finish(TaskResult result) => Safely(() =>
        {
            File.WriteAllText(Path.Combine(folder, "result.json"), LogRedactor.RedactSecrets(JsonSerializer.Serialize(result, Json)));
            Write(result.StepsTaken, "result", $"{result.Outcome}: {LogRedactor.RedactSecrets(result.Summary)}");
        });

        private void Write(int step, string kind, string message)
        {
            var line = JsonSerializer.Serialize(NamedValues.Of(
                ("time", owner.Clock().ToString("O", CultureInfo.InvariantCulture)),
                ("step", step),
                ("kind", kind),
                ("message", message)), Line);
            lock (_gate) _steps.WriteLine(line);
        }

        /// <summary>A full disk must not stop the task: warn once and stop recording.</summary>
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
            lock (_gate) _steps.Dispose();
        }
    }
}
