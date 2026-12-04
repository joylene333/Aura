using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using Aura.Contracts;

namespace Aura.SampleWebApp;

public enum TaskState { Sent, Running, Finished }

/// <summary>What the web app keeps about a task. Note: never the LLM key.</summary>
public sealed class TaskRecord
{
    public required string TaskId { get; init; }
    public required string DeviceId { get; init; }
    public required string Instructions { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public TaskState State { get; set; } = TaskState.Sent;
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public List<TaskProgress> Progress { get; } = [];
    public TaskResult? Result { get; set; }

    internal TaskCompletionSource<TaskResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>In-memory task log. Persist this in your database so the chat can show history.</summary>
public sealed class TaskStore
{
    private readonly ConcurrentDictionary<string, TaskRecord> _tasks = new();

    public TaskRecord Add(string taskId, string deviceId, string instructions) =>
        _tasks[taskId] = new TaskRecord { TaskId = taskId, DeviceId = deviceId, Instructions = instructions };

    public TaskRecord? Get(string taskId) => _tasks.GetValueOrDefault(taskId);

    public bool AddProgress(string deviceId, TaskProgress progress)
    {
        if (!TryGetOwned(deviceId, progress.TaskId, out var record)) return false;
        lock (record)
        {
            record.State = TaskState.Running;
            record.Progress.Add(progress);
        }
        return true;
    }

    public bool Complete(string deviceId, TaskResult result)
    {
        if (!TryGetOwned(deviceId, result.TaskId, out var record)) return false;
        lock (record)
        {
            record.State = TaskState.Finished;
            record.Result = result;
        }
        record.Completion.TrySetResult(result);
        return true;
    }

    public async Task<TaskResult?> WaitAsync(string taskId, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var record = Get(taskId);
        if (record is null) return null;
        try
        {
            return await record.Completion.Task.WaitAsync(timeout, cancellationToken);
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    private bool TryGetOwned(string deviceId, string taskId, out TaskRecord record)
    {
        record = Get(taskId)!;
        return record is not null && record.DeviceId == deviceId;
    }
}
