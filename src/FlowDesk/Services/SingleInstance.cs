using Microsoft.Extensions.Logging;

namespace FlowDesk.Services;

/// <summary>
/// Keeps one FlowDesk per Windows session. Starting it again just brings the existing window forward.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private const string MutexName = @"Local\FlowDesk.Desktop.SingleInstance";
    private const string ShowEventName = @"Local\FlowDesk.Desktop.Show";

    private readonly Mutex? _mutex;
    private readonly EventWaitHandle? _showEvent;
    private readonly CancellationTokenSource _cts = new();

    private SingleInstance(Mutex? mutex, EventWaitHandle? showEvent)
    {
        _mutex = mutex;
        _showEvent = showEvent;
    }

    /// <summary>Returns null if another instance owns the session (and asks it to show itself).</summary>
    /// <param name="waitForPrevious">How long to wait for another instance to end first (after a crash it may
    /// still be closing). Zero: do not wait.</param>
    public static SingleInstance? TryAcquire(TimeSpan waitForPrevious = default)
    {
        if (!OperatingSystem.IsWindows())
            return new SingleInstance(null, null);

        var mutex = new Mutex(initiallyOwned: true, MutexName, out var createdNew);
        if (!createdNew && waitForPrevious > TimeSpan.Zero)
        {
            try { createdNew = mutex.WaitOne(waitForPrevious); }
            catch (AbandonedMutexException) { createdNew = true; } // the crashed instance ended without releasing it
        }
        if (!createdNew)
        {
            mutex.Dispose();
            if (EventWaitHandle.TryOpenExisting(ShowEventName, out var existing))
            {
                existing.Set();
                existing.Dispose();
            }
            return null;
        }

        return new SingleInstance(mutex, new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName));
    }

    /// <summary>Calls <paramref name="onShowRequested"/> whenever a second launch asks to show the window.</summary>
    public void ListenForShowRequests(Action onShowRequested)
    {
        if (_showEvent is null) return;
        var thread = new Thread(() =>
        {
            var handles = new WaitHandle[] { _showEvent, _cts.Token.WaitHandle };
            while (WaitHandle.WaitAny(handles) == 0)
            {
                // An error on this thread would end the app: a failed request to show the window must not.
                try { onShowRequested(); }
                catch (Exception ex) { AppLogging.For<SingleInstance>().LogWarning(ex, "Could not show the window for a second launch"); }
            }
        }) { IsBackground = true, Name = "FlowDesk show-window listener" };
        thread.Start();
    }

    public void Dispose()
    {
        _cts.Cancel();
        _showEvent?.Dispose();
        if (_mutex is not null)
        {
            try { _mutex.ReleaseMutex(); } catch (ApplicationException) { }
            _mutex.Dispose();
        }
        _cts.Dispose();
    }
}
