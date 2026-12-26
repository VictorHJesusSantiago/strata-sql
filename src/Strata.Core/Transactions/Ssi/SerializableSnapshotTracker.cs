using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using Strata.Core.Storage;

namespace Strata.Core.Transactions.Ssi;

public sealed record SsiTransactionHandle(
    long TransactionId,
    long StartTimestamp,
    long? OldestActiveTxIdAtStart,
    SsiTransactionStatus Status,
    long? CommitTimestamp,
    bool IsReadOnly);

public sealed record SsiCommitOutcome(
    bool Committed,
    long TransactionId,
    long? CommitTimestamp,
    long? AbortedVictimTxId,
    IReadOnlyList<DangerousStructureMatch> DangerousStructures,
    string? FailureReason);

public sealed record SsiTrackerMetrics(
    int ActiveTransactionCount,
    int RetainedCommittedCount,
    long TotalBegun,
    long TotalCommitted,
    long TotalAbortedByClient,
    long TotalAbortedByConflict,
    int GraphEdgeCount,
    long CurrentEpochId,
    long SafeGcHorizon);

/// <summary>
/// Coordenador principal de Serializable Snapshot Isolation (SSI): integra oráculo de timestamps,
/// detecção First-Committer-Wins (write-write), grafo rw-antidependency, detector de estruturas
/// perigosas e coleta de lixo por épocas em um ciclo transacional completo.
/// </summary>
public sealed class SerializableSnapshotTracker
{
    private sealed class InternalTxRecord
    {
        public InternalTxRecord(
            long transactionId,
            long startTimestamp,
            long? oldestActiveTxIdAtStart,
            bool isReadOnly)
        {
            TransactionId = transactionId;
            StartTimestamp = startTimestamp;
            OldestActiveTxIdAtStart = oldestActiveTxIdAtStart;
            IsReadOnly = isReadOnly;
            Status = SsiTransactionStatus.Active;
        }

        public long TransactionId { get; }
        public long StartTimestamp { get; }
        public long? OldestActiveTxIdAtStart { get; }
        public bool IsReadOnly { get; }
        public SsiTransactionStatus Status { get; set; }
        public long? CommitTimestamp { get; set; }
        public HashSet<SsiResourceKey> WriteSet { get; } = new(SsiResourceKeyComparer.Instance);
    }

    private readonly record struct CommittedWriteEntry(long WriterTxId, long CommitTimestamp);

    private readonly object _sync = new();
    private readonly CommitTimestampOracle _oracle;
    private readonly RwAntidependencyGraph _graph;
    private readonly DangerousStructureDetector _detector;
    private readonly EpochGarbageCollector _gc;
    private readonly Dictionary<long, InternalTxRecord> _transactions = new();
    private readonly Dictionary<SsiResourceKey, List<CommittedWriteEntry>> _committedWritersByKey = new(SsiResourceKeyComparer.Instance);
    private readonly Dictionary<SsiResourceKey, HashSet<long>> _activeWritersByKey = new(SsiResourceKeyComparer.Instance);
    private long _nextAutoTxId = 1;
    private long _totalBegun;
    private long _totalCommitted;
    private long _totalAbortedByClient;
    private long _totalAbortedByConflict;

    public SerializableSnapshotTracker(
        CommitTimestampOracle? oracle = null,
        RwAntidependencyGraph? graph = null,
        DangerousStructureDetector? detector = null,
        EpochGarbageCollector? garbageCollector = null)
    {
        _oracle = oracle ?? new CommitTimestampOracle();
        _graph = graph ?? new RwAntidependencyGraph();
        _detector = detector ?? new DangerousStructureDetector();
        _gc = garbageCollector ?? new EpochGarbageCollector();
    }

    public CommitTimestampOracle Oracle => _oracle;
    public RwAntidependencyGraph ConflictGraph => _graph;
    public DangerousStructureDetector Detector => _detector;
    public EpochGarbageCollector GarbageCollector => _gc;

    public SsiTransactionHandle BeginTransaction(long? explicitTxId = null, bool isReadOnly = false)
    {
        lock (_sync)
        {
            long txId;
            if (explicitTxId.HasValue)
            {
                if (explicitTxId.Value <= 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(explicitTxId), "Explicit transaction ID must be positive.");
                }
                txId = explicitTxId.Value;
                if (_transactions.ContainsKey(txId))
                {
                    throw new StrataStorageException("ST8130", $"Transaction {txId} already exists in SSI tracker.");
                }
                if (txId >= _nextAutoTxId)
                {
                    _nextAutoTxId = txId + 1;
                }
            }
            else
            {
                while (_transactions.ContainsKey(_nextAutoTxId))
                {
                    _nextAutoTxId += 1;
                }
                txId = _nextAutoTxId++;
            }

            SsiSnapshotWatermark watermark = _oracle.BeginSnapshot(txId);
            _gc.RegisterActiveTransaction(txId, watermark.ReadTimestamp);

            InternalTxRecord record = new(txId, watermark.ReadTimestamp, watermark.OldestActiveTxId, isReadOnly);
            _transactions[txId] = record;
            _totalBegun += 1;

            return ToHandle(record);
        }
    }

    public IReadOnlyList<RwConflictEdge> RecordRead(long txId, string tableName, string tupleKey)
    {
        lock (_sync)
        {
            InternalTxRecord tx = RequireActiveTransactionUnlocked(txId);
            HashSet<long> concurrent = CollectConcurrentTxIdsUnlocked(tx.TransactionId);
            return _graph.RecordRead(tx.TransactionId, tableName, tupleKey, concurrent);
        }
    }

    public IReadOnlyList<RwConflictEdge> RecordRangeRead(
        long txId,
        string tableName,
        string minKeyInclusive,
        string maxKeyInclusive)
    {
        lock (_sync)
        {
            InternalTxRecord tx = RequireActiveTransactionUnlocked(txId);
            HashSet<long> concurrent = CollectConcurrentTxIdsUnlocked(tx.TransactionId);
            return _graph.RecordRangeRead(tx.TransactionId, tableName, minKeyInclusive, maxKeyInclusive, concurrent);
        }
    }

    public IReadOnlyList<RwConflictEdge> RecordWrite(long txId, string tableName, string tupleKey)
    {
        SsiResourceKey key = new(tableName, tupleKey);

        lock (_sync)
        {
            InternalTxRecord tx = RequireActiveTransactionUnlocked(txId);
            if (tx.IsReadOnly)
            {
                throw new StrataStorageException(
                    "ST8131",
                    $"Read-only transaction {txId} cannot execute write on '{key}'.");
            }

            if (HasConcurrentCommittedWriteUnlocked(key, tx.StartTimestamp, out CommittedWriteEntry winner))
            {
                throw new StrataStorageException(
                    "ST8132",
                    $"First-committer-wins write-write conflict on '{key}': concurrent transaction {winner.WriterTxId} committed at ts={winner.CommitTimestamp} after snapshot ts={tx.StartTimestamp}.");
            }

            tx.WriteSet.Add(key);
            if (!_activeWritersByKey.TryGetValue(key, out HashSet<long>? activeWriters))
            {
                activeWriters = new HashSet<long>();
                _activeWritersByKey[key] = activeWriters;
            }
            activeWriters.Add(txId);

            HashSet<long> concurrent = CollectConcurrentTxIdsUnlocked(tx.TransactionId);
            return _graph.RecordWrite(tx.TransactionId, key.TableName, key.TupleKey, concurrent);
        }
    }

    public bool CanReadVersion(long readerTxId, long writerTxId, long? writerCommitTimestamp)
    {
        if (readerTxId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(readerTxId), "Reader transaction ID must be positive.");
        }
        if (writerTxId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(writerTxId), "Writer transaction ID must be positive.");
        }

        lock (_sync)
        {
            if (!_transactions.TryGetValue(readerTxId, out InternalTxRecord? reader))
            {
                throw new StrataStorageException("ST8130", $"Reader transaction {readerTxId} does not exist in SSI tracker.");
            }
            if (reader.Status == SsiTransactionStatus.Aborted)
            {
                return false;
            }
            if (writerTxId == readerTxId)
            {
                return true;
            }
            if (!writerCommitTimestamp.HasValue)
            {
                return false;
            }
            return writerCommitTimestamp.Value <= reader.StartTimestamp;
        }
    }

    public SsiCommitOutcome TryCommit(long txId)
    {
        lock (_sync)
        {
            InternalTxRecord tx = RequireActiveTransactionUnlocked(txId);

            foreach (SsiResourceKey key in tx.WriteSet)
            {
                if (HasConcurrentCommittedWriteUnlocked(key, tx.StartTimestamp, out CommittedWriteEntry winner))
                {
                    AbortInternalUnlocked(tx, isConflictAbort: true);
                    return new SsiCommitOutcome(
                        false,
                        txId,
                        null,
                        txId,
                        Array.Empty<DangerousStructureMatch>(),
                        $"First-committer-wins write-write conflict on '{key}' with committed transaction {winner.WriterTxId}.");
                }
            }

            SsiCommitValidationResult validation = _detector.EvaluateCommit(
                txId,
                _graph,
                LookupLifecycleUnlocked);

            if (!validation.AllowedToCommit)
            {
                AbortInternalUnlocked(tx, isConflictAbort: true);
                return new SsiCommitOutcome(
                    false,
                    txId,
                    null,
                    txId,
                    validation.DangerousStructures,
                    validation.RejectionReason);
            }

            CommitTimestampAllocation allocation = _oracle.AllocateCommitTimestamp(txId);
            tx.Status = SsiTransactionStatus.Committed;
            tx.CommitTimestamp = allocation.CommitTimestamp;
            _totalCommitted += 1;

            foreach (SsiResourceKey key in tx.WriteSet)
            {
                RemoveActiveWriterKeyUnlocked(key, txId);
                if (!_committedWritersByKey.TryGetValue(key, out List<CommittedWriteEntry>? list))
                {
                    list = new List<CommittedWriteEntry>();
                    _committedWritersByKey[key] = list;
                }
                list.Add(new CommittedWriteEntry(txId, allocation.CommitTimestamp));
            }

            _graph.MarkWriterCommitted(txId, allocation.CommitTimestamp);
            _gc.MarkTransactionCommitted(txId, allocation.CommitTimestamp);

            return new SsiCommitOutcome(
                true,
                txId,
                allocation.CommitTimestamp,
                null,
                Array.Empty<DangerousStructureMatch>(),
                null);
        }
    }

    public long CommitOrThrow(long txId)
    {
        SsiCommitOutcome outcome = TryCommit(txId);
        if (!outcome.Committed || !outcome.CommitTimestamp.HasValue)
        {
            throw new StrataStorageException(
                "ST8134",
                outcome.FailureReason ?? $"Serialization failure committing transaction {txId}.");
        }
        return outcome.CommitTimestamp.Value;
    }

    public bool Abort(long txId)
    {
        if (txId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(txId), "Transaction ID must be positive.");
        }

        lock (_sync)
        {
            if (!_transactions.TryGetValue(txId, out InternalTxRecord? tx))
            {
                throw new StrataStorageException("ST8130", $"Transaction {txId} does not exist in SSI tracker.");
            }
            if (tx.Status == SsiTransactionStatus.Committed)
            {
                throw new StrataStorageException("ST8133", $"Cannot abort already committed transaction {txId}.");
            }
            if (tx.Status == SsiTransactionStatus.Aborted)
            {
                return false;
            }

            AbortInternalUnlocked(tx, isConflictAbort: false);
            return true;
        }
    }

    public EpochCollectionResult RunGarbageCollection(int? maxReclaimCount = null)
    {
        lock (_sync)
        {
            EpochCollectionResult result = _gc.Collect(_graph, _oracle, maxReclaimCount);
            if (result.ReclaimedTransactionIds.Count > 0)
            {
                HashSet<long> reclaimed = new(result.ReclaimedTransactionIds);
                foreach (long txId in result.ReclaimedTransactionIds)
                {
                    if (_transactions.TryGetValue(txId, out InternalTxRecord? tx))
                    {
                        foreach (SsiResourceKey key in tx.WriteSet)
                        {
                            PruneCommittedWriterEntryUnlocked(key, reclaimed);
                        }
                        _transactions.Remove(txId);
                    }
                }
            }
            return result;
        }
    }

    public bool TryGetTransaction(long txId, [NotNullWhen(true)] out SsiTransactionHandle? handle)
    {
        if (txId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(txId), "Transaction ID must be positive.");
        }

        lock (_sync)
        {
            if (_transactions.TryGetValue(txId, out InternalTxRecord? tx))
            {
                handle = ToHandle(tx);
                return true;
            }
            handle = null;
            return false;
        }
    }

    public SsiTransactionHandle GetTransaction(long txId)
    {
        if (!TryGetTransaction(txId, out SsiTransactionHandle? handle))
        {
            throw new StrataStorageException("ST8130", $"Transaction {txId} does not exist in SSI tracker.");
        }
        return handle;
    }

    public SsiTrackerMetrics GetMetrics()
    {
        lock (_sync)
        {
            return new SsiTrackerMetrics(
                _oracle.ActiveCount,
                _gc.RetainedCommittedCount,
                _totalBegun,
                _totalCommitted,
                _totalAbortedByClient,
                _totalAbortedByConflict,
                _graph.EdgeCount,
                _gc.CurrentEpochId,
                _gc.ComputeSafeHorizon(_oracle));
        }
    }

    private InternalTxRecord RequireActiveTransactionUnlocked(long txId)
    {
        if (txId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(txId), $"Transaction ID must be positive (received {txId}).");
        }
        if (!_transactions.TryGetValue(txId, out InternalTxRecord? tx))
        {
            throw new StrataStorageException("ST8130", $"Transaction {txId} does not exist in SSI tracker.");
        }
        if (tx.Status != SsiTransactionStatus.Active)
        {
            throw new StrataStorageException(
                "ST8133",
                $"Transaction {txId} is not active (current status: {tx.Status}).");
        }
        return tx;
    }

    private HashSet<long> CollectConcurrentTxIdsUnlocked(long txId)
    {
        HashSet<long> concurrent = new();
        foreach (InternalTxRecord other in _transactions.Values)
        {
            if (other.TransactionId != txId
                && other.Status != SsiTransactionStatus.Aborted
                && _oracle.AreConcurrent(txId, other.TransactionId))
            {
                concurrent.Add(other.TransactionId);
            }
        }
        return concurrent;
    }

    private SsiLifecycleInfo LookupLifecycleUnlocked(long txId)
    {
        if (_transactions.TryGetValue(txId, out InternalTxRecord? tx))
        {
            return new SsiLifecycleInfo(tx.Status, tx.StartTimestamp, tx.CommitTimestamp);
        }
        if (_oracle.IsAborted(txId))
        {
            return new SsiLifecycleInfo(SsiTransactionStatus.Aborted, 0, null);
        }
        if (_oracle.TryGetTimestamps(txId, out long startTs, out long? commitTs))
        {
            SsiTransactionStatus status = commitTs.HasValue
                ? SsiTransactionStatus.Committed
                : SsiTransactionStatus.Active;
            return new SsiLifecycleInfo(status, startTs, commitTs);
        }
        return new SsiLifecycleInfo(SsiTransactionStatus.Aborted, 0, null);
    }

    private bool HasConcurrentCommittedWriteUnlocked(
        SsiResourceKey key,
        long readerOrWriterStartTs,
        out CommittedWriteEntry conflict)
    {
        if (_committedWritersByKey.TryGetValue(key, out List<CommittedWriteEntry>? list))
        {
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (list[i].CommitTimestamp > readerOrWriterStartTs)
                {
                    conflict = list[i];
                    return true;
                }
            }
        }
        conflict = default;
        return false;
    }

    private void AbortInternalUnlocked(InternalTxRecord tx, bool isConflictAbort)
    {
        tx.Status = SsiTransactionStatus.Aborted;
        if (isConflictAbort)
        {
            _totalAbortedByConflict += 1;
        }
        else
        {
            _totalAbortedByClient += 1;
        }

        foreach (SsiResourceKey key in tx.WriteSet)
        {
            RemoveActiveWriterKeyUnlocked(key, tx.TransactionId);
        }

        _oracle.MarkAborted(tx.TransactionId);
        _gc.MarkTransactionAborted(tx.TransactionId);
        _graph.RemoveTransaction(tx.TransactionId);
    }

    private void RemoveActiveWriterKeyUnlocked(SsiResourceKey key, long txId)
    {
        if (_activeWritersByKey.TryGetValue(key, out HashSet<long>? active))
        {
            active.Remove(txId);
            if (active.Count == 0)
            {
                _activeWritersByKey.Remove(key);
            }
        }
    }

    private void PruneCommittedWriterEntryUnlocked(SsiResourceKey key, HashSet<long> reclaimedTxIds)
    {
        if (!_committedWritersByKey.TryGetValue(key, out List<CommittedWriteEntry>? list))
        {
            return;
        }
        for (int i = list.Count - 1; i >= 0; i--)
        {
            if (reclaimedTxIds.Contains(list[i].WriterTxId))
            {
                list.RemoveAt(i);
            }
        }
        if (list.Count == 0)
        {
            _committedWritersByKey.Remove(key);
        }
    }

    private static SsiTransactionHandle ToHandle(InternalTxRecord tx)
    {
        return new SsiTransactionHandle(
            tx.TransactionId,
            tx.StartTimestamp,
            tx.OldestActiveTxIdAtStart,
            tx.Status,
            tx.CommitTimestamp,
            tx.IsReadOnly);
    }
}
