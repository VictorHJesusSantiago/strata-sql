using System;
using System.Collections.Generic;

namespace Strata.Core.Runtime.Scheduler;

public sealed record ResourceGroupConfig(string Name, int Weight, int Quantum, int MaxQueued);

public sealed record ResourceGroupSnapshot(
    string Name,
    int Weight,
    int Quantum,
    int MaxQueued,
    int QueuedCount,
    int Deficit,
    long TotalEnqueued,
    long TotalDequeued);

public sealed class ScheduledResourceTask
{
    public ScheduledResourceTask(
        string taskId,
        string groupName,
        int cost,
        long sequenceNumber,
        DateTimeOffset enqueuedAtUtc,
        object? payload)
    {
        TaskId = taskId;
        GroupName = groupName;
        Cost = cost;
        SequenceNumber = sequenceNumber;
        EnqueuedAtUtc = enqueuedAtUtc;
        Payload = payload;
    }

    public string TaskId { get; }

    public string GroupName { get; }

    public int Cost { get; }

    public long SequenceNumber { get; }

    public DateTimeOffset EnqueuedAtUtc { get; }

    public object? Payload { get; }
}

public sealed class PriorityResourceGroupQueue
{
    private sealed class GroupBucket
    {
        public GroupBucket(ResourceGroupConfig config)
        {
            Config = config;
        }

        public ResourceGroupConfig Config { get; set; }

        public LinkedList<ScheduledResourceTask> Tasks { get; } = new();

        public int Deficit { get; set; }

        public long TotalEnqueued { get; set; }

        public long TotalDequeued { get; set; }
    }

    private readonly object _sync = new();
    private readonly Dictionary<string, GroupBucket> _groups = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<GroupBucket> _ring = new();
    private readonly Dictionary<string, (GroupBucket Bucket, LinkedListNode<ScheduledResourceTask> Node)> _taskIndex = new(StringComparer.Ordinal);
    private int _ringCursor;
    private long _nextSequence;
    private long _totalEnqueued;
    private long _totalDequeued;

    public int GroupCount
    {
        get
        {
            lock (_sync)
            {
                return _ring.Count;
            }
        }
    }

    public int TotalCount
    {
        get
        {
            lock (_sync)
            {
                return _taskIndex.Count;
            }
        }
    }

    public long TotalEnqueued
    {
        get
        {
            lock (_sync)
            {
                return _totalEnqueued;
            }
        }
    }

    public long TotalDequeued
    {
        get
        {
            lock (_sync)
            {
                return _totalDequeued;
            }
        }
    }

    public void RegisterGroup(string name, int weight, int quantum = 1, int maxQueued = 1024)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Group name must not be empty.", nameof(name));
        }

        if (weight <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(weight), "Weight must be positive.");
        }

        if (quantum <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(quantum), "Quantum must be positive.");
        }

        if (maxQueued <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxQueued), "Max queued must be positive.");
        }

        lock (_sync)
        {
            if (_groups.ContainsKey(name))
            {
                throw new InvalidOperationException($"Resource group '{name}' is already registered.");
            }

            var bucket = new GroupBucket(new ResourceGroupConfig(name, weight, quantum, maxQueued));
            _groups[name] = bucket;
            _ring.Add(bucket);
        }
    }

    public bool TryUpdateGroupWeight(string name, int newWeight)
    {
        if (newWeight <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(newWeight), "Weight must be positive.");
        }

        lock (_sync)
        {
            if (!_groups.TryGetValue(name, out GroupBucket? bucket))
            {
                return false;
            }

            bucket.Config = bucket.Config with { Weight = newWeight };
            return true;
        }
    }

    public ScheduledResourceTask Enqueue(string groupName, string taskId, int cost = 1, object? payload = null)
    {
        if (!TryEnqueue(groupName, taskId, cost, payload, out ScheduledResourceTask? task, out string? error))
        {
            throw new InvalidOperationException(error ?? "Failed to enqueue task.");
        }

        return task!;
    }

    public bool TryEnqueue(
        string groupName,
        string taskId,
        int cost,
        object? payload,
        out ScheduledResourceTask? task,
        out string? error)
    {
        task = null;
        error = null;

        if (string.IsNullOrWhiteSpace(groupName))
        {
            error = "Group name must not be empty.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(taskId))
        {
            error = "Task ID must not be empty.";
            return false;
        }

        if (cost <= 0)
        {
            error = "Task cost must be positive.";
            return false;
        }

        lock (_sync)
        {
            if (!_groups.TryGetValue(groupName, out GroupBucket? bucket))
            {
                error = $"Unknown resource group '{groupName}'.";
                return false;
            }

            if (_taskIndex.ContainsKey(taskId))
            {
                error = $"Task ID '{taskId}' is already queued.";
                return false;
            }

            if (bucket.Tasks.Count >= bucket.Config.MaxQueued)
            {
                error = $"Resource group '{groupName}' has reached capacity ({bucket.Config.MaxQueued}).";
                return false;
            }

            task = new ScheduledResourceTask(
                taskId,
                bucket.Config.Name,
                cost,
                ++_nextSequence,
                DateTimeOffset.UtcNow,
                payload);

            LinkedListNode<ScheduledResourceTask> node = bucket.Tasks.AddLast(task);
            _taskIndex[taskId] = (bucket, node);
            bucket.TotalEnqueued++;
            _totalEnqueued++;
            return true;
        }
    }

    public bool TryDequeue(out ScheduledResourceTask? task)
    {
        task = null;
        lock (_sync)
        {
            if (_taskIndex.Count == 0 || _ring.Count == 0)
            {
                return false;
            }

            int ringCount = _ring.Count;
            int maxRounds = 16;

            for (int round = 0; round < maxRounds; round++)
            {
                for (int visited = 0; visited < ringCount; visited++)
                {
                    int idx = _ringCursor % ringCount;
                    GroupBucket bucket = _ring[idx];

                    if (bucket.Tasks.Count == 0)
                    {
                        bucket.Deficit = 0;
                        _ringCursor = (idx + 1) % ringCount;
                        continue;
                    }

                    int allowance = checked(bucket.Config.Quantum * bucket.Config.Weight);
                    if (bucket.Deficit < bucket.Tasks.First!.Value.Cost)
                    {
                        bucket.Deficit += allowance;
                    }

                    ScheduledResourceTask head = bucket.Tasks.First.Value;
                    if (bucket.Deficit >= head.Cost)
                    {
                        bucket.Deficit -= head.Cost;
                        bucket.Tasks.RemoveFirst();
                        _taskIndex.Remove(head.TaskId);
                        bucket.TotalDequeued++;
                        _totalDequeued++;
                        if (bucket.Tasks.Count == 0)
                        {
                            bucket.Deficit = 0;
                            _ringCursor = (idx + 1) % ringCount;
                        }
                        else if (bucket.Deficit < bucket.Tasks.First!.Value.Cost)
                        {
                            _ringCursor = (idx + 1) % ringCount;
                        }

                        task = head;
                        return true;
                    }

                    _ringCursor = (idx + 1) % ringCount;
                }
            }

            return false;
        }
    }

    public bool Peek(out ScheduledResourceTask? task)
    {
        task = null;
        lock (_sync)
        {
            if (_taskIndex.Count == 0 || _ring.Count == 0)
            {
                return false;
            }

            int ringCount = _ring.Count;
            for (int i = 0; i < ringCount; i++)
            {
                GroupBucket bucket = _ring[(_ringCursor + i) % ringCount];
                if (bucket.Tasks.First is not null)
                {
                    task = bucket.Tasks.First.Value;
                    return true;
                }
            }

            return false;
        }
    }

    public bool TryRemove(string taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return false;
        }

        lock (_sync)
        {
            if (!_taskIndex.Remove(taskId, out var entry))
            {
                return false;
            }

            entry.Bucket.Tasks.Remove(entry.Node);
            if (entry.Bucket.Tasks.Count == 0)
            {
                entry.Bucket.Deficit = 0;
            }

            return true;
        }
    }

    public int GetGroupDepth(string groupName)
    {
        lock (_sync)
        {
            return _groups.TryGetValue(groupName, out GroupBucket? bucket) ? bucket.Tasks.Count : 0;
        }
    }

    public int GetGroupDeficit(string groupName)
    {
        lock (_sync)
        {
            return _groups.TryGetValue(groupName, out GroupBucket? bucket) ? bucket.Deficit : 0;
        }
    }

    public IReadOnlyList<ResourceGroupSnapshot> GetGroupStats()
    {
        lock (_sync)
        {
            var snapshots = new List<ResourceGroupSnapshot>(_ring.Count);
            foreach (GroupBucket bucket in _ring)
            {
                snapshots.Add(new ResourceGroupSnapshot(
                    bucket.Config.Name,
                    bucket.Config.Weight,
                    bucket.Config.Quantum,
                    bucket.Config.MaxQueued,
                    bucket.Tasks.Count,
                    bucket.Deficit,
                    bucket.TotalEnqueued,
                    bucket.TotalDequeued));
            }

            return snapshots;
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            foreach (GroupBucket bucket in _ring)
            {
                bucket.Tasks.Clear();
                bucket.Deficit = 0;
            }

            _taskIndex.Clear();
            _ringCursor = 0;
        }
    }
}
