using System.Diagnostics;
using FlowDesk.Contracts;

namespace FlowDesk.Agent;

/// <summary>Adds up where a task's time goes, so a slow task shows whether the model, the application or people held it up.</summary>
internal sealed class TaskTimes
{
    private long _model, _acting, _reading, _waiting;
    private int _turns;

    public TimeSpan Model => TimeSpan.FromTicks(Interlocked.Read(ref _model));
    public int ModelTurns => Volatile.Read(ref _turns);
    public TimeSpan Acting => TimeSpan.FromTicks(Interlocked.Read(ref _acting));
    public TimeSpan Reading => TimeSpan.FromTicks(Interlocked.Read(ref _reading));
    public TimeSpan Waiting => TimeSpan.FromTicks(Interlocked.Read(ref _waiting));

    public void AddModel(TimeSpan time)
    {
        Interlocked.Add(ref _model, Math.Max(0, time.Ticks));
        Interlocked.Increment(ref _turns);
    }

    public void AddActing(TimeSpan time) => Interlocked.Add(ref _acting, Math.Max(0, time.Ticks));
    public void AddReading(TimeSpan time) => Interlocked.Add(ref _reading, Math.Max(0, time.Ticks));
    public void AddWaiting(TimeSpan time) => Interlocked.Add(ref _waiting, Math.Max(0, time.Ticks));

    /// <summary>Times <paramref name="work"/> without the time spent waiting for people inside it.</summary>
    public async Task<T> TimeAsync<T>(Func<Task<T>> work, Action<TimeSpan> add)
    {
        var waitedBefore = Waiting;
        var timer = Stopwatch.StartNew();
        try
        {
            return await work();
        }
        finally
        {
            add(timer.Elapsed - (Waiting - waitedBefore));
        }
    }

    public TaskTiming ToContract() => new()
    {
        Model = Model,
        ModelTurns = ModelTurns,
        Acting = Acting,
        ReadingScreen = Reading,
        WaitingForPeople = Waiting,
    };

    /// <summary>One line for the person: "Time: 1:42 in all: the model 1:10 (14 turns), …".</summary>
    public string Describe(TimeSpan total)
    {
        var parts = new List<string> { $"the model {Clock(Model)} ({ModelTurns} {(ModelTurns == 1 ? "turn" : "turns")})" };
        parts.Add($"FlowDesk acting {Clock(Acting)}");
        parts.Add($"reading the screen {Clock(Reading)}");
        if (Waiting > TimeSpan.Zero) parts.Add($"waiting for people {Clock(Waiting)}");
        return $"Time: {Clock(total)} in all: {string.Join(", ", parts)}.";
    }

    internal static string Clock(TimeSpan time) =>
        time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss") : $"{(int)time.TotalMinutes}:{time.Seconds:00}";
}
