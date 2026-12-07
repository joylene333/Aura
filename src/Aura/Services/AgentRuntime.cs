using Aura.Agent;
using Aura.Agent.Hosting;
using Aura.Agent.Windows;
using Aura.Contracts;

namespace Aura.Services;

/// <summary>
/// Owns the <see cref="AuraAgentHost"/> for the current settings and rebuilds it when the
/// settings change. Its events fire on background threads.
/// </summary>
public sealed class AgentRuntime : IAsyncDisposable
{
    private readonly IComputer _computer;
    private IAgentHost? _host;
    private IScreenOverlay? _overlay;

    public AgentRuntime()
    {
        if (OperatingSystem.IsWindows())
        {
            WindowsComputer.EnsureDpiAwareness();
            _computer = new WindowsComputer();
        }
        else
        {
            _computer = new UnsupportedComputer();
        }
    }

    public event Action<ConnectionState, string?>? ConnectionStateChanged;
    public event Action<RunningTask>? TaskStarted;
    public event Action<TaskProgress>? ProgressReported;
    public event Action<TaskResult>? TaskFinished;

    /// <summary>The running task asked the web app's chat something (null once it has the answer).</summary>
    public event Action<UserInputRequest?>? WaitingForUser;

    public bool IsBusy => _host?.CurrentTask is not null;

    public async Task ApplyAsync(AuraSettings settings)
    {
        await StopAsync();

        if (!settings.IsPaired)
        {
            ConnectionStateChanged?.Invoke(ConnectionState.Disconnected, "Not paired yet. Enter the server address and pairing token in Settings.");
            return;
        }

        var launcher = new AllowListApplicationLauncher(settings.Applications);
        var overlay = CreateOverlay(settings);

        if (PairingKey.IsWebSocketUrl(settings.ServerUrl))
        {
            // Plain WebSocket servers (such as the LangGraph integration) show the run in their chat,
            // so send them what the screen looks like at each step.
            var agent = new ComputerUseAgent(_computer, new AgentFactory(), launcher,
                new ComputerUseOptions { ReportScreenshots = true }, overlay: overlay);
            var socketHost = new SocketAgentHost(new SocketAgentHostOptions
            {
                ServerUrl = settings.ServerUrl,
                DeviceToken = settings.DeviceToken,
            }, agent, launcher);
            socketHost.WaitingForUser += r => WaitingForUser?.Invoke(r);
            _host = socketHost;
        }
        else
        {
            var agent = new ComputerUseAgent(_computer, new AgentFactory(), launcher, overlay: overlay);
            _host = new AuraAgentHost(new AgentHostOptions
            {
                ServerUrl = settings.ServerUrl,
                DeviceToken = settings.DeviceToken,
            }, agent, launcher);
        }

        _host.ConnectionStateChanged += (s, m) => ConnectionStateChanged?.Invoke(s, m);
        _host.TaskStarted += t => TaskStarted?.Invoke(t);
        _host.ProgressReported += p => ProgressReported?.Invoke(p);
        _host.TaskFinished += r => TaskFinished?.Invoke(r);

        await _host.StartAsync();
    }

    public void CancelCurrentTask() => _host?.CancelCurrentTask();

    /// <summary>The frame shown around the screen while a task runs, like a meeting app's screen-share border.</summary>
    private IScreenOverlay? CreateOverlay(AuraSettings settings)
    {
        if (!settings.ShowOverlay || !OperatingSystem.IsWindowsVersionAtLeast(10)) return null;
        _overlay = new WindowsScreenOverlay(settings.OverlayColor);
        return _overlay;
    }

    private async Task StopAsync()
    {
        if (_host is not null)
        {
            var host = _host;
            _host = null;
            await host.DisposeAsync();
        }

        (_overlay as IDisposable)?.Dispose();
        _overlay = null;
    }

    public ValueTask DisposeAsync() => new(StopAsync());
}
