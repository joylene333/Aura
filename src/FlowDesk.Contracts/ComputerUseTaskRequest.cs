using System.Reflection;
using System.Text.Json;

namespace FlowDesk.Contracts;

/// <summary>
/// A unit of desktop work the web app hands to FlowDesk, for example
/// "enter these scraped customer details into the legacy ERP".
/// </summary>
[Obfuscation(Exclude = true, ApplyToMembers = true)]
public sealed class ComputerUseTaskRequest
{
    /// <summary>Unique id chosen by the web app; echoed in every progress report and the result.</summary>
    public required string TaskId { get; init; }

    /// <summary>
    /// Plain-language instructions: what to open, which screens to visit, which fields to fill,
    /// how to save. The more step-by-step, the more reliable the run.
    /// </summary>
    public required string Instructions { get; init; }

    /// <summary>
    /// The data to enter, e.g. the scraped user details. Any JSON shape works; an object
    /// or an array of objects is easiest for the model to follow.
    /// </summary>
    public JsonElement? Data { get; init; }

    /// <summary>
    /// Optional application FlowDesk should open before it starts: its name in the computer's Start menu
    /// (for example "Excel"), a name from <see cref="ApplicationNames"/>, or one listed in FlowDesk's settings.
    /// </summary>
    public string? Application { get; init; }

    /// <summary>
    /// The names people use for applications on this computer, mapped on the server's admin page to the
    /// application's name as FlowDesk found it installed (for example "ERP" to "LegacyERP Client"). FlowDesk only
    /// opens applications it finds installed or that are listed in its own settings: these are names, never
    /// program paths or commands.
    /// </summary>
    public IReadOnlyDictionary<string, string>? ApplicationNames { get; init; }

    /// <summary>LLM to drive the agent with. Kept in memory for this task only; never stored.</summary>
    public required LlmSettings Llm { get; init; }

    /// <summary>
    /// An optional second model that sees pictures better, used only for hard looks: reading a board or a chart, finding
    /// where to click when nothing is listed there, checking a result. Any provider. Kept in memory for this task only;
    /// never stored.
    /// </summary>
    public LlmSettings? VisionLlm { get; init; }

    /// <summary>
    /// Tips about using applications, approved by a person on the server's admin page. FlowDesk gives the model those for
    /// the applications this task is about, as hints: the screen always wins.
    /// </summary>
    public IReadOnlyList<AppNote>? AppNotes { get; init; }

    /// <summary>Upper bound on agent steps (one step = one screenshot + model turn). Default 60.</summary>
    public int? MaxSteps { get; init; }

    /// <summary>Upper bound on wall-clock time. Default 15 minutes.</summary>
    public int? TimeoutSeconds { get; init; }

    /// <summary>
    /// Lets FlowDesk ask the person in the web app's chat for missing values or decisions while it
    /// works. Only honoured when the connection can carry questions (the WebSocket protocol can).
    /// </summary>
    public bool AllowUserInput { get; init; }

    /// <summary>
    /// FlowDesk must ask for approval in the chat before an irreversible step such as saving,
    /// submitting, posting or deleting. Implies <see cref="AllowUserInput"/>.
    /// </summary>
    public bool RequireApproval { get; init; }

    /// <summary>Free-form metadata the web app wants echoed back (user id, chat id, ...).</summary>
    public Dictionary<string, string>? Metadata { get; init; }
}

/// <summary>Which model to use and how to reach it.</summary>
[Obfuscation(Exclude = true, ApplyToMembers = true)]
public sealed class LlmSettings
{
    /// <summary>One of <see cref="LlmProviders"/>.</summary>
    public required string Provider { get; init; }

    /// <summary>Model id, or the deployment name for Azure OpenAI.</summary>
    public required string Model { get; init; }

    /// <summary>
    /// API key. Prefer a short-lived or narrowly scoped key per task. May be empty for an
    /// OpenAI-compatible server that needs none (for example a local model server).
    /// </summary>
    public required string ApiKey { get; init; }

    /// <summary>
    /// Endpoint. Required for Azure OpenAI (<c>https://{resource}.openai.azure.com</c>) and for an
    /// OpenAI-compatible server (its base URL, such as <c>https://openrouter.ai/api/v1</c> or
    /// <c>http://model-server:11434/v1</c>); optional for the others (a gateway or proxy URL).
    /// </summary>
    public string? Endpoint { get; init; }

    /// <summary>Maximum output tokens per model turn.</summary>
    public int? MaxOutputTokens { get; init; }

    /// <summary>
    /// What FlowDesk draws on the screenshots it sends to this model, to help it aim: one of <see cref="ScreenMarkModes"/>.
    /// Some models aim better with marks, others worse, so it belongs with the model. Default
    /// <see cref="ScreenMarkModes.Controls"/>. The screenshots people see are never marked.
    /// </summary>
    public string? ScreenMarks { get; init; }

    /// <summary>
    /// How FlowDesk works on web pages (a window showing a page, in any browser or app made of web pages): one of
    /// <see cref="WebPageModes"/>. A page's controls are often unnamed or missing, and some models do better aiming at
    /// the screenshot, so it belongs with the model. Default <see cref="WebPageModes.Controls"/>.
    /// </summary>
    public string? WebPages { get; init; }

    /// <summary>
    /// True when the endpoint is the model gateway of the application that sent the run (an OpenAI-compatible server),
    /// and the key a token for this one run. FlowDesk then says what each call is for, in the X-FlowDesk-Agent and
    /// X-FlowDesk-Step headers, and the gateway's refusals end the run with a plain message.
    /// </summary>
    public bool? ModelGateway { get; init; }

    /// <summary>What the run is, for the gateway (desktopTask, webSearch or webRoutine).</summary>
    public string? AgentKind { get; init; }

    /// <summary>Hides the key when the object is logged.</summary>
    public override string ToString() => $"{Provider}:{Model}";
}

/// <summary>How FlowDesk works on web pages (<see cref="LlmSettings.WebPages"/>).</summary>
public static class WebPageModes
{
    /// <summary>As in any other window: the page's control list, with the screenshot.</summary>
    public const string Controls = "controls";

    /// <summary>
    /// The screenshot and the page's text (read by OCR, as places to aim at), without the control list. What was typed
    /// is still read back from the focused field.
    /// </summary>
    public const string Pixels = "pixels";

    public static readonly IReadOnlyList<string> All = new[] { Controls, Pixels };

    /// <summary>The mode to use for a setting: an unknown or empty one means <see cref="Controls"/>.</summary>
    public static string Normalize(string? mode) =>
        All.FirstOrDefault(m => m.Equals(mode?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? Controls;
}

/// <summary>What FlowDesk draws on the model's screenshots (<see cref="LlmSettings.ScreenMarks"/>).</summary>
public static class ScreenMarkModes
{
    /// <summary>Plain screenshots.</summary>
    public const string Off = "off";

    /// <summary>A numbered box on each control of the control list, where FlowDesk can read the window's controls.</summary>
    public const string Controls = "controls";

    /// <summary>
    /// The numbered boxes, and where there is no control list (a canvas, a game, a remote desktop, a picture) a faint
    /// grid labelled with screenshot coordinates. Close-ups made with zoom are gridded too.
    /// </summary>
    public const string Grid = "grid";

    public static readonly IReadOnlyList<string> All = new[] { Off, Controls, Grid };

    /// <summary>The mode to use for a setting: an unknown or empty one means <see cref="Controls"/>.</summary>
    public static string Normalize(string? mode) =>
        All.FirstOrDefault(m => m.Equals(mode?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? Controls;
}

public static class LlmProviders
{
    public const string Anthropic = "anthropic";
    public const string OpenAI = "openai";
    public const string AzureOpenAI = "azure-openai";

    /// <summary>
    /// Any server that implements OpenAI's chat completions API at its own base URL: OpenRouter,
    /// vLLM, Ollama, LM Studio, LiteLLM and similar. The model must accept images and tool calls.
    /// </summary>
    public const string OpenAICompatible = "openai-compatible";

    public static readonly IReadOnlyList<string> All = new[] { Anthropic, OpenAI, AzureOpenAI, OpenAICompatible };
}
