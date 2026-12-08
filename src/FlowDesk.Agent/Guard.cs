using Microsoft.Extensions.Logging;

namespace FlowDesk.Agent;

/// <summary>
/// Runs code whose errors must not end FlowDesk: thread bodies, event handlers and callbacks. An error is logged and
/// the caller goes on. An exception that leaves a thread FlowDesk started, or a window procedure, ends the whole
/// process, and no global handler can stop that, so such code goes through here.
/// </summary>
public static class Guard
{
    /// <summary>Runs <paramref name="work"/>; an error is logged as "{what} failed" and swallowed.</summary>
    public static void Run(Action work, ILogger logger, string what)
    {
        try { work(); }
        catch (Exception ex) { Log(logger, ex, what); }
    }

    /// <summary>A thread whose body cannot end the process: an error is logged and the thread ends.</summary>
    public static Thread CreateThread(string name, Action body, ILogger logger, bool singleThreadedApartment = false)
    {
        var thread = new Thread(() => Run(body, logger, name)) { IsBackground = true, Name = name };
        if (singleThreadedApartment && OperatingSystem.IsWindows()) thread.SetApartmentState(ApartmentState.STA);
        return thread;
    }

    /// <summary>
    /// Raises an event to each subscriber in turn. One subscriber's error is logged and does not stop the others or
    /// the code that raised the event (for example a task that must still report its result).
    /// </summary>
    public static void Raise(Action? handlers, ILogger logger, string what)
    {
        if (handlers is null) return;
        foreach (var handler in handlers.GetInvocationList())
            Run((Action)handler, logger, what);
    }

    public static void Raise<T>(Action<T>? handlers, T arg, ILogger logger, string what)
    {
        if (handlers is null) return;
        foreach (var handler in handlers.GetInvocationList())
            Run(() => ((Action<T>)handler)(arg), logger, what);
    }

    public static void Raise<T1, T2>(Action<T1, T2>? handlers, T1 arg1, T2 arg2, ILogger logger, string what)
    {
        if (handlers is null) return;
        foreach (var handler in handlers.GetInvocationList())
            Run(() => ((Action<T1, T2>)handler)(arg1, arg2), logger, what);
    }

    private static void Log(ILogger logger, Exception ex, string what)
    {
        try { logger.LogError(ex, "{What} failed; FlowDesk keeps running", what); }
        catch { /* logging itself failed: nothing more to do */ }
    }
}
