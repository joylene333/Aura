using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Extensions.Logging;

namespace FlowDesk.Services;

/// <summary>
/// Keeps one FlowDesk per user session. Starting it again just brings the existing window forward.
/// </summary>
/// <remarks>
/// Windows: a named mutex, and a named event the second launch sets. Mac and Linux: an exclusive lock on a file in the
/// user's own folder (the system releases it when the process ends, even after a crash), and a local socket beside it
/// that a second launch connects to and asks to show the window.
/// </remarks>
public sealed class SingleInstance : IDisposable
{
    private const string MutexName = @"Local\FlowDesk.Desktop.SingleInstance";
    private const string ShowEventName = @"Local\FlowDesk.Desktop.Show";
    private const string ShowRequest = "show\n";

    /// <summary>The longest socket path every system takes (macOS allows 104 bytes, Linux 108).</summary>
    private const int MaxSocketPath = 100;

    private readonly Mutex? _mutex;
    private readonly EventWaitHandle? _showEvent;
    private readonly FileStream? _lock;
    private readonly Socket? _listener;
    private readonly string? _socketPath;
    private readonly CancellationTokenSource _cts = new();

    private SingleInstance(Mutex? mutex, EventWaitHandle? showEvent, FileStream? lockFile = null, Socket? listener = null,
        string? socketPath = null)
    {
        _mutex = mutex;
        _showEvent = showEvent;
        _lock = lockFile;
        _listener = listener;
        _socketPath = socketPath;
    }

    /// <summary>Returns null if another instance owns the session (and asks it to show itself).</summary>
    /// <param name="waitForPrevious">How long to wait for another instance to end first (after a crash it may
    /// still be closing). Zero: do not wait.</param>
    public static SingleInstance? TryAcquire(TimeSpan waitForPrevious = default) =>
        OperatingSystem.IsWindows() ? TryAcquireWindows(waitForPrevious) : TryAcquireUnix(DefaultFolder(), waitForPrevious);

    [SupportedOSPlatform("windows")]
    private static SingleInstance? TryAcquireWindows(TimeSpan waitForPrevious)
    {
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

    /// <summary>
    /// Mac and Linux, in <paramref name="folder"/> (made readable by this user only). Null when another instance holds
    /// the lock: it is then asked to show its window.
    /// </summary>
    internal static SingleInstance? TryAcquireUnix(string folder, TimeSpan waitForPrevious = default)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(folder);
        else Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var lockPath = Path.Combine(folder, "desktop.lock");
        var socketPath = Path.Combine(folder, "desktop.sock");
        var deadline = DateTime.UtcNow + waitForPrevious;
        FileStream? lockFile;
        while ((lockFile = TryLock(lockPath)) is null && DateTime.UtcNow < deadline)
            Thread.Sleep(250);
        if (lockFile is null)
        {
            AskToShow(socketPath);
            return null;
        }

        // The lock is ours, so a socket file left here is from an instance that has ended (for example in a crash).
        Socket? listener = null;
        if (Encoding.UTF8.GetByteCount(socketPath) <= MaxSocketPath)
        {
            try
            {
                File.Delete(socketPath);
                listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                listener.Bind(new UnixDomainSocketEndPoint(socketPath));
                listener.Listen(4);
            }
            catch (Exception ex) when (ex is SocketException or IOException or UnauthorizedAccessException)
            {
                // FlowDesk still runs only once; a second start just cannot bring this window forward.
                AppLogging.For<SingleInstance>().LogWarning(ex, "A second start of FlowDesk will not be able to show this window");
                listener?.Dispose();
                listener = null;
            }
        }
        else
        {
            AppLogging.For<SingleInstance>().LogWarning(
                "The folder {Folder} is too deep for a local socket: a second start of FlowDesk will not be able to show this window", folder);
        }
        return new SingleInstance(null, null, lockFile, listener, listener is null ? null : socketPath);
    }

    /// <summary>This user's private run-time folder on Linux (XDG_RUNTIME_DIR), otherwise FlowDesk's folder in the user's data.</summary>
    private static string DefaultFolder()
    {
        var runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (OperatingSystem.IsLinux() && !string.IsNullOrEmpty(runtime) && Directory.Exists(runtime))
            return Path.Combine(runtime, "flowdesk");
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.Create), "FlowDesk");
    }

    /// <summary>The lock file, held exclusively; null when another process holds it.</summary>
    private static FileStream? TryLock(string path)
    {
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return null; }
    }

    /// <summary>Asks the running instance to show its window. False when none answers.</summary>
    private static bool AskToShow(string socketPath)
    {
        if (!File.Exists(socketPath)) return false;
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            socket.Connect(new UnixDomainSocketEndPoint(socketPath));
            socket.Send(Encoding.ASCII.GetBytes(ShowRequest));
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    /// <summary>Calls <paramref name="onShowRequested"/> whenever a second launch asks to show the window.</summary>
    public void ListenForShowRequests(Action onShowRequested)
    {
        if (_showEvent is not null) StartListener(() => WaitHandle.WaitAny([_showEvent, _cts.Token.WaitHandle]) == 0, onShowRequested);
        else if (_listener is not null) StartListener(() => WaitForConnection(_listener), onShowRequested);
    }

    private static void StartListener(Func<bool> waitForRequest, Action onShowRequested)
    {
        var thread = new Thread(() =>
        {
            while (waitForRequest())
            {
                // An error on this thread would end the app: a failed request to show the window must not.
                try { onShowRequested(); }
                catch (Exception ex) { AppLogging.For<SingleInstance>().LogWarning(ex, "Could not show the window for a second launch"); }
            }
        }) { IsBackground = true, Name = "FlowDesk show-window listener" };
        thread.Start();
    }

    /// <summary>Waits for a second launch to connect and ask; false once this instance is closing.</summary>
    private bool WaitForConnection(Socket listener)
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                using var client = listener.Accept();
                client.ReceiveTimeout = 2000;
                var buffer = new byte[16];
                var read = client.Receive(buffer);
                if (Encoding.ASCII.GetString(buffer, 0, read) == ShowRequest) return true;
            }
            catch (SocketException) when (!_cts.IsCancellationRequested)
            {
                // A launch that gave up half way: wait for the next one.
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                return false;
            }
        }
        return false;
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
        _listener?.Dispose();
        if (_socketPath is not null)
        {
            try { File.Delete(_socketPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        _lock?.Dispose();
    }
}
