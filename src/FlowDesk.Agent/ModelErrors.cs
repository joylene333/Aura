using System.Text.RegularExpressions;

namespace FlowDesk.Agent;

/// <summary>
/// Tells the provider's "this model does not take images" error from other model errors, so that a desktop task, which
/// works from screenshots, can say plainly that it needs a model that can see. Providers word it in their own ways:
/// "image_url is only supported by certain models", "… is not a multimodal model", "model does not support images",
/// "image input is not supported", "At most 0 image(s) may be provided".
/// </summary>
internal static partial class ModelErrors
{
    [GeneratedRegex(@"(image|vision|multi-?modal)[^.\n]{0,80}?(not\s+(be\s+)?supported|unsupported|only\s+supported|not\s+enabled|not\s+available|not\s+allowed|disabled|missing\s+data\s+required)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexLimits.Milliseconds)]
    private static partial Regex NotSupported();

    [GeneratedRegex(@"not\s+a\s+multi-?modal|(does\s*n[o']t|cannot|can't|unable\s+to)\s+(support|accept|process|handle|read|take)\s+(image|vision)|no\s+vision|at\s+most\s+0\s+image|missing\s+data\s+required\s+for\s+image",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexLimits.Milliseconds)]
    private static partial Regex Refuses();

    /// <summary>Whether the error (or one it wraps) is the model refusing images.</summary>
    public static bool RefusesImages(Exception exception)
    {
        for (var ex = exception; ex is not null; ex = ex.InnerException)
            if (RegexLimits.Or(() => NotSupported().IsMatch(ex.Message) || Refuses().IsMatch(ex.Message), false)) return true;
        return false;
    }

    /// <summary>What a desktop task says when its model does not take images.</summary>
    public static string NoImagesMessage(string? model) =>
        $"The model \"{(string.IsNullOrWhiteSpace(model) ? "set on the server" : model.Trim())}\" does not accept images. " +
        "Desktop tasks need a model that can see the screen (a vision model): set one in FLOWDESK_LLM_MODEL on the FlowDesk " +
        "server. Web search and web routines work with this model.";
}
