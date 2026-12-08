using Avalonia.Logging;
using Microsoft.Extensions.Logging;

namespace FlowDesk.Services;

/// <summary>Sends the UI framework's warnings and errors (binding failures, rendering problems) to FlowDesk's log.</summary>
public sealed class AvaloniaLogSink(ILogger logger) : ILogSink
{
    public bool IsEnabled(LogEventLevel level, string area) => level >= LogEventLevel.Warning;

    public void Log(LogEventLevel level, string area, object? source, string messageTemplate) =>
        Log(level, area, source, messageTemplate, []);

    public void Log(LogEventLevel level, string area, object? source, string messageTemplate, params object?[] propertyValues)
    {
        if (!IsEnabled(level, area)) return;
        // Avalonia's templates use the same {placeholder} syntax, filled in by position.
        logger.Log(level >= LogEventLevel.Error ? LogLevel.Error : LogLevel.Warning,
            "{Area}: " + messageTemplate.Trim(), [area, .. propertyValues]);
    }
}
