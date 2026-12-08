using FlowDesk.Agent.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowDesk.Agent.Tests;

public class GuardTests
{
    [Fact]
    public void An_error_in_guarded_code_is_swallowed()
    {
        var ran = false;
        Guard.Run(() => { ran = true; throw new InvalidOperationException("boom"); }, NullLogger.Instance, "Test");
        Assert.True(ran);
    }

    [Fact]
    public void One_failing_subscriber_does_not_stop_the_others()
    {
        var seen = new List<int>();
        Action<int>? handlers = null;
        handlers += v => seen.Add(v);
        handlers += _ => throw new InvalidOperationException("boom");
        handlers += v => seen.Add(v * 10);

        Guard.Raise(handlers, 4, NullLogger.Instance, "Test");

        Assert.Equal([4, 40], seen);
    }

    [Fact]
    public void A_guarded_thread_that_fails_does_not_end_the_process()
    {
        var thread = Guard.CreateThread("Test thread", () => throw new InvalidOperationException("boom"), NullLogger.Instance);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void Restarts_are_limited_within_the_window()
    {
        var file = Path.Combine(Path.GetTempPath(), $"flowdesk-restarts-{Guid.NewGuid():N}.txt");
        try
        {
            var start = new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);
            var window = TimeSpan.FromMinutes(10);
            Assert.True(RestartLimit.TryRecord(file, start, 3, window));
            Assert.True(RestartLimit.TryRecord(file, start.AddMinutes(1), 3, window));
            Assert.True(RestartLimit.TryRecord(file, start.AddMinutes(2), 3, window));
            Assert.False(RestartLimit.TryRecord(file, start.AddMinutes(3), 3, window));
            // Once the first restart is older than the window, one more is allowed.
            Assert.True(RestartLimit.TryRecord(file, start.AddMinutes(10.5), 3, window));
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void An_unreadable_restart_history_allows_the_restart()
    {
        var file = Path.Combine(Path.GetTempPath(), $"flowdesk-restarts-{Guid.NewGuid():N}.txt");
        try
        {
            File.WriteAllText(file, "not a date\n\u0000");
            Assert.True(RestartLimit.TryRecord(file, DateTimeOffset.UtcNow, 3, TimeSpan.FromMinutes(10)));
        }
        finally { File.Delete(file); }
    }
}
