using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Strata.Core.Storage;

namespace Strata.Core.Transactions.Optimistic;

public enum OptimisticValidationMode : byte
{
    Backward = 1,
    Forward = 2,
    Hybrid = 3
}

public enum ForwardConflictResolution : byte
{
    PoisonActiveReaders = 1,
    AbortCommittingWriter = 2
}

public enum OptimisticTxState : byte
{
    Active = 1,
    Poisoned = 2,
    Committed = 3,
    Aborted = 4
}

public sealed record CommittedVersionEntry(
    OccTargetId Target,
    long Version,
    long WriterTransactionId,
    bool IsDeleted,
    string? ValueTag);

public sealed record OptimisticTxSnapshot(
    long TransactionId,
    long StartTimestamp,
    long? CommitTimestamp,
    OptimisticTxState State,
    bool IsReadOnly,
    string WorkloadTag,
    int ReadCount,
    int WriteCount,
    int RangeReadCount,
    string? PoisonReason);

public sealed record OptimisticValidationResult(
    long TransactionId,
    bool IsValid,
    bool Committed,
    long StartTimestamp,
    long? CommitTimestamp,
    OptimisticValidationMode Mode,
    IReadOnlyList<OccConflictDetail> Conflicts,
    IReadOnlyList<long> PoisonedActiveTransactions);

public sealed record CoordinatorMetricsSnapshot(
    long CurrentCommitTimestamp,
    int ActiveTransactionCount,
    int CommittedHistoryCount,
    int TrackedKeyCount,
    long TotalStarted,
    long TotalCommitted,
    long TotalAbortedByConflict,
    long TotalAbortedExplicitly,
    long TotalForwardPoisoned,
    long TotalPrunedHistoryEntries);

/// <summary>
/// Coordinates Optimistic Concurrency Control (OCC) transaction lifecycles across
/// Backward, Forward, and Hybrid validation modes with committed version tracking and history pruning.
/// </summary>
public sealed class OptimisticValidationCoordinator
{
    private sealed class ActiveTxRecord
    {
        public ActiveTxRecord(long transactionId, long startTimestamp, bool isReadOnly, string workloadTag)
        {
            TransactionId = transactionId;
            StartTimestamp = startTimestamp;
            IsReadOnly = isReadOnly;
            WorkloadTag = workloadTag;
            State = OptimisticTxState.Active;
        }

        public long TransactionId { get; }
        public long StartTimestamp { get; }
        public bool IsReadOnly { get; }
        public string WorkloadTag { get; }
        public OptimisticTxState State { get; set; }
        public long? CommitTimestamp { get; set; }
        public Dictionary<OccTargetId, OccReadEntry> Reads { get; } = new(OccTargetIdComparer.Instance);
        public Dictionary<OccTargetId, OccWriteEntry> Writes { get; } = new(OccTargetIdComparer.Instance);
        public Dictionary<OccTargetId, string?> WriteValueTags { get; } = new(OccTargetIdComparer.Instance);
        public List<OccRangePredicate> RangeReads { get; } = new();
        public List<OccConflictDetail> PoisonConflicts { get; } = new();
        public string? PoisonReason { get; set; }

        public OccTransactionFootprint ToFootprint(long? overrideCommitTs = null)
        {
            return new OccTransactionFootprint(
                TransactionId,
                StartTimestamp,
                overrideCommitTs ?? CommitTimestamp,
                Reads.Values.ToArray(),
                Writes.Values.ToArray(),
                RangeReads.ToArray());
        }

        public OptimisticTxSnapshot ToSnapshot()
        {
            return new OptimisticTxSnapshot(
                TransactionId,
                StartTimestamp,
                CommitTimestamp,
                State,
                IsReadOnly,
                WorkloadTag,
                Reads.Count,
                Writes.Count,
                RangeReads.Count,
                PoisonReason);
        }
    }

    private readonly object _sync = new();
    private readonly OptimisticValidationMode _mode;
    private readonly ForwardConflictResolution _forwardResolution;
    private readonly WriteSetConflictChecker _conflictChecker;
    private readonly int _maxCommittedHistoryEntries;
    private readonly Dictionary<long, ActiveTxRecord> _activeTxs = new();
    private readonly Dictionary<long, OptimisticTxSnapshot> _finalizedTxs = new();
    private readonly Queue<long> _finalizedOrder = new();
    private readonly List<OccTransactionFootprint> _committedHistory = new();
    private readonly Dictionary<OccTargetId, CommittedVersionEntry> _committedVersions = new(OccTargetIdComparer.Instance);
    private readonly Dictionary<string, long> _tableGenerations = new(StringComparer.OrdinalIgnoreCase);

    private long _nextTxId = 1;
    private long _currentCommitTimestamp;
    private long _totalStarted;
    private long _totalCommitted;
    private long _totalAbortedByConflict;
    private long _totalAbortedExplicitly;
    private long _totalForwardPoisoned;
    private long _totalPrunedHistoryEntries;

    public OptimisticValidationCoordinator(
        OptimisticValidationMode mode = OptimisticValidationMode.Backward,
        ForwardConflictResolution forwardResolution = ForwardConflictResolution.PoisonActiveReaders,
        WriteSetConflictChecker? conflictChecker = null,
        long initialCommitTimestamp = 0,
        int maxCommittedHistoryEntries = 10_000)
    {
        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), $"Unknown validation mode: {mode}.");
        }
        if (!Enum.IsDefined(forwardResolution))
        {
            throw new ArgumentOutOfRangeException(
                nameof(forwardResolution),
                $"Unknown forward conflict resolution: {forwardResolution}.");
        }
        if (initialCommitTimestamp < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(initialCommitTimestamp),
                "Initial commit timestamp cannot be negative.");
        }
        if (maxCommittedHistoryEntries < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxCommittedHistoryEntries),
                "Maximum committed history entries must be >= 1.");
        }

        _mode = mode;
        _forwardResolution = forwardResolution;
        _conflictChecker = conflictChecker ?? new WriteSetConflictChecker();
        _currentCommitTimestamp = initialCommitTimestamp;
        _maxCommittedHistoryEntries = maxCommittedHistoryEntries;
    }

    public OptimisticValidationMode Mode => _mode;
    public ForwardConflictResolution ForwardResolution => _forwardResolution;

    public void SeedCommittedVersion(OccTargetId target, long version, string? valueTag = null, bool isDeleted = false)
    {
        OccTargetId normalized = WriteSetConflictChecker.NormalizeTarget(target);
        if (version < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(version), "Seed version cannot be negative.");
        }

        lock (_sync)
        {
            if (_activeTxs.Count > 0 && version > _currentCommitTimestamp)
            {
                throw new InvalidOperationException(
                    "Cannot advance commit timestamp via seeding while optimistic transactions are active.");
            }
            if (version > _currentCommitTimestamp)
            {
                _currentCommitTimestamp = version;
            }
            _committedVersions[normalized] = new CommittedVersionEntry(normalized, version, 0L, isDeleted, valueTag);
            _tableGenerations.TryGetValue(normalized.TableName, out long gen);
            _tableGenerations[normalized.TableName] = Math.Max(gen, version);
        }
    }

    public OptimisticTxSnapshot BeginTransaction(bool isReadOnly = false, string? workloadTag = null)
    {
        string normalizedTag = string.IsNullOrWhiteSpace(workloadTag) ? "default" : workloadTag.Trim();
        lock (_sync)
        {
            long txId = _nextTxId++;
            ActiveTxRecord record = new(txId, _currentCommitTimestamp, isReadOnly, normalizedTag);
            _activeTxs[txId] = record;
            _totalStarted += 1;
            return record.ToSnapshot();
        }
    }

    public long RecordRead(long txId, OccTargetId target, ulong columnMask = ulong.MaxValue)
    {
        OccTargetId normalized = WriteSetConflictChecker.NormalizeTarget(target);
        if (columnMask == 0UL)
        {
            throw new ArgumentOutOfRangeException(nameof(columnMask), "Column mask cannot be zero.");
        }

        lock (_sync)
        {
            ActiveTxRecord tx = GetActiveOrThrow(txId);
            long committedVersion = _committedVersions.TryGetValue(normalized, out CommittedVersionEntry? entry)
                ? entry.Version
                : 0L;

            if (tx.Reads.TryGetValue(normalized, out OccReadEntry? existing))
            {
                ulong mergedMask = existing.ColumnMask | columnMask;
                tx.Reads[normalized] = existing with { ColumnMask = mergedMask };
                if (committedVersion != existing.ObservedVersion && tx.State == OptimisticTxState.Active)
                {
                    tx.PoisonConflicts.Add(new OccConflictDetail(
                        OccConflictKind.SnapshotDrift,
                        normalized,
                        entry?.WriterTransactionId ?? 0L,
                        existing.ObservedVersion,
                        committedVersion,
                        mergedMask,
                        $"Non-repeatable read drift on {normalized}: observed v{existing.ObservedVersion}, committed v{committedVersion}."));
                }
                return existing.ObservedVersion;
            }

            tx.Reads[normalized] = new OccReadEntry(normalized, committedVersion, columnMask);
            return committedVersion;
        }
    }

    public long RecordRangeRead(
        long txId,
        string tableName,
        long? minRowKey,
        long? maxRowKey,
        ulong columnMask = ulong.MaxValue)
    {
        if (string.IsNullOrWhiteSpace(tableName))
        {
            throw new ArgumentException("Table name cannot be empty.", nameof(tableName));
        }

        string trimmedTable = tableName.Trim();
        lock (_sync)
        {
            ActiveTxRecord tx = GetActiveOrThrow(txId);
            _tableGenerations.TryGetValue(trimmedTable, out long currentGen);
            OccRangePredicate predicate = new(trimmedTable, minRowKey, maxRowKey, currentGen, columnMask);
            tx.RangeReads.Add(predicate);
            return currentGen;
        }
    }

    public void RecordWrite(
        long txId,
        OccTargetId target,
        ulong columnMask = ulong.MaxValue,
        string? valueTag = null,
        long? expectedBaseVersion = null)
    {
        RecordMutation(txId, target, columnMask, isDelete: false, valueTag, expectedBaseVersion);
    }

    public void RecordDelete(long txId, OccTargetId target, long? expectedBaseVersion = null)
    {
        RecordMutation(txId, target, ulong.MaxValue, isDelete: true, valueTag: null, expectedBaseVersion);
    }

    public OptimisticValidationResult ValidateOnly(long txId)
    {
        lock (_sync)
        {
            ActiveTxRecord tx = GetActiveOrThrow(txId);
            List<OccConflictDetail> conflicts = EvaluateValidationConflicts(tx, out Dictionary<long, List<OccConflictDetail>> toPoison);
            return new OptimisticValidationResult(
                txId,
                conflicts.Count == 0,
                Committed: false,
                tx.StartTimestamp,
                CommitTimestamp: null,
                _mode,
                conflicts,
                toPoison.Keys.OrderBy(static id => id).ToArray());
        }
    }

    public OptimisticValidationResult ValidateAndCommit(long txId)
    {
        lock (_sync)
        {
            ActiveTxRecord tx = GetActiveOrThrow(txId);
            List<OccConflictDetail> conflicts = EvaluateValidationConflicts(tx, out Dictionary<long, List<OccConflictDetail>> toPoison);

            if (conflicts.Count > 0)
            {
                tx.State = OptimisticTxState.Aborted;
                _activeTxs.Remove(txId);
                RecordFinalizedSnapshot(tx.ToSnapshot());
                _totalAbortedByConflict += 1;

                return new OptimisticValidationResult(
                    txId,
                    IsValid: false,
                    Committed: false,
                    tx.StartTimestamp,
                    CommitTimestamp: null,
                    _mode,
                    conflicts,
                    Array.Empty<long>());
            }

            long commitTs = tx.Writes.Count > 0 ? ++_currentCommitTimestamp : _currentCommitTimestamp;
            tx.CommitTimestamp = commitTs;
            tx.State = OptimisticTxState.Committed;

            if (tx.Writes.Count > 0)
            {
                ApplyWritesToCommittedState(tx, commitTs);
                _committedHistory.Add(tx.ToFootprint(commitTs));
                EnforceHistoryBounds();
            }

            List<long> poisonedIds = new();
            if (toPoison.Count > 0)
            {
                foreach (KeyValuePair<long, List<OccConflictDetail>> entry in toPoison.OrderBy(static kv => kv.Key))
                {
                    long victimId = entry.Key;
                    if (_activeTxs.TryGetValue(victimId, out ActiveTxRecord? victim) && victim.State == OptimisticTxState.Active)
                    {
                        victim.State = OptimisticTxState.Poisoned;
                        victim.PoisonReason = $"Invalidated by forward validation commit of T{txId} at ts {commitTs}.";
                        foreach (OccConflictDetail detail in entry.Value)
                        {
                            victim.PoisonConflicts.Add(detail with
                            {
                                ConflictingTransactionId = txId,
                                ConflictingVersion = commitTs
                            });
                        }
                        _totalForwardPoisoned += 1;
                        poisonedIds.Add(victimId);
                    }
                }
            }

            _activeTxs.Remove(txId);
            RecordFinalizedSnapshot(tx.ToSnapshot());
            _totalCommitted += 1;

            return new OptimisticValidationResult(
                txId,
                IsValid: true,
                Committed: true,
                tx.StartTimestamp,
                commitTs,
                _mode,
                Array.Empty<OccConflictDetail>(),
                poisonedIds);
        }
    }

    public OptimisticValidationResult ValidateAndCommitOrThrow(long txId)
    {
        OptimisticValidationResult result = ValidateAndCommit(txId);
        if (!result.Committed)
        {
            string summary = string.Join("; ", result.Conflicts.Select(static c => c.Description));
            throw new StrataStorageException(
                "ST4101",
                $"Optimistic validation failed for transaction T{txId}: {summary}");
        }
        return result;
    }

    public void AbortTransaction(long txId)
    {
        lock (_sync)
        {
            ActiveTxRecord tx = GetActiveOrThrow(txId);
            tx.State = OptimisticTxState.Aborted;
            _activeTxs.Remove(txId);
            RecordFinalizedSnapshot(tx.ToSnapshot());
            _totalAbortedExplicitly += 1;
        }
    }

    public int PruneCommittedHistory()
    {
        lock (_sync)
        {
            if (_committedHistory.Count == 0)
            {
                return 0;
            }

            long safeHorizon = _activeTxs.Count == 0
                ? long.MaxValue
                : _activeTxs.Values.Min(static tx => tx.StartTimestamp);

            int removeCount = 0;
            while (removeCount < _committedHistory.Count)
            {
                long commitTs = _committedHistory[removeCount].CommitTimestamp ?? 0L;
                if (commitTs <= safeHorizon)
                {
                    removeCount += 1;
                }
                else
                {
                    break;
                }
            }

            if (removeCount > 0)
            {
                _committedHistory.RemoveRange(0, removeCount);
                _totalPrunedHistoryEntries += removeCount;
            }
            return removeCount;
        }
    }

    public bool TryGetBufferedWrite(long txId, OccTargetId target, [NotNullWhen(true)] out OccWriteEntry? write)
    {
        OccTargetId normalized = WriteSetConflictChecker.NormalizeTarget(target);
        lock (_sync)
        {
            ActiveTxRecord tx = GetActiveOrThrow(txId);
            return tx.Writes.TryGetValue(normalized, out write);
        }
    }

    public bool TryGetCommittedVersion(OccTargetId target, [NotNullWhen(true)] out CommittedVersionEntry? entry)
    {
        OccTargetId normalized = WriteSetConflictChecker.NormalizeTarget(target);
        lock (_sync)
        {
            return _committedVersions.TryGetValue(normalized, out entry);
        }
    }

    public bool TryGetTransactionSnapshot(long txId, [NotNullWhen(true)] out OptimisticTxSnapshot? snapshot)
    {
        lock (_sync)
        {
            if (_activeTxs.TryGetValue(txId, out ActiveTxRecord? active))
            {
                snapshot = active.ToSnapshot();
                return true;
            }
            return _finalizedTxs.TryGetValue(txId, out snapshot);
        }
    }

    public CoordinatorMetricsSnapshot GetMetrics()
    {
        lock (_sync)
        {
            return new CoordinatorMetricsSnapshot(
                _currentCommitTimestamp,
                _activeTxs.Count,
                _committedHistory.Count,
                _committedVersions.Count,
                _totalStarted,
                _totalCommitted,
                _totalAbortedByConflict,
                _totalAbortedExplicitly,
                _totalForwardPoisoned,
                _totalPrunedHistoryEntries);
        }
    }

    private void RecordMutation(
        long txId,
        OccTargetId target,
        ulong columnMask,
        bool isDelete,
        string? valueTag,
        long? expectedBaseVersion)
    {
        OccTargetId normalized = WriteSetConflictChecker.NormalizeTarget(target);
        if (columnMask == 0UL)
        {
            throw new ArgumentOutOfRangeException(nameof(columnMask), "Column mask cannot be zero.");
        }
        if (expectedBaseVersion.HasValue && expectedBaseVersion.Value < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(expectedBaseVersion), "Expected base version cannot be negative.");
        }

        lock (_sync)
        {
            ActiveTxRecord tx = GetActiveOrThrow(txId);
            if (tx.IsReadOnly)
            {
                throw new StrataStorageException(
                    "ST4102",
                    $"Read-only optimistic transaction T{txId} cannot record write on {normalized}.");
            }

            if (tx.Writes.TryGetValue(normalized, out OccWriteEntry? existing))
            {
                tx.Writes[normalized] = new OccWriteEntry(
                    normalized,
                    existing.ColumnMask | columnMask,
                    isDelete,
                    existing.ExpectedBaseVersion ?? expectedBaseVersion);
            }
            else
            {
                tx.Writes[normalized] = new OccWriteEntry(normalized, columnMask, isDelete, expectedBaseVersion);
            }
            tx.WriteValueTags[normalized] = isDelete ? null : valueTag;
        }
    }

    private List<OccConflictDetail> EvaluateValidationConflicts(
        ActiveTxRecord tx,
        out Dictionary<long, List<OccConflictDetail>> activeToPoison)
    {
        activeToPoison = new Dictionary<long, List<OccConflictDetail>>();
        List<OccConflictDetail> conflicts = new();

        if (tx.State == OptimisticTxState.Poisoned)
        {
            conflicts.AddRange(tx.PoisonConflicts);
            return conflicts;
        }
        if (tx.PoisonConflicts.Count > 0)
        {
            conflicts.AddRange(tx.PoisonConflicts);
        }

        foreach (OccReadEntry read in tx.Reads.Values)
        {
            long currentVersion = _committedVersions.TryGetValue(read.Target, out CommittedVersionEntry? committed)
                ? committed.Version
                : 0L;
            if (currentVersion != read.ObservedVersion)
            {
                conflicts.Add(new OccConflictDetail(
                    OccConflictKind.ReadWrite,
                    read.Target,
                    committed?.WriterTransactionId ?? 0L,
                    read.ObservedVersion,
                    currentVersion,
                    read.ColumnMask,
                    $"Version mismatch on {read.Target}: T{tx.TransactionId} read v{read.ObservedVersion}, committed is v{currentVersion}."));
            }
        }

        OccTransactionFootprint candidateFootprint = tx.ToFootprint();
        if (_mode == OptimisticValidationMode.Backward || _mode == OptimisticValidationMode.Hybrid)
        {
            OccConflictCheckReport backwardReport = _conflictChecker.CheckBackwardValidation(
                candidateFootprint,
                _committedHistory,
                checkWriteWriteConflicts: true);
            MergeUniqueConflicts(conflicts, backwardReport.Conflicts);
        }
        else if (tx.Writes.Count > 0)
        {
            OccConflictCheckReport wwReport = _conflictChecker.CheckBackwardValidation(
                new OccTransactionFootprint(
                    tx.TransactionId,
                    tx.StartTimestamp,
                    null,
                    Array.Empty<OccReadEntry>(),
                    candidateFootprint.WriteSet,
                    Array.Empty<OccRangePredicate>()),
                _committedHistory,
                checkWriteWriteConflicts: true);
            MergeUniqueConflicts(conflicts, wwReport.Conflicts);
        }

        if ((_mode == OptimisticValidationMode.Forward || _mode == OptimisticValidationMode.Hybrid) && tx.Writes.Count > 0)
        {
            List<OccTransactionFootprint> activeFootprints = _activeTxs.Values
                .Where(other => other.TransactionId != tx.TransactionId && other.State == OptimisticTxState.Active)
                .Select(static other => other.ToFootprint())
                .ToList();

            OccConflictCheckReport forwardReport = _conflictChecker.CheckForwardValidation(
                candidateFootprint,
                activeFootprints);

            if (forwardReport.HasConflicts)
            {
                if (_forwardResolution == ForwardConflictResolution.AbortCommittingWriter)
                {
                    MergeUniqueConflicts(conflicts, forwardReport.Conflicts);
                }
                else
                {
                    foreach (OccConflictDetail detail in forwardReport.Conflicts)
                    {
                        if (!activeToPoison.TryGetValue(detail.ConflictingTransactionId, out List<OccConflictDetail>? list))
                        {
                            list = new List<OccConflictDetail>();
                            activeToPoison[detail.ConflictingTransactionId] = list;
                        }
                        list.Add(detail);
                    }
                }
            }
        }

        return conflicts;
    }

    private void ApplyWritesToCommittedState(ActiveTxRecord tx, long commitTs)
    {
        foreach (OccWriteEntry write in tx.Writes.Values)
        {
            tx.WriteValueTags.TryGetValue(write.Target, out string? tag);
            _committedVersions[write.Target] = new CommittedVersionEntry(
                write.Target,
                commitTs,
                tx.TransactionId,
                write.IsDelete,
                tag);
            _tableGenerations.TryGetValue(write.Target.TableName, out long gen);
            _tableGenerations[write.Target.TableName] = Math.Max(gen + 1, commitTs);
        }
    }

    private ActiveTxRecord GetActiveOrThrow(long txId)
    {
        if (txId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(txId), "TransactionId must be positive.");
        }
        if (_activeTxs.TryGetValue(txId, out ActiveTxRecord? tx))
        {
            return tx;
        }
        if (_finalizedTxs.TryGetValue(txId, out OptimisticTxSnapshot? finalized))
        {
            throw new StrataStorageException(
                "ST4105",
                $"Transaction T{txId} is already {finalized.State} and is no longer active.");
        }
        throw new StrataStorageException("ST4103", $"Unknown optimistic transaction T{txId}.");
    }

    private void RecordFinalizedSnapshot(OptimisticTxSnapshot snapshot)
    {
        _finalizedTxs[snapshot.TransactionId] = snapshot;
        _finalizedOrder.Enqueue(snapshot.TransactionId);
        while (_finalizedOrder.Count > _maxCommittedHistoryEntries)
        {
            long oldest = _finalizedOrder.Dequeue();
            _finalizedTxs.Remove(oldest);
        }
    }

    private void EnforceHistoryBounds()
    {
        int excess = _committedHistory.Count - _maxCommittedHistoryEntries;
        if (excess > 0)
        {
            _committedHistory.RemoveRange(0, excess);
            _totalPrunedHistoryEntries += excess;
        }
    }

    private static void MergeUniqueConflicts(List<OccConflictDetail> target, IReadOnlyList<OccConflictDetail> incoming)
    {
        foreach (OccConflictDetail item in incoming)
        {
            bool exists = target.Any(existing =>
                existing.Kind == item.Kind
                && OccTargetIdComparer.Instance.Equals(existing.Resource, item.Resource)
                && existing.ConflictingTransactionId == item.ConflictingTransactionId);
            if (!exists)
            {
                target.Add(item);
            }
        }
    }
}
