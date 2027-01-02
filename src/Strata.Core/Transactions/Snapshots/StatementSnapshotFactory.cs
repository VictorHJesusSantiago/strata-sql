using System;
using System.Collections.Generic;

namespace Strata.Core.Transactions.Snapshots;

public enum SnapshotIsolationMode
{
    ReadCommitted,
    RepeatableRead,
    Snapshot
}

public sealed class StatementSnapshotFactory
{
    private readonly object _sync = new();
    private readonly SortedSet<long> _activeWriters = new();
    private readonly LowWatermarkTracker _watermarkTracker;
    private long _nextTxId;
    private long _nextSequence = 1;

    public StatementSnapshotFactory(LowWatermarkTracker? watermarkTracker = null, long initialNextTxId = 1)
    {
        if (initialNextTxId <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(initialNextTxId),
                initialNextTxId,
                "Initial next transaction ID must be strictly positive.");
        }

        _nextTxId = initialNextTxId;
        _watermarkTracker = watermarkTracker ?? new LowWatermarkTracker(initialNextTxId);
    }

    public LowWatermarkTracker WatermarkTracker => _watermarkTracker;

    public long NextTxId
    {
        get
        {
            lock (_sync)
            {
                return _nextTxId;
            }
        }
    }

    public long CurrentSequence
    {
        get
        {
            lock (_sync)
            {
                return _nextSequence - 1;
            }
        }
    }

    public int ActiveWriterCount
    {
        get
        {
            lock (_sync)
            {
                return _activeWriters.Count;
            }
        }
    }

    public long BeginWriter()
    {
        lock (_sync)
        {
            long txId = _nextTxId++;
            _activeWriters.Add(txId);
            return txId;
        }
    }

    public void CompleteWriter(long txId)
    {
        if (txId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(txId), txId, "Transaction ID must be strictly positive.");
        }

        long newIdleWatermark;
        lock (_sync)
        {
            if (!_activeWriters.Remove(txId))
            {
                throw new InvalidOperationException($"Writer transaction {txId} is not currently active.");
            }

            newIdleWatermark = _activeWriters.Count == 0 ? _nextTxId : _activeWriters.Min;
        }

        long currentIdle = _watermarkTracker.IdleWatermark;
        if (newIdleWatermark > currentIdle)
        {
            _watermarkTracker.UpdateIdleWatermark(newIdleWatermark);
        }
    }

    public ReadViewWaterline AcquireStatementSnapshot(
        long readerTxId,
        SnapshotIsolationMode isolationMode,
        ReadViewWaterline? existingTxSnapshot,
        out long watermarkHandle)
    {
        if (readerTxId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(readerTxId), readerTxId, "Reader transaction ID cannot be negative.");
        }

        if (isolationMode is SnapshotIsolationMode.RepeatableRead or SnapshotIsolationMode.Snapshot
            && existingTxSnapshot is not null)
        {
            if (readerTxId > 0 && existingTxSnapshot.CreatorTxId != 0 && existingTxSnapshot.CreatorTxId != readerTxId)
            {
                throw new ArgumentException(
                    $"Existing snapshot creator {existingTxSnapshot.CreatorTxId} does not match reader {readerTxId}.",
                    nameof(existingTxSnapshot));
            }

            watermarkHandle = 0;
            return existingTxSnapshot;
        }

        long highLimit;
        long sequence;
        ActiveTxSnapshotArray activeArray;

        lock (_sync)
        {
            highLimit = _nextTxId;
            if (readerTxId >= highLimit)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(readerTxId),
                    readerTxId,
                    $"Reader transaction ID {readerTxId} must be less than next transaction ID {highLimit}.");
            }

            sequence = _nextSequence++;
            activeArray = BuildActiveArrayUnsafe(readerTxId);
        }

        var view = new ReadViewWaterline(readerTxId, highLimit, activeArray, sequence);
        watermarkHandle = _watermarkTracker.Register(view);
        return view;
    }

    public ReadViewWaterline CreateAdHocReadView(
        long creatorTxId,
        long highLimitTxId,
        IEnumerable<long> activeWriters,
        out long watermarkHandle)
    {
        ArgumentNullException.ThrowIfNull(activeWriters);

        long sequence;
        lock (_sync)
        {
            sequence = _nextSequence++;
        }

        var view = ReadViewWaterline.CreateNormalized(creatorTxId, highLimitTxId, activeWriters, sequence);
        watermarkHandle = _watermarkTracker.Register(view);
        return view;
    }

    public bool ReleaseSnapshot(long watermarkHandle)
    {
        if (watermarkHandle == 0)
        {
            return false;
        }

        return _watermarkTracker.Unregister(watermarkHandle);
    }

    public (RepeatableReadGuard Guard, long WatermarkHandle) BuildGuardedSession(
        long transactionId,
        int maxTrackedKeys = 65536)
    {
        var guard = new RepeatableReadGuard(transactionId, maxTrackedKeys);
        ReadViewWaterline snapshot = AcquireStatementSnapshot(
            transactionId,
            SnapshotIsolationMode.RepeatableRead,
            null,
            out long handle);
        guard.PinSnapshot(snapshot);
        return (guard, handle);
    }

    public long[] GetActiveWritersSnapshot()
    {
        lock (_sync)
        {
            if (_activeWriters.Count == 0)
            {
                return Array.Empty<long>();
            }

            var result = new long[_activeWriters.Count];
            _activeWriters.CopyTo(result);
            return result;
        }
    }

    private ActiveTxSnapshotArray BuildActiveArrayUnsafe(long excludedCreatorTxId)
    {
        if (_activeWriters.Count == 0)
        {
            return ActiveTxSnapshotArray.Empty;
        }

        var filtered = new List<long>(_activeWriters.Count);
        foreach (long writerTxId in _activeWriters)
        {
            if (writerTxId != excludedCreatorTxId)
            {
                filtered.Add(writerTxId);
            }
        }

        return filtered.Count == 0 ? ActiveTxSnapshotArray.Empty : new ActiveTxSnapshotArray(filtered);
    }
}
