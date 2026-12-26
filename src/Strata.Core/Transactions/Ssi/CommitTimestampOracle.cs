using System;
using System.Collections.Generic;
using Strata.Core.Storage;

namespace Strata.Core.Transactions.Ssi;

public readonly record struct SsiSnapshotWatermark(
    long ReadTimestamp,
    long? OldestActiveTxId,
    int ActiveTransactionCount);

public sealed record CommitTimestampAllocation(
    long TransactionId,
    long SnapshotTimestamp,
    long CommitTimestamp,
    long LifetimeSpan);

public sealed record CommitOracleSnapshot(
    long CurrentTimestamp,
    long HighWaterMark,
    long MaxExternalAdvanceJump,
    int ActiveCount,
    int RetainedCommitCount,
    long TotalBegun,
    long TotalCommitted,
    long TotalAborted,
    long ExternalSyncAdvances);

/// <summary>
/// Oráculo monotônico de timestamps de snapshot e commit para SSI (Serializable Snapshot Isolation),
/// garantindo ordenação total de commits, cálculo de janelas de concorrência e marca d'água segura de GC.
/// </summary>
public sealed class CommitTimestampOracle
{
    private sealed class TxTimestampState
    {
        public TxTimestampState(long transactionId, long snapshotTimestamp)
        {
            TransactionId = transactionId;
            SnapshotTimestamp = snapshotTimestamp;
        }

        public long TransactionId { get; }
        public long SnapshotTimestamp { get; }
        public long? CommitTimestamp { get; set; }
    }

    private readonly object _sync = new();
    private readonly long _maxExternalAdvanceJump;
    private readonly Dictionary<long, TxTimestampState> _active = new();
    private readonly Dictionary<long, TxTimestampState> _committed = new();
    private readonly HashSet<long> _aborted = new();
    private long _currentTimestamp;
    private long _highWaterMark;
    private long _totalBegun;
    private long _totalCommitted;
    private long _totalAborted;
    private long _externalSyncAdvances;

    public CommitTimestampOracle(long initialTimestamp = 1, long maxExternalAdvanceJump = 1_000_000)
    {
        if (initialTimestamp < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(initialTimestamp), "Initial timestamp must be >= 1.");
        }
        if (maxExternalAdvanceJump < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxExternalAdvanceJump), "Max external advance jump must be >= 1.");
        }

        _currentTimestamp = initialTimestamp;
        _highWaterMark = initialTimestamp;
        _maxExternalAdvanceJump = maxExternalAdvanceJump;
    }

    public long CurrentTimestamp
    {
        get
        {
            lock (_sync)
            {
                return _currentTimestamp;
            }
        }
    }

    public long HighWaterMark
    {
        get
        {
            lock (_sync)
            {
                return _highWaterMark;
            }
        }
    }

    public int ActiveCount
    {
        get
        {
            lock (_sync)
            {
                return _active.Count;
            }
        }
    }

    public int RetainedCommitCount
    {
        get
        {
            lock (_sync)
            {
                return _committed.Count;
            }
        }
    }

    public SsiSnapshotWatermark BeginSnapshot(long txId)
    {
        ValidateTxId(txId, nameof(txId));
        lock (_sync)
        {
            if (_active.ContainsKey(txId) || _committed.ContainsKey(txId) || _aborted.Contains(txId))
            {
                throw new StrataStorageException(
                    "ST8101",
                    $"Transaction {txId} already has a registered timestamp lifecycle.");
            }

            long? oldestActiveTx = FindOldestActiveTxIdUnlocked();
            TxTimestampState state = new(txId, _currentTimestamp);
            _active[txId] = state;
            _totalBegun += 1;

            return new SsiSnapshotWatermark(
                _currentTimestamp,
                oldestActiveTx ?? txId,
                _active.Count);
        }
    }

    public CommitTimestampAllocation AllocateCommitTimestamp(long txId, long? minRequiredTimestamp = null)
    {
        ValidateTxId(txId, nameof(txId));
        if (minRequiredTimestamp.HasValue && minRequiredTimestamp.Value <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(minRequiredTimestamp),
                "Minimum required commit timestamp must be positive.");
        }

        lock (_sync)
        {
            if (!_active.TryGetValue(txId, out TxTimestampState? state))
            {
                if (_committed.ContainsKey(txId))
                {
                    throw new StrataStorageException("ST8102", $"Transaction {txId} is already committed.");
                }
                if (_aborted.Contains(txId))
                {
                    throw new StrataStorageException("ST8103", $"Transaction {txId} is already aborted.");
                }
                throw new StrataStorageException("ST8104", $"Transaction {txId} is not active in CommitTimestampOracle.");
            }

            long candidate = _currentTimestamp + 1;
            if (minRequiredTimestamp.HasValue && minRequiredTimestamp.Value > candidate)
            {
                long jump = minRequiredTimestamp.Value - _currentTimestamp;
                if (jump > _maxExternalAdvanceJump)
                {
                    throw new StrataStorageException(
                        "ST8105",
                        $"Requested commit timestamp {minRequiredTimestamp.Value} exceeds max advance jump {_maxExternalAdvanceJump} from {_currentTimestamp}.");
                }
                candidate = minRequiredTimestamp.Value;
            }

            _currentTimestamp = candidate;
            if (candidate > _highWaterMark)
            {
                _highWaterMark = candidate;
            }

            _active.Remove(txId);
            state.CommitTimestamp = candidate;
            _committed[txId] = state;
            _totalCommitted += 1;

            return new CommitTimestampAllocation(
                txId,
                state.SnapshotTimestamp,
                candidate,
                candidate - state.SnapshotTimestamp);
        }
    }

    public bool MarkAborted(long txId)
    {
        ValidateTxId(txId, nameof(txId));
        lock (_sync)
        {
            if (_committed.ContainsKey(txId))
            {
                throw new StrataStorageException("ST8102", $"Cannot abort already committed transaction {txId}.");
            }
            if (_aborted.Contains(txId))
            {
                return false;
            }
            if (!_active.Remove(txId))
            {
                return false;
            }

            _aborted.Add(txId);
            _totalAborted += 1;
            return true;
        }
    }

    public long AdvanceToAtLeast(long observedTimestamp)
    {
        if (observedTimestamp <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(observedTimestamp), "Observed timestamp must be positive.");
        }

        lock (_sync)
        {
            if (observedTimestamp <= _currentTimestamp)
            {
                return _currentTimestamp;
            }

            long jump = observedTimestamp - _currentTimestamp;
            if (jump > _maxExternalAdvanceJump)
            {
                throw new StrataStorageException(
                    "ST8105",
                    $"External timestamp {observedTimestamp} exceeds max advance jump {_maxExternalAdvanceJump} from {_currentTimestamp}.");
            }

            _currentTimestamp = observedTimestamp;
            if (observedTimestamp > _highWaterMark)
            {
                _highWaterMark = observedTimestamp;
            }
            _externalSyncAdvances += 1;
            return _currentTimestamp;
        }
    }

    public bool TryGetTimestamps(long txId, out long snapshotTimestamp, out long? commitTimestamp)
    {
        ValidateTxId(txId, nameof(txId));
        lock (_sync)
        {
            if (_active.TryGetValue(txId, out TxTimestampState? activeState))
            {
                snapshotTimestamp = activeState.SnapshotTimestamp;
                commitTimestamp = null;
                return true;
            }
            if (_committed.TryGetValue(txId, out TxTimestampState? committedState))
            {
                snapshotTimestamp = committedState.SnapshotTimestamp;
                commitTimestamp = committedState.CommitTimestamp;
                return true;
            }
            snapshotTimestamp = 0;
            commitTimestamp = null;
            return false;
        }
    }

    public bool IsAborted(long txId)
    {
        ValidateTxId(txId, nameof(txId));
        lock (_sync)
        {
            return _aborted.Contains(txId);
        }
    }

    public bool IsCommittedVisibleTo(long writerTxId, long readerTxId)
    {
        ValidateTxId(writerTxId, nameof(writerTxId));
        ValidateTxId(readerTxId, nameof(readerTxId));

        lock (_sync)
        {
            if (_aborted.Contains(writerTxId) || _aborted.Contains(readerTxId))
            {
                return false;
            }
            if (writerTxId == readerTxId)
            {
                return _active.ContainsKey(readerTxId) || _committed.ContainsKey(readerTxId);
            }
            if (!_committed.TryGetValue(writerTxId, out TxTimestampState? writerState) || !writerState.CommitTimestamp.HasValue)
            {
                return false;
            }

            TxTimestampState? readerState = FindNonAbortedStateUnlocked(readerTxId);
            if (readerState is null)
            {
                throw new StrataStorageException("ST8104", $"Reader transaction {readerTxId} is not tracked by CommitTimestampOracle.");
            }

            return writerState.CommitTimestamp.Value <= readerState.SnapshotTimestamp;
        }
    }

    public bool AreConcurrent(long txA, long txB)
    {
        ValidateTxId(txA, nameof(txA));
        ValidateTxId(txB, nameof(txB));
        if (txA == txB)
        {
            return false;
        }

        lock (_sync)
        {
            TxTimestampState? stateA = FindNonAbortedStateUnlocked(txA);
            TxTimestampState? stateB = FindNonAbortedStateUnlocked(txB);
            if (stateA is null || stateB is null)
            {
                return false;
            }

            if (stateA.CommitTimestamp.HasValue && stateA.CommitTimestamp.Value <= stateB.SnapshotTimestamp)
            {
                return false;
            }
            if (stateB.CommitTimestamp.HasValue && stateB.CommitTimestamp.Value <= stateA.SnapshotTimestamp)
            {
                return false;
            }

            return true;
        }
    }

    public long? GetOldestActiveSnapshotTimestamp()
    {
        lock (_sync)
        {
            return GetOldestActiveSnapshotTimestampUnlocked();
        }
    }

    public long GetSafeGarbageCollectionWatermark()
    {
        lock (_sync)
        {
            return GetSafeGarbageCollectionWatermarkUnlocked();
        }
    }

    public int PruneCommittedBefore(long maxCommitTimestamp, bool enforceSafeWatermark = true)
    {
        if (maxCommitTimestamp < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCommitTimestamp), "Commit timestamp cutoff cannot be negative.");
        }

        lock (_sync)
        {
            long safeWatermark = GetSafeGarbageCollectionWatermarkUnlocked();
            if (enforceSafeWatermark && maxCommitTimestamp > safeWatermark)
            {
                throw new StrataStorageException(
                    "ST8106",
                    $"Cannot prune commits through {maxCommitTimestamp}; safe GC watermark is {safeWatermark}.");
            }

            List<long> toRemove = new();
            foreach (KeyValuePair<long, TxTimestampState> pair in _committed)
            {
                if (pair.Value.CommitTimestamp.HasValue && pair.Value.CommitTimestamp.Value <= maxCommitTimestamp)
                {
                    toRemove.Add(pair.Key);
                }
            }

            foreach (long txId in toRemove)
            {
                _committed.Remove(txId);
            }
            return toRemove.Count;
        }
    }

    public int PruneCommittedTransactions(IEnumerable<long> transactionIds)
    {
        ArgumentNullException.ThrowIfNull(transactionIds);
        lock (_sync)
        {
            int removed = 0;
            foreach (long txId in transactionIds)
            {
                if (_committed.Remove(txId))
                {
                    removed += 1;
                }
            }
            return removed;
        }
    }

    public CommitOracleSnapshot GetDiagnostics()
    {
        lock (_sync)
        {
            return new CommitOracleSnapshot(
                _currentTimestamp,
                _highWaterMark,
                _maxExternalAdvanceJump,
                _active.Count,
                _committed.Count,
                _totalBegun,
                _totalCommitted,
                _totalAborted,
                _externalSyncAdvances);
        }
    }

    private TxTimestampState? FindNonAbortedStateUnlocked(long txId)
    {
        if (_active.TryGetValue(txId, out TxTimestampState? active))
        {
            return active;
        }
        if (_committed.TryGetValue(txId, out TxTimestampState? committed))
        {
            return committed;
        }
        return null;
    }

    private long? FindOldestActiveTxIdUnlocked()
    {
        if (_active.Count == 0)
        {
            return null;
        }

        long oldestTxId = long.MaxValue;
        long oldestStart = long.MaxValue;
        foreach (TxTimestampState state in _active.Values)
        {
            if (state.SnapshotTimestamp < oldestStart
                || (state.SnapshotTimestamp == oldestStart && state.TransactionId < oldestTxId))
            {
                oldestStart = state.SnapshotTimestamp;
                oldestTxId = state.TransactionId;
            }
        }
        return oldestTxId;
    }

    private long? GetOldestActiveSnapshotTimestampUnlocked()
    {
        if (_active.Count == 0)
        {
            return null;
        }

        long minStart = long.MaxValue;
        foreach (TxTimestampState state in _active.Values)
        {
            if (state.SnapshotTimestamp < minStart)
            {
                minStart = state.SnapshotTimestamp;
            }
        }
        return minStart;
    }

    private long GetSafeGarbageCollectionWatermarkUnlocked()
    {
        long? oldestActive = GetOldestActiveSnapshotTimestampUnlocked();
        return oldestActive ?? _currentTimestamp;
    }

    private static void ValidateTxId(long txId, string paramName)
    {
        if (txId <= 0)
        {
            throw new ArgumentOutOfRangeException(paramName, $"Transaction ID must be positive (received {txId}).");
        }
    }
}
