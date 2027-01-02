using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Transactions.Pipeline;

public enum WalRecordPriority
{
    Normal = 0,
    High = 1
}

public sealed record WalBatchItem(
    long Sequence,
    long TransactionId,
    long Lsn,
    int PayloadBytes,
    long EnqueuedAtTicks,
    WalRecordPriority Priority = WalRecordPriority.Normal);

public sealed record WalBatchQueueSnapshot(
    int Count,
    long CurrentBytes,
    long HighWatermarkBytes,
    long LastEnqueuedLsn,
    long TotalEnqueued,
    long TotalDequeued,
    long RejectedCount,
    long DroppedCount);

public sealed class WriteAheadBatchQueue
{
    private readonly object _gate = new();
    private readonly List<WalBatchItem> _items = new();
    private readonly int _maxItems;
    private readonly long _maxBytes;
    private readonly bool _requireMonotonicLsn;
    private long _nextSequence = 1;
    private long _currentBytes;
    private long _highWatermarkBytes;
    private long _lastEnqueuedLsn;
    private long _totalEnqueued;
    private long _totalDequeued;
    private long _rejectedCount;
    private long _droppedCount;

    public WriteAheadBatchQueue(int maxItems, long maxBytes, bool requireMonotonicLsn = true)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxItems);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        _maxItems = maxItems;
        _maxBytes = maxBytes;
        _requireMonotonicLsn = requireMonotonicLsn;
    }

    public bool TryEnqueue(
        long transactionId,
        long lsn,
        int payloadBytes,
        long enqueuedAtTicks,
        out WalBatchItem? item,
        WalRecordPriority priority = WalRecordPriority.Normal)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(transactionId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lsn);
        ArgumentOutOfRangeException.ThrowIfNegative(payloadBytes);

        lock (_gate)
        {
            if (_requireMonotonicLsn && lsn <= _lastEnqueuedLsn)
            {
                _rejectedCount++;
                item = null;
                return false;
            }

            if (_items.Count >= _maxItems || _currentBytes + payloadBytes > _maxBytes)
            {
                _rejectedCount++;
                item = null;
                return false;
            }

            long seq = _nextSequence++;
            WalBatchItem created = new(seq, transactionId, lsn, payloadBytes, enqueuedAtTicks, priority);
            _items.Add(created);
            _currentBytes += payloadBytes;
            if (_currentBytes > _highWatermarkBytes)
            {
                _highWatermarkBytes = _currentBytes;
            }

            if (lsn > _lastEnqueuedLsn)
            {
                _lastEnqueuedLsn = lsn;
            }

            _totalEnqueued++;
            item = created;
            return true;
        }
    }

    public WalBatchItem Enqueue(
        long transactionId,
        long lsn,
        int payloadBytes,
        long enqueuedAtTicks,
        WalRecordPriority priority = WalRecordPriority.Normal)
    {
        if (!TryEnqueue(transactionId, lsn, payloadBytes, enqueuedAtTicks, out WalBatchItem? item, priority) || item is null)
        {
            throw new InvalidOperationException(
                $"Cannot enqueue WAL record for transaction {transactionId} at LSN {lsn} ({payloadBytes} bytes).");
        }

        return item;
    }

    public IReadOnlyList<WalBatchItem> DequeueBatch(int maxCount, long maxBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);

        lock (_gate)
        {
            if (_items.Count == 0)
            {
                return Array.Empty<WalBatchItem>();
            }

            List<WalBatchItem> batch = new();
            long batchBytes = 0;

            while (_items.Count > 0 && batch.Count < maxCount)
            {
                WalBatchItem head = _items[0];
                if (batch.Count > 0 && batchBytes + head.PayloadBytes > maxBytes)
                {
                    break;
                }

                _items.RemoveAt(0);
                _currentBytes -= head.PayloadBytes;
                batchBytes += head.PayloadBytes;
                batch.Add(head);
            }

            _totalDequeued += batch.Count;
            return batch;
        }
    }

    public int DropTransaction(long transactionId)
    {
        lock (_gate)
        {
            int removed = 0;
            for (int i = _items.Count - 1; i >= 0; i--)
            {
                if (_items[i].TransactionId == transactionId)
                {
                    _currentBytes -= _items[i].PayloadBytes;
                    _items.RemoveAt(i);
                    removed++;
                }
            }

            _droppedCount += removed;
            return removed;
        }
    }

    public int TrimThroughLsn(long flushedLsn)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(flushedLsn);

        lock (_gate)
        {
            int removed = 0;
            for (int i = _items.Count - 1; i >= 0; i--)
            {
                if (_items[i].Lsn <= flushedLsn)
                {
                    _currentBytes -= _items[i].PayloadBytes;
                    _items.RemoveAt(i);
                    removed++;
                }
            }

            _totalDequeued += removed;
            return removed;
        }
    }

    public bool ShouldTriggerFlush(int countThreshold, long byteThreshold, long maxAgeTicks, long nowTicks)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(countThreshold);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(byteThreshold);
        ArgumentOutOfRangeException.ThrowIfNegative(maxAgeTicks);

        lock (_gate)
        {
            if (_items.Count == 0)
            {
                return false;
            }

            if (_items.Any(item => item.Priority == WalRecordPriority.High))
            {
                return true;
            }

            if (_items.Count >= countThreshold || _currentBytes >= byteThreshold)
            {
                return true;
            }

            return ComputeWaitAgeTicksLocked(nowTicks) >= maxAgeTicks;
        }
    }

    public WalBatchItem? PeekOldest()
    {
        lock (_gate)
        {
            return _items.Count > 0 ? _items[0] : null;
        }
    }

    public long ComputeWaitAgeTicks(long nowTicks)
    {
        lock (_gate)
        {
            return ComputeWaitAgeTicksLocked(nowTicks);
        }
    }

    public WalBatchQueueSnapshot Snapshot()
    {
        lock (_gate)
        {
            return new WalBatchQueueSnapshot(
                _items.Count,
                _currentBytes,
                _highWatermarkBytes,
                _lastEnqueuedLsn,
                _totalEnqueued,
                _totalDequeued,
                _rejectedCount,
                _droppedCount);
        }
    }

    private long ComputeWaitAgeTicksLocked(long nowTicks)
    {
        if (_items.Count == 0)
        {
            return 0;
        }

        long oldest = _items[0].EnqueuedAtTicks;
        return nowTicks > oldest ? nowTicks - oldest : 0;
    }
}
