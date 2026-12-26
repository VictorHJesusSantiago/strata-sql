using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Storage;

namespace Strata.Core.Transactions.Locks;

public enum WaitRequestMode : byte
{
    Shared = 1,
    Update = 2,
    Exclusive = 3
}

public enum WaitRequestStatus : byte
{
    Waiting = 0,
    Granted = 1,
    TimedOut = 2,
    Cancelled = 3
}

public sealed record LockWaitRequest(
    long RequestId,
    long TransactionId,
    string ResourceKey,
    WaitRequestMode RequestedMode,
    bool IsUpgradeConversion,
    long EnqueuedAtMs,
    long TimeoutMs,
    WaitRequestStatus Status,
    long? CompletedAtMs);

public sealed record ResourceWaitSnapshot(
    string ResourceKey,
    int WaitingCount,
    int UpgradeWaiterCount,
    long OldestWaitDurationMs,
    long TotalEnqueued,
    long TotalGranted,
    long TotalTimedOut,
    long TotalCancelled,
    IReadOnlyList<LockWaitRequest> OrderedQueue);

public sealed record StarvationAlert(
    long RequestId,
    long TransactionId,
    string ResourceKey,
    WaitRequestMode RequestedMode,
    long WaitDurationMs,
    int QueuePosition,
    bool IsUpgradeConversion);

public sealed record GlobalWaitQueueReport(
    long TimestampMs,
    int ContendedResourceCount,
    int ActiveWaiterCount,
    long TotalEnqueued,
    long TotalGranted,
    long TotalTimedOut,
    long TotalCancelled,
    double AverageCompletedWaitMs,
    long MaxCompletedWaitMs,
    long P95CompletedWaitMs,
    string? HottestResourceKey);

/// <summary>
/// Monitors per-resource FIFO lock wait queues with conversion-upgrade priority, head-of-line
/// writer starvation prevention, deterministic timeout expiration, and latency telemetry.
/// </summary>
public sealed class LockWaitQueueMonitor
{
    private sealed class ResourceQueueState
    {
        public ResourceQueueState(string resourceKey)
        {
            ResourceKey = resourceKey;
        }

        public string ResourceKey { get; }
        public List<LockWaitRequest> Waiters { get; } = new();
        public long TotalEnqueued { get; set; }
        public long TotalGranted { get; set; }
        public long TotalTimedOut { get; set; }
        public long TotalCancelled { get; set; }
    }

    private readonly Dictionary<string, ResourceQueueState> _queues =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly List<long> _completedWaitDurationsMs = new();
    private long _nextRequestId = 1;
    private long _totalEnqueued;
    private long _totalGranted;
    private long _totalTimedOut;
    private long _totalCancelled;

    public int ActiveWaiterCount
    {
        get
        {
            int count = 0;
            foreach (ResourceQueueState state in _queues.Values)
            {
                count += state.Waiters.Count;
            }
            return count;
        }
    }

    public LockWaitRequest Enqueue(
        long txId,
        string resourceKey,
        WaitRequestMode mode,
        long currentTimeMs,
        long timeoutMs,
        bool isUpgradeConversion = false)
    {
        ValidateTxId(txId);
        string normalizedKey = NormalizeResourceKey(resourceKey);
        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), $"Unknown wait mode: {mode}.");
        }
        ValidateNonNegativeTime(currentTimeMs, nameof(currentTimeMs));
        if (timeoutMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(timeoutMs), "Timeout must be non-negative.");
        }

        if (!_queues.TryGetValue(normalizedKey, out ResourceQueueState? queue))
        {
            queue = new ResourceQueueState(normalizedKey);
            _queues[normalizedKey] = queue;
        }

        foreach (LockWaitRequest existing in queue.Waiters)
        {
            if (existing.TransactionId == txId)
            {
                throw new StrataStorageException(
                    "ST8121",
                    $"Transaction T{txId} is already waiting on resource '{normalizedKey}'.");
            }
        }

        long reqId = _nextRequestId++;
        LockWaitRequest request = new(
            reqId,
            txId,
            normalizedKey,
            mode,
            isUpgradeConversion,
            currentTimeMs,
            timeoutMs,
            WaitRequestStatus.Waiting,
            null);

        if (isUpgradeConversion)
        {
            int insertIndex = 0;
            while (insertIndex < queue.Waiters.Count && queue.Waiters[insertIndex].IsUpgradeConversion)
            {
                insertIndex += 1;
            }
            queue.Waiters.Insert(insertIndex, request);
        }
        else
        {
            queue.Waiters.Add(request);
        }

        queue.TotalEnqueued += 1;
        _totalEnqueued += 1;
        return request;
    }

    public bool CanBypassQueue(string resourceKey, bool isUpgradeConversion)
    {
        string normalizedKey = NormalizeResourceKey(resourceKey);
        if (!_queues.TryGetValue(normalizedKey, out ResourceQueueState? queue) || queue.Waiters.Count == 0)
        {
            return true;
        }
        return isUpgradeConversion && !queue.Waiters[0].IsUpgradeConversion;
    }

    public IReadOnlyList<LockWaitRequest> GrantCompatibleHeadWaiters(
        string resourceKey,
        Func<long, WaitRequestMode, bool> canGrantNow,
        long currentTimeMs)
    {
        string normalizedKey = NormalizeResourceKey(resourceKey);
        ArgumentNullException.ThrowIfNull(canGrantNow);
        ValidateNonNegativeTime(currentTimeMs, nameof(currentTimeMs));

        if (!_queues.TryGetValue(normalizedKey, out ResourceQueueState? queue) || queue.Waiters.Count == 0)
        {
            return Array.Empty<LockWaitRequest>();
        }

        List<LockWaitRequest> granted = new();
        while (queue.Waiters.Count > 0)
        {
            LockWaitRequest head = queue.Waiters[0];
            if (!canGrantNow(head.TransactionId, head.RequestedMode))
            {
                break;
            }

            queue.Waiters.RemoveAt(0);
            LockWaitRequest completed = head with
            {
                Status = WaitRequestStatus.Granted,
                CompletedAtMs = currentTimeMs
            };
            queue.TotalGranted += 1;
            _totalGranted += 1;
            RecordLatency(completed);
            granted.Add(completed);
        }

        return granted;
    }

    public IReadOnlyList<LockWaitRequest> ExpireTimedOutWaiters(long currentTimeMs)
    {
        ValidateNonNegativeTime(currentTimeMs, nameof(currentTimeMs));
        List<LockWaitRequest> expired = new();

        foreach (ResourceQueueState queue in _queues.Values)
        {
            for (int i = queue.Waiters.Count - 1; i >= 0; i--)
            {
                LockWaitRequest waiter = queue.Waiters[i];
                long waited = currentTimeMs - waiter.EnqueuedAtMs;
                if (waited >= waiter.TimeoutMs)
                {
                    queue.Waiters.RemoveAt(i);
                    LockWaitRequest timedOut = waiter with
                    {
                        Status = WaitRequestStatus.TimedOut,
                        CompletedAtMs = currentTimeMs
                    };
                    queue.TotalTimedOut += 1;
                    _totalTimedOut += 1;
                    RecordLatency(timedOut);
                    expired.Add(timedOut);
                }
            }
        }

        return expired.OrderBy(static r => r.RequestId).ToList();
    }

    public bool CancelWaiter(long txId, string resourceKey, long currentTimeMs)
    {
        ValidateTxId(txId);
        string normalizedKey = NormalizeResourceKey(resourceKey);
        ValidateNonNegativeTime(currentTimeMs, nameof(currentTimeMs));

        if (!_queues.TryGetValue(normalizedKey, out ResourceQueueState? queue))
        {
            return false;
        }

        for (int i = 0; i < queue.Waiters.Count; i++)
        {
            if (queue.Waiters[i].TransactionId == txId)
            {
                LockWaitRequest removed = queue.Waiters[i];
                queue.Waiters.RemoveAt(i);
                LockWaitRequest cancelled = removed with
                {
                    Status = WaitRequestStatus.Cancelled,
                    CompletedAtMs = currentTimeMs
                };
                queue.TotalCancelled += 1;
                _totalCancelled += 1;
                RecordLatency(cancelled);
                return true;
            }
        }

        return false;
    }

    public IReadOnlyList<LockWaitRequest> CancelAllForTransaction(long txId, long currentTimeMs)
    {
        ValidateTxId(txId);
        ValidateNonNegativeTime(currentTimeMs, nameof(currentTimeMs));
        List<LockWaitRequest> cancelledList = new();

        foreach (ResourceQueueState queue in _queues.Values)
        {
            for (int i = queue.Waiters.Count - 1; i >= 0; i--)
            {
                if (queue.Waiters[i].TransactionId == txId)
                {
                    LockWaitRequest removed = queue.Waiters[i];
                    queue.Waiters.RemoveAt(i);
                    LockWaitRequest cancelled = removed with
                    {
                        Status = WaitRequestStatus.Cancelled,
                        CompletedAtMs = currentTimeMs
                    };
                    queue.TotalCancelled += 1;
                    _totalCancelled += 1;
                    RecordLatency(cancelled);
                    cancelledList.Add(cancelled);
                }
            }
        }

        return cancelledList.OrderBy(static r => r.RequestId).ToList();
    }

    public IReadOnlyList<StarvationAlert> DetectStarvingWaiters(long currentTimeMs, long starvationThresholdMs)
    {
        ValidateNonNegativeTime(currentTimeMs, nameof(currentTimeMs));
        if (starvationThresholdMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(starvationThresholdMs), "Threshold must be non-negative.");
        }

        List<StarvationAlert> alerts = new();
        foreach (ResourceQueueState queue in _queues.Values)
        {
            for (int pos = 0; pos < queue.Waiters.Count; pos++)
            {
                LockWaitRequest w = queue.Waiters[pos];
                long waited = Math.Max(0, currentTimeMs - w.EnqueuedAtMs);
                if (waited >= starvationThresholdMs)
                {
                    alerts.Add(new StarvationAlert(
                        w.RequestId,
                        w.TransactionId,
                        w.ResourceKey,
                        w.RequestedMode,
                        waited,
                        pos,
                        w.IsUpgradeConversion));
                }
            }
        }

        return alerts.OrderByDescending(static a => a.WaitDurationMs).ThenBy(static a => a.RequestId).ToList();
    }

    public IReadOnlyList<ResourceWaitSnapshot> DetectHotspots(
        int minWaitingCount,
        long minOldestWaitMs,
        long currentTimeMs)
    {
        if (minWaitingCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minWaitingCount), "Minimum waiting count cannot be negative.");
        }
        ValidateNonNegativeTime(minOldestWaitMs, nameof(minOldestWaitMs));
        ValidateNonNegativeTime(currentTimeMs, nameof(currentTimeMs));

        List<ResourceWaitSnapshot> hotspots = new();
        foreach (ResourceQueueState queue in _queues.Values)
        {
            if (queue.Waiters.Count == 0)
            {
                continue;
            }
            ResourceWaitSnapshot snap = BuildSnapshot(queue, currentTimeMs);
            if (snap.WaitingCount >= minWaitingCount && snap.OldestWaitDurationMs >= minOldestWaitMs)
            {
                hotspots.Add(snap);
            }
        }

        return hotspots
            .OrderByDescending(static s => s.WaitingCount)
            .ThenByDescending(static s => s.OldestWaitDurationMs)
            .ToList();
    }

    public ResourceWaitSnapshot GetResourceSnapshot(string resourceKey, long currentTimeMs)
    {
        string normalizedKey = NormalizeResourceKey(resourceKey);
        ValidateNonNegativeTime(currentTimeMs, nameof(currentTimeMs));

        if (!_queues.TryGetValue(normalizedKey, out ResourceQueueState? queue))
        {
            return new ResourceWaitSnapshot(
                normalizedKey,
                0,
                0,
                0,
                0,
                0,
                0,
                0,
                Array.Empty<LockWaitRequest>());
        }

        return BuildSnapshot(queue, currentTimeMs);
    }

    public GlobalWaitQueueReport GetGlobalReport(long currentTimeMs)
    {
        ValidateNonNegativeTime(currentTimeMs, nameof(currentTimeMs));
        int contendedResources = 0;
        int activeWaiters = 0;
        string? hottestKey = null;
        long hottestWeight = -1;

        foreach (ResourceQueueState queue in _queues.Values)
        {
            if (queue.Waiters.Count > 0)
            {
                contendedResources += 1;
                activeWaiters += queue.Waiters.Count;
            }
            if (queue.TotalEnqueued > hottestWeight)
            {
                hottestWeight = queue.TotalEnqueued;
                hottestKey = queue.ResourceKey;
            }
        }

        double avgMs = 0.0;
        long maxMs = 0;
        long p95Ms = 0;
        if (_completedWaitDurationsMs.Count > 0)
        {
            long[] sorted = _completedWaitDurationsMs.OrderBy(static x => x).ToArray();
            long sum = 0;
            foreach (long val in sorted)
            {
                sum += val;
            }
            avgMs = (double)sum / sorted.Length;
            maxMs = sorted[^1];
            int p95Idx = (int)Math.Ceiling(sorted.Length * 0.95) - 1;
            p95Ms = sorted[Math.Clamp(p95Idx, 0, sorted.Length - 1)];
        }

        return new GlobalWaitQueueReport(
            currentTimeMs,
            contendedResources,
            activeWaiters,
            _totalEnqueued,
            _totalGranted,
            _totalTimedOut,
            _totalCancelled,
            avgMs,
            maxMs,
            p95Ms,
            hottestKey);
    }

    private void RecordLatency(LockWaitRequest completed)
    {
        long duration = completed.CompletedAtMs.HasValue
            ? Math.Max(0, completed.CompletedAtMs.Value - completed.EnqueuedAtMs)
            : 0;
        _completedWaitDurationsMs.Add(duration);
    }

    private static ResourceWaitSnapshot BuildSnapshot(ResourceQueueState queue, long currentTimeMs)
    {
        int upgradeCount = 0;
        long oldestWait = 0;
        foreach (LockWaitRequest w in queue.Waiters)
        {
            if (w.IsUpgradeConversion)
            {
                upgradeCount += 1;
            }
            long waited = Math.Max(0, currentTimeMs - w.EnqueuedAtMs);
            if (waited > oldestWait)
            {
                oldestWait = waited;
            }
        }

        return new ResourceWaitSnapshot(
            queue.ResourceKey,
            queue.Waiters.Count,
            upgradeCount,
            oldestWait,
            queue.TotalEnqueued,
            queue.TotalGranted,
            queue.TotalTimedOut,
            queue.TotalCancelled,
            queue.Waiters.ToList());
    }

    private static string NormalizeResourceKey(string resourceKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceKey);
        return resourceKey.Trim();
    }

    private static void ValidateTxId(long txId)
    {
        if (txId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(txId), "Transaction id must be positive.");
        }
    }

    private static void ValidateNonNegativeTime(long value, string paramName)
    {
        if (value < 0)
        {
            throw new ArgumentOutOfRangeException(paramName, "Timestamp or duration cannot be negative.");
        }
    }
}
