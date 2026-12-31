using System.Reflection;
using FlowDesk.Agent.Hosting;
using FlowDesk.Agent.Routines;
using FlowDesk.Agent.Search;
using FlowDesk.Agent.Tools;
using FlowDesk.Contracts;
using RoutinePage = FlowDesk.Agent.Routines.WebPage;

namespace FlowDesk.Agent;

/// <summary>
/// The names in FlowDesk's code that matter while it runs: the messages it exchanges with the server, its settings file,
/// what its page scripts return, and the tools and their arguments as the model sees them. An obfuscator, run when an
/// installer is made, must not rename them. They carry [Obfuscation(Exclude = true)], which most obfuscators follow;
/// this finds out whether the one used did.
/// </summary>
public static class KeptNames
{
    public const string Problem =
        "This copy of FlowDesk was damaged when its installer was made: the obfuscator renamed parts FlowDesk needs, " +
        "so it cannot work with the server. Make the installer again with those names kept (see docs/INSTALLER.md).";

    /// <summary>Each type whose names matter, with the name of one of its members.</summary>
    internal static readonly IReadOnlyList<(Type Type, string Member)> All =
    [
        // Sent to the server or received from it.
        (typeof(SocketMessage), nameof(SocketMessage.TaskId)),
        (typeof(ComputerSettings), nameof(ComputerSettings.OverlayColor)),
        (typeof(ListedApplication), nameof(ListedApplication.Arguments)),
        (typeof(ComputerUseTaskRequest), nameof(ComputerUseTaskRequest.Instructions)),
        (typeof(LlmSettings), nameof(LlmSettings.Provider)),
        (typeof(ProgressKind), nameof(ProgressKind.Thought)),
        (typeof(TaskProgress), nameof(TaskProgress.Message)),
        (typeof(TaskOutcome), nameof(TaskOutcome.InterruptedByUser)),
        (typeof(TaskResult), nameof(TaskResult.Summary)),
        (typeof(AppNote), nameof(AppNote.Note)),
        (typeof(TaskTiming), nameof(TaskTiming.ModelTurns)),
        (typeof(AgentState), nameof(AgentState.Busy)),
        (typeof(AgentStatus), nameof(AgentStatus.MachineName)),
        (typeof(UserInputKind), nameof(UserInputKind.Question)),
        (typeof(UserInputRequest), nameof(UserInputRequest.Prompt)),
        (typeof(UserReplyKind), nameof(UserReplyKind.Answered)),
        (typeof(UserInputReply), nameof(UserInputReply.RequestId)),
        (typeof(WebRoutine), nameof(WebRoutine.Steps)),
        (typeof(WebRoutineInput), nameof(WebRoutineInput.Name)),
        (typeof(WebRoutineStep), nameof(WebRoutineStep.Action)),
        (typeof(WebRoutineRequest), nameof(WebRoutineRequest.RunId)),
        (typeof(WebRoutineOutcome), nameof(WebRoutineOutcome.Failed)),
        (typeof(WebRoutineResult), nameof(WebRoutineResult.Outcome)),
        (typeof(WebRoutineProgress), nameof(WebRoutineProgress.RunId)),
        (typeof(WebRoutineFile), nameof(WebRoutineFile.Status)),
        (typeof(WebRoutineLink), nameof(WebRoutineLink.Url)),
        (typeof(WebSearchRequest), nameof(WebSearchRequest.Query)),
        (typeof(WebSearchOutcome), nameof(WebSearchOutcome.Failed)),
        (typeof(WebSearchResult), nameof(WebSearchResult.SearchId)),
        (typeof(WebSearchTiming), nameof(WebSearchTiming.Writing)),
        (typeof(WebSource), nameof(WebSource.Url)),

        // Kept in the settings file, read from text, or written as text.
        (typeof(AllowedApplication), nameof(AllowedApplication.Path)),
        (typeof(OverlayColor), nameof(OverlayColor.Green)),
        (typeof(VirtualKey), nameof(VirtualKey.Backspace)),
        (typeof(MouseButton), nameof(MouseButton.Middle)),

        // What the page scripts return.
        (typeof(PageField), nameof(PageField.Label)),
        (typeof(PagerInfo), nameof(PagerInfo.HasNext)),
        (typeof(PageList), nameof(PageList.RowsCss)),
        (typeof(PageView), nameof(PageView.Lists)),
        (typeof(RoutinePage.Quiet), nameof(RoutinePage.Quiet.Mutations)),
        (typeof(RoutinePage.RowLink), nameof(RoutinePage.RowLink.Href)),
        (typeof(RoutinePage.Row), nameof(RoutinePage.Row.Match)),
        (typeof(RoutinePage.RowsJson), nameof(RoutinePage.RowsJson.Rows)),
        (typeof(RoutinePage.NextPage), nameof(RoutinePage.NextPage.Current)),
        (typeof(RoutinePage.Fetched), nameof(RoutinePage.Fetched.TooBig)),
        (typeof(WebSearcher.Found), nameof(WebSearcher.Found.Snippet)),
        (typeof(WebSearcher.EngineResults), nameof(WebSearcher.EngineResults.Blocked)),
        (typeof(WebSearcher.PageText), nameof(WebSearcher.PageText.Title)),

        // The tools as the model sees them.
        (typeof(ComputerTools.FormField), nameof(ComputerTools.FormField.Checked)),
        (typeof(PositionScale.Button), "Click(x"),
        .. ComputerTools.KeptNames.Select(name => (typeof(ComputerTools), name)),
        .. LearnTools.KeptNames.Select(name => (typeof(LearnTools), name)),
    ];

    /// <summary>The names that were changed, as "Type.Member"; empty when they are all there.</summary>
    public static IReadOnlyList<string> Lost(params (Type Type, string Member)[] more) =>
        [.. All.Concat(more).Where(n => !IsThere(n.Type, n.Member)).Select(n => $"{n.Type.Name}.{n.Member}")];

    /// <summary>
    /// The member is there under its name ("Name"), or the method's argument is ("Method(argument"). The arguments a
    /// record is made with must match its properties too: that is how it is read from JSON.
    /// </summary>
    private static bool IsThere(Type type, string member)
    {
        const BindingFlags any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        if (member.Split('(') is [var method, var argument])
            return type.GetMethods(any).Any(m => m.Name == method && m.GetParameters().Any(p => p.Name == argument));
        if (type.GetMember(member, any).Length == 0) return false;
        if (type.IsEnum || type.GetMethod("<Clone>$", any) is null) return true;
        var properties = type.GetProperties(any).Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return type.GetConstructors().All(c => c.GetParameters().All(p => p.Name is { } name && properties.Contains(name)));
    }
}
