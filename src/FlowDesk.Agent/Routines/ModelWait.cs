using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace FlowDesk.Agent.Routines;

/// <summary>
/// A model call that says, while it waits, that it is still waiting: a slow model (minutes a call) otherwise looks the
/// same as a run that has stopped.
/// </summary>
internal static class ModelWait
{
    /// <param name="every">How often to say so; zero or less: never.</param>
    /// <param name="progress">Called with "Still waiting for the model (2 min)…".</param>
    public static async Task<AgentResponse> RunAsync(AIAgent agent, IEnumerable<ChatMessage> messages, TimeSpan every, Action<string>? progress,
        CancellationToken cancellationToken)
    {
        var call = agent.RunAsync(messages, session: null, options: null, cancellationToken);
        if (progress is null || every <= TimeSpan.Zero) return await call;
        var waited = TimeSpan.Zero;
        while (!call.IsCompleted && !cancellationToken.IsCancellationRequested)
        {
            if (await Task.WhenAny(call, Task.Delay(every, cancellationToken)) == call) break;
            if (cancellationToken.IsCancellationRequested) break;
            waited += every;
            progress(Waiting(waited));
        }
        return await call;
    }

    internal static string Waiting(TimeSpan waited) =>
        waited.TotalMinutes >= 1 ? $"Still waiting for the model ({waited.TotalMinutes:0} min)…" : $"Still waiting for the model ({waited.TotalSeconds:0} s)…";
}
