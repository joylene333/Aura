using System.Collections.Concurrent;
using Aura.Contracts;

namespace Aura.SampleWebApp;

public sealed record DeviceInfo(string DeviceId, string MachineName, bool Online, AgentState State, string? CurrentTaskId, IReadOnlyList<string> Applications, DateTimeOffset LastSeen);

/// <summary>Tracks which paired desktops are online. Use Redis or a SignalR backplane if you scale out.</summary>
public sealed class DeviceRegistry
{
    private readonly ConcurrentDictionary<string, Entry> _devices = new();

    private sealed class Entry
    {
        public required string ConnectionId;
        public required Action Abort;
        public required string MachineName;
        public AgentStatus? Status;
        public DateTimeOffset LastSeen = DateTimeOffset.UtcNow;
    }

    public void Connected(string deviceId, string connectionId, string machineName, Action abort) =>
        _devices[deviceId] = new Entry { ConnectionId = connectionId, MachineName = machineName, Abort = abort };

    /// <summary>Drops a device's live connection, for example right after its pairing is revoked.</summary>
    public bool Disconnect(string deviceId)
    {
        if (!_devices.TryRemove(deviceId, out var entry)) return false;
        entry.Abort();
        return true;
    }

    public bool IsOnline(string deviceId) => _devices.ContainsKey(deviceId);

    public void Disconnected(string deviceId, string connectionId)
    {
        // Only forget the device if this was its latest connection (it may have already reconnected).
        if (_devices.TryGetValue(deviceId, out var entry) && entry.ConnectionId == connectionId)
            _devices.TryRemove(new KeyValuePair<string, Entry>(deviceId, entry));
    }

    public void UpdateStatus(string deviceId, AgentStatus status)
    {
        if (_devices.TryGetValue(deviceId, out var entry))
        {
            entry.Status = status;
            entry.MachineName = status.MachineName;
            entry.LastSeen = DateTimeOffset.UtcNow;
        }
    }

    public string? GetConnectionId(string deviceId) => _devices.TryGetValue(deviceId, out var e) ? e.ConnectionId : null;

    public IReadOnlyList<DeviceInfo> List() => _devices
        .Select(kv => new DeviceInfo(kv.Key, kv.Value.MachineName, true, kv.Value.Status?.State ?? AgentState.Idle,
            kv.Value.Status?.CurrentTaskId, kv.Value.Status?.Applications ?? [], kv.Value.LastSeen))
        .OrderBy(d => d.DeviceId)
        .ToList();
}
