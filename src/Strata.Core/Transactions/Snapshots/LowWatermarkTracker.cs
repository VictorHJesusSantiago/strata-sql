using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Transactions.Snapshots;

public readonly record struct WatermarkSummary(
    int ActiveCount,
    long LowWatermark,
    long IdleWatermark,
    long HighestPinnedTxId);

public sealed class LowWatermarkTracker
{
    private readonly object _sync = new();
    private readonly Dictionary<long, long> _pinnedSnapshots = new();
    private long _nextSnapshotId = 1;
    private long _idleWatermark;

    public LowWatermarkTracker(long initialIdleWatermark = 1)
    {
        if (initialIdleWatermark < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(initialIdleWatermark),
                initialIdleWatermark,
                "Initial idle watermark cannot be negative.");
        }

        _idleWatermark = initialIdleWatermark;
    }

    public int ActiveSnapshotCount
    {
        get
        {
            lock (_sync)
            {
                return _pinnedSnapshots.Count;
            }
        }
    }

    public long IdleWatermark
    {
        get
        {
            lock (_sync)
            {
                return _idleWatermark;
            }
        }
    }

    public long CurrentLowWatermark
    {
        get
        {
            lock (_sync)
            {
                return ComputeLowWatermarkUnsafe();
            }
        }
    }

    public long Register(long lowLimitTxId)
    {
        if (lowLimitTxId < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(lowLimitTxId),
                lowLimitTxId,
                "Low limit transaction ID cannot be negative.");
        }

        lock (_sync)
        {
            long snapshotId = _nextSnapshotId++;
            _pinnedSnapshots[snapshotId] = lowLimitTxId;
            return snapshotId;
        }
    }

    public long Register(ReadViewWaterline readView)
    {
        ArgumentNullException.ThrowIfNull(readView);
        return Register(readView.LowLimitTxId);
    }

    public bool Unregister(long snapshotId)
    {
        if (snapshotId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(snapshotId), snapshotId, "Snapshot ID must be strictly positive.");
        }

        lock (_sync)
        {
            return _pinnedSnapshots.Remove(snapshotId);
        }
    }

    public void Advance(long snapshotId, long newLowLimitTxId)
    {
        if (snapshotId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(snapshotId), snapshotId, "Snapshot ID must be strictly positive.");
        }

        if (newLowLimitTxId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(newLowLimitTxId), newLowLimitTxId, "Low limit transaction ID cannot be negative.");
        }

        lock (_sync)
        {
            if (!_pinnedSnapshots.TryGetValue(snapshotId, out long currentPinned))
            {
                throw new ArgumentException($"Snapshot handle {snapshotId} is not currently registered.", nameof(snapshotId));
            }

            if (newLowLimitTxId < currentPinned)
            {
                throw new InvalidOperationException(
                    $"Cannot regress snapshot {snapshotId} watermark from {currentPinned} to {newLowLimitTxId}.");
            }

            _pinnedSnapshots[snapshotId] = newLowLimitTxId;
        }
    }

    public void UpdateIdleWatermark(long idleWatermark)
    {
        if (idleWatermark < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(idleWatermark), idleWatermark, "Idle watermark cannot be negative.");
        }

        lock (_sync)
        {
            if (idleWatermark < _idleWatermark)
            {
                throw new InvalidOperationException(
                    $"Cannot regress idle watermark from {_idleWatermark} to {idleWatermark}.");
            }

            _idleWatermark = idleWatermark;
        }
    }

    public bool IsSafeToPurge(long txId)
    {
        if (txId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(txId), txId, "Transaction ID cannot be negative.");
        }

        lock (_sync)
        {
            return txId < ComputeLowWatermarkUnsafe();
        }
    }

    public int CountBlockingSnapshots(long txId)
    {
        if (txId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(txId), txId, "Transaction ID cannot be negative.");
        }

        lock (_sync)
        {
            int count = 0;
            foreach (long pinned in _pinnedSnapshots.Values)
            {
                if (pinned <= txId)
                {
                    count++;
                }
            }

            return count;
        }
    }

    public IReadOnlyList<(long SnapshotId, long LowLimitTxId)> GetOldestSnapshots(int maxCount)
    {
        if (maxCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCount), maxCount, "Maximum count cannot be negative.");
        }

        if (maxCount == 0)
        {
            return Array.Empty<(long SnapshotId, long LowLimitTxId)>();
        }

        lock (_sync)
        {
            if (_pinnedSnapshots.Count == 0)
            {
                return Array.Empty<(long SnapshotId, long LowLimitTxId)>();
            }

            return _pinnedSnapshots
                .OrderBy(static pair => pair.Value)
                .ThenBy(static pair => pair.Key)
                .Take(maxCount)
                .Select(static pair => (pair.Key, pair.Value))
                .ToArray();
        }
    }

    public WatermarkSummary CaptureSummary()
    {
        lock (_sync)
        {
            if (_pinnedSnapshots.Count == 0)
            {
                return new WatermarkSummary(0, _idleWatermark, _idleWatermark, 0);
            }

            long min = long.MaxValue;
            long max = long.MinValue;
            foreach (long pinned in _pinnedSnapshots.Values)
            {
                if (pinned < min)
                {
                    min = pinned;
                }

                if (pinned > max)
                {
                    max = pinned;
                }
            }

            return new WatermarkSummary(_pinnedSnapshots.Count, min, _idleWatermark, max);
        }
    }

    private long ComputeLowWatermarkUnsafe()
    {
        if (_pinnedSnapshots.Count == 0)
        {
            return _idleWatermark;
        }

        long min = long.MaxValue;
        foreach (long pinned in _pinnedSnapshots.Values)
        {
            if (pinned < min)
            {
                min = pinned;
            }
        }

        return min;
    }
}
