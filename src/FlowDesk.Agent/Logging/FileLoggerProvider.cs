using System.Collections;
using System.Globalization;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace FlowDesk.Agent.Logging;

public sealed class FileLoggerOptions
{
    /// <summary>Folder for the log files, e.g. %LocalAppData%\FlowDesk\logs.</summary>
    public required string Directory { get; init; }

    /// <summary>Files older than this are deleted.</summary>
    public int RetainDays { get; init; } = 14;

    /// <summary>When a day's file reaches this size, the day continues in a new file.</summary>
    public long MaxFileBytes { get; init; } = 10 * 1024 * 1024;

    public LogLevel MinimumLevel { get; init; } = LogLevel.Information;

    /// <summary>Write customer data in full (secrets are still masked). Off by default.</summary>
    public bool Detailed { get; init; }

    /// <summary>Test hook.</summary>
    public Func<DateTimeOffset> Clock { get; init; } = () => DateTimeOffset.Now;
}

/// <summary>
/// Writes log lines to one file per day (<c>flowdesk-20261207.log</c>), keeps <see cref="FileLoggerOptions.RetainDays"/>
/// days, and redacts as it writes: secrets always, customer data unless detailed logging is on.
/// Lines are queued and written on a background task, so logging never blocks the agent.
/// </summary>
public sealed class FileLoggerProvider : ILoggerProvider, ISupportExternalScope
{
    public const string FilePrefix = "flowdesk-";
    public const string FileExtension = ".log";

    private readonly FileLoggerOptions _options;
    private readonly Channel<string> _queue = Channel.CreateBounded<string>(new BoundedChannelOptions(20_000)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
    });
    private readonly Task _writer;
    private IExternalScopeProvider _scopes = new LoggerExternalScopeProvider();
    private long _queued, _written, _dropped;
    private volatile bool _detailed;
    private volatile int _minimumLevel;

    public FileLoggerProvider(FileLoggerOptions options)
    {
        _options = options;
        _detailed = options.Detailed;
        _minimumLevel = (int)options.MinimumLevel;
        Directory.CreateDirectory(options.Directory);
        _writer = Task.Run(WriteLoopAsync);
    }

    public string LogDirectory => _options.Directory;

    /// <summary>Whether customer data is written in full. Can change while running.</summary>
    public bool Detailed { get => _detailed; set => _detailed = value; }

    public LogLevel MinimumLevel { get => (LogLevel)_minimumLevel; set => _minimumLevel = (int)value; }

    /// <summary>The file today's lines go to (it may not exist until the first line is written).</summary>
    public string? CurrentFile { get; private set; }

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, ShortCategory(categoryName));

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

    /// <summary>Waits until every queued line is on disk, e.g. before the process dies of a crash.</summary>
    public bool Flush(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        var target = Interlocked.Read(ref _queued);
        while (Interlocked.Read(ref _written) < target)
        {
            if (DateTime.UtcNow >= deadline || _writer.IsCompleted) return false;
            Thread.Sleep(10);
        }
        return true;
    }

    public void Dispose()
    {
        _queue.Writer.TryComplete();
        _writer.Wait(TimeSpan.FromSeconds(3));
    }

    // ---- formatting ---------------------------------------------------------------------------

    private void Write<TState>(string category, LogLevel level, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        var detailed = _detailed;
        var message = Redact(Format(state, exception, formatter, detailed), detailed);

        var line = new StringBuilder(160);
        line.Append(_options.Clock().ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture))
            .Append(" [").Append(LevelName(level)).Append("] ")
            .Append(category);

        _scopes.ForEachScope((scope, builder) =>
        {
            var text = scope switch
            {
                null => null,
                IReadOnlyList<KeyValuePair<string, object?>> values => Format(values, detailed),
                _ => scope.ToString(),
            };
            if (!string.IsNullOrWhiteSpace(text)) builder.Append(" (").Append(LogRedactor.RedactSecrets(text)).Append(')');
        }, line);

        line.Append(": ").Append(Indent(message));
        if (exception is not null)
            line.AppendLine().Append("    ").Append(Indent(Redact(exception.ToString(), detailed)));
        line.AppendLine();

        if (_queue.Writer.TryWrite(line.ToString())) Interlocked.Increment(ref _queued);
        else Interlocked.Increment(ref _dropped);
    }

    /// <summary>Secrets always; the running task's customer data too, unless detailed logging is on.</summary>
    private static string Redact(string text, bool detailed)
    {
        text = LogRedactor.RedactSecrets(text);
        return detailed ? text : LogData.Mask(text);
    }

    private static string Format<TState>(TState state, Exception? exception, Func<TState, Exception?, string> formatter, bool detailed) =>
        state is IReadOnlyList<KeyValuePair<string, object?>> values && values.Any(v => v.Key == "{OriginalFormat}")
            ? Format(values, detailed)
            : formatter(state, exception);

    /// <summary>
    /// Fills in a message template ourselves rather than with the default formatter, so that
    /// <see cref="Sensitive"/> arguments come out in full only when detailed logging is on.
    /// </summary>
    internal static string Format(IReadOnlyList<KeyValuePair<string, object?>> values, bool detailed)
    {
        var template = values.FirstOrDefault(v => v.Key == "{OriginalFormat}").Value as string;
        if (template is null) return string.Join(", ", values.Select(v => $"{v.Key}={Render(v.Value, null, detailed)}"));

        var arguments = values.Where(v => v.Key != "{OriginalFormat}").Select(v => v.Value).ToList();
        var result = new StringBuilder(template.Length + 32);
        var next = 0;
        for (var i = 0; i < template.Length; i++)
        {
            var c = template[i];
            if (c == '{' && i + 1 < template.Length && template[i + 1] == '{') { result.Append('{'); i++; continue; }
            if (c == '}' && i + 1 < template.Length && template[i + 1] == '}') { result.Append('}'); i++; continue; }
            if (c != '{') { result.Append(c); continue; }

            var end = template.IndexOf('}', i);
            if (end < 0) { result.Append(template, i, template.Length - i); break; }

            var hole = template.AsSpan(i + 1, end - i - 1);
            var colon = hole.IndexOf(':');
            var format = colon >= 0 ? hole[(colon + 1)..].ToString() : null;
            result.Append(next < arguments.Count ? Render(arguments[next], format, detailed) : "{" + hole.ToString() + "}");
            next++;
            i = end;
        }
        return result.ToString();
    }

    private static string Render(object? value, string? format, bool detailed) => value switch
    {
        null => "(null)",
        Sensitive sensitive => sensitive.Render(detailed),
        string s => s,
        IFormattable formattable => formattable.ToString(format, CultureInfo.InvariantCulture),
        IEnumerable sequence => "[" + string.Join(", ", sequence.Cast<object?>().Select(v => Render(v, null, detailed))) + "]",
        _ => value.ToString() ?? "",
    };

    /// <summary>
    /// Continuation lines are indented, so text from a message can never pass for a log line of its
    /// own, and control characters (some native libraries leave NULs in their messages) are dropped.
    /// </summary>
    private static string Indent(string text)
    {
        if (text.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')))
            text = string.Concat(text.Where(c => !char.IsControl(c) || c is '\n' or '\r' or '\t'));
        text = text.TrimEnd();
        return text.Contains('\n') ? text.ReplaceLineEndings(Environment.NewLine + "    ") : text;
    }

    private static string LevelName(LogLevel level) => level switch
    {
        LogLevel.Trace => "TRC",
        LogLevel.Debug => "DBG",
        LogLevel.Information => "INF",
        LogLevel.Warning => "WRN",
        LogLevel.Error => "ERR",
        LogLevel.Critical => "CRT",
        _ => "???",
    };

    /// <summary>FlowDesk.Agent.Hosting.SocketAgentHost → SocketAgentHost.</summary>
    private static string ShortCategory(string category)
    {
        var generic = category.IndexOf('[');
        var name = generic >= 0 ? category[..generic] : category;
        var dot = name.LastIndexOf('.');
        return dot >= 0 && name.StartsWith("FlowDesk", StringComparison.Ordinal) ? name[(dot + 1)..] : name;
    }

    // ---- writing ------------------------------------------------------------------------------

    private async Task WriteLoopAsync()
    {
        DeleteOldFiles();
        FileStream? stream = null;
        StreamWriter? writer = null;
        string? day = null;
        var index = 0;

        try
        {
            while (await _queue.Reader.WaitToReadAsync())
            {
                var count = 0;
                while (_queue.Reader.TryRead(out var line))
                {
                    try
                    {
                        var today = _options.Clock().ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                        if (today != day)
                        {
                            writer?.Dispose();
                            (day, index) = (today, 0);
                            (stream, writer) = Open(day, ref index);
                            DeleteOldFiles();
                        }
                        else if (stream!.Length >= _options.MaxFileBytes)
                        {
                            writer!.Dispose();
                            index++;
                            (stream, writer) = Open(day, ref index);
                        }

                        var dropped = Interlocked.Exchange(ref _dropped, 0);
                        if (dropped > 0)
                            writer!.Write($"{_options.Clock():yyyy-MM-dd HH:mm:ss.fff zzz} [WRN] Logging: {dropped} lines were dropped because logging fell behind.{Environment.NewLine}");
                        writer!.Write(line);
                    }
                    catch (Exception)
                    {
                        // Disk full or the file is locked: lose the line rather than disturb the app.
                        writer?.Dispose();
                        (stream, writer, day) = (null, null, null);
                    }
                    count++;
                }

                try { writer?.Flush(); } catch (Exception) { /* as above */ }
                Interlocked.Add(ref _written, count);
            }
        }
        finally
        {
            writer?.Dispose();
        }
    }

    private (FileStream, StreamWriter) Open(string day, ref int index)
    {
        while (true)
        {
            var path = Path.Combine(_options.Directory, $"{FilePrefix}{day}{(index == 0 ? "" : "-" + index)}{FileExtension}");
            var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length >= _options.MaxFileBytes)
            {
                // Continue after the files already written today (FlowDesk was restarted).
                stream.Dispose();
                index++;
                continue;
            }
            CurrentFile = path;
            return (stream, new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = false });
        }
    }

    private void DeleteOldFiles()
    {
        try
        {
            var cutoff = _options.Clock().AddDays(-_options.RetainDays).UtcDateTime;
            foreach (var file in Directory.EnumerateFiles(_options.Directory, FilePrefix + "*" + FileExtension))
            {
                if (File.GetLastWriteTimeUtc(file) < cutoff)
                {
                    try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
            }
        }
        catch (Exception) { /* the folder vanished: nothing to clean */ }
    }

    private sealed class FileLogger(FileLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => provider._scopes.Push(state);

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None && logLevel >= provider.MinimumLevel;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            provider.Write(category, logLevel, eventId, state, exception, formatter);
        }
    }
}
