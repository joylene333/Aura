using FlowDesk.Agent.Logging;
using FlowDesk.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowDesk.Agent.Routines;

/// <summary>
/// Runs the web routines the server sends: replays a saved routine without any model, or learns a new one with the
/// model. Routines use FlowDesk's own hidden browser, not the screen, so they run beside a desktop task.
/// </summary>
public sealed class WebRoutineRunner
{
    private readonly WebRoutineOptions _options;
    private readonly ILogger _log;
    private readonly SemaphoreSlim _parallel;
    private readonly WebRoutinePlayer _player;
    private readonly WebRoutineLearner _learner;

    public WebRoutineRunner(IRoutineBrowser browser, IAgentFactory agentFactory, WebRoutineOptions? options = null, ILogger? logger = null)
    {
        _options = options ?? new WebRoutineOptions();
        _log = logger ?? NullLogger.Instance;
        _parallel = new SemaphoreSlim(Math.Max(1, _options.MaxParallelRuns));
        _player = new WebRoutinePlayer(browser, _options, _log);
        _learner = new WebRoutineLearner(browser, agentFactory, _options, _log);
    }

    public WebRoutineOptions Options => _options;

    public async Task<WebRoutineResult> RunAsync(WebRoutineRequest request, CancellationToken cancellationToken)
    {
        var learning = !string.IsNullOrWhiteSpace(request.Learn);
        if (!learning && request.Routine is null)
            return new WebRoutineResult { RunId = request.RunId, Outcome = WebRoutineOutcome.Failed, Message = "No routine to run and nothing to learn." };

        await _parallel.WaitAsync(cancellationToken);
        try
        {
            var limit = learning ? _options.LearnTimeout : _options.RunTimeout;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(limit);
            using var secret = LogSecrets.Register(request.Llm?.ApiKey);
            _log.LogInformation(learning ? "Learning a web routine ({Name})" : "Running the web routine {Name}",
                learning ? request.Name ?? "unnamed" : request.Routine!.Name);
            var result = learning ? await _learner.LearnAsync(request, deadline.Token) : await _player.RunAsync(request, deadline.Token);
            if (result.Outcome == WebRoutineOutcome.Cancelled && !cancellationToken.IsCancellationRequested)
                result = new WebRoutineResult
                {
                    RunId = result.RunId, Outcome = WebRoutineOutcome.Failed, Files = result.Files, Links = result.Links, Folder = result.Folder,
                    Log = result.Log, FailedStep = result.FailedStep, ModelCalls = result.ModelCalls, Duration = result.Duration,
                    Message = $"The routine took longer than {limit.TotalMinutes:0} minutes and was stopped. " + result.Message,
                };
            _log.LogInformation("Web routine finished: {Outcome} in {Seconds:0}s", result.Outcome, result.Duration.TotalSeconds);
            return result;
        }
        finally
        {
            _parallel.Release();
        }
    }
}
