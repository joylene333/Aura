namespace FlowDesk.Agent.Logging;

public enum SensitiveKind
{
    /// <summary>
    /// A value from the task or the person: text FlowDesk types, chat answers, the task's instructions and
    /// data. Hidden in normal logs; only its length is written.
    /// </summary>
    Data,

    /// <summary>
    /// Prose written by the model, such as its reasoning, questions and summaries. Kept in normal logs,
    /// but with the task's own values (<see cref="LogData"/>), quoted text, email addresses and long
    /// numbers masked.
    /// </summary>
    Text,
}

/// <summary>
/// Wraps a log argument that may hold customer data, so the file log can redact it. Pass it as a
/// message-template argument: <c>logger.LogInformation("Typed {Text}", Sensitive.Data(text))</c>.
/// </summary>
/// <remarks>
/// <see cref="ToString"/> always gives the redacted form, so a logger that knows nothing about this
/// type still writes nothing sensitive. Secrets are masked in every mode.
/// </remarks>
public readonly record struct Sensitive(string? Value, SensitiveKind Kind)
{
    public static Sensitive Data(string? value) => new(value, SensitiveKind.Data);
    public static Sensitive Text(string? value) => new(value, SensitiveKind.Text);

    /// <summary>The form written to the log: everything with <paramref name="detailed"/>, redacted otherwise.</summary>
    public string Render(bool detailed)
    {
        if (Value is null) return "(none)";
        if (detailed) return LogRedactor.RedactSecrets(Value);
        return Kind == SensitiveKind.Data
            ? LogRedactor.Describe(Value)
            : LogData.Mask(LogRedactor.MaskText(LogRedactor.RedactSecrets(Value)));
    }

    public override string ToString() => Render(detailed: false);
}
