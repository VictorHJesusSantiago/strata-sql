using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Strata.Core.Transactions.Optimistic;

public enum OccConflictKind : byte
{
    ReadWrite = 1,
    WriteWrite = 2,
    PhantomRange = 3,
    TableLevelConflict = 4,
    SnapshotDrift = 5
}

public readonly record struct OccTargetId(string TableName, long? RowKey = null)
{
    public bool IsTableWide => !RowKey.HasValue;

    public static OccTargetId ForRow(string tableName, long rowKey)
    {
        if (string.IsNullOrWhiteSpace(tableName))
        {
            throw new ArgumentException("Table name cannot be empty.", nameof(tableName));
        }
        return new OccTargetId(tableName.Trim(), rowKey);
    }

    public static OccTargetId ForTable(string tableName)
    {
        if (string.IsNullOrWhiteSpace(tableName))
        {
            throw new ArgumentException("Table name cannot be empty.", nameof(tableName));
        }
        return new OccTargetId(tableName.Trim(), null);
    }

    public override string ToString() => RowKey.HasValue ? $"{TableName}#{RowKey.Value}" : TableName;
}

public sealed class OccTargetIdComparer : IEqualityComparer<OccTargetId>
{
    public static OccTargetIdComparer Instance { get; } = new();

    private OccTargetIdComparer()
    {
    }

    public bool Equals(OccTargetId x, OccTargetId y)
    {
        return x.RowKey == y.RowKey
            && string.Equals(x.TableName, y.TableName, StringComparison.OrdinalIgnoreCase);
    }

    public int GetHashCode(OccTargetId obj)
    {
        string name = obj.TableName ?? string.Empty;
        return HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(name), obj.RowKey);
    }
}

public sealed record OccReadEntry(
    OccTargetId Target,
    long ObservedVersion,
    ulong ColumnMask = ulong.MaxValue);

public sealed record OccWriteEntry(
    OccTargetId Target,
    ulong ColumnMask = ulong.MaxValue,
    bool IsDelete = false,
    long? ExpectedBaseVersion = null);

public sealed record OccRangePredicate
{
    public OccRangePredicate(
        string tableName,
        long? minRowKey,
        long? maxRowKey,
        long observedGeneration,
        ulong columnMask = ulong.MaxValue)
    {
        if (string.IsNullOrWhiteSpace(tableName))
        {
            throw new ArgumentException("Table name cannot be empty.", nameof(tableName));
        }
        if (minRowKey.HasValue && maxRowKey.HasValue && minRowKey.Value > maxRowKey.Value)
        {
            throw new ArgumentOutOfRangeException(
                nameof(minRowKey),
                $"Minimum row key ({minRowKey.Value}) cannot exceed maximum row key ({maxRowKey.Value}).");
        }
        if (observedGeneration < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(observedGeneration),
                "Observed generation cannot be negative.");
        }
        if (columnMask == 0UL)
        {
            throw new ArgumentOutOfRangeException(
                nameof(columnMask),
                "Column mask must include at least one column.");
        }

        TableName = tableName.Trim();
        MinRowKey = minRowKey;
        MaxRowKey = maxRowKey;
        ObservedGeneration = observedGeneration;
        ColumnMask = columnMask;
    }

    public string TableName { get; }
    public long? MinRowKey { get; }
    public long? MaxRowKey { get; }
    public long ObservedGeneration { get; }
    public ulong ColumnMask { get; }

    public bool MatchesWrite(OccTargetId writeTarget)
    {
        if (!string.Equals(TableName, writeTarget.TableName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (!writeTarget.RowKey.HasValue)
        {
            return true;
        }
        long key = writeTarget.RowKey.Value;
        if (MinRowKey.HasValue && key < MinRowKey.Value)
        {
            return false;
        }
        if (MaxRowKey.HasValue && key > MaxRowKey.Value)
        {
            return false;
        }
        return true;
    }
}

public sealed record OccTransactionFootprint(
    long TransactionId,
    long StartTimestamp,
    long? CommitTimestamp,
    IReadOnlyList<OccReadEntry> ReadSet,
    IReadOnlyList<OccWriteEntry> WriteSet,
    IReadOnlyList<OccRangePredicate> RangeReads);

public sealed record OccConflictDetail(
    OccConflictKind Kind,
    OccTargetId Resource,
    long ConflictingTransactionId,
    long? ObservedVersion,
    long? ConflictingVersion,
    ulong OverlappingColumns,
    string Description);

public sealed record OccConflictCheckReport(
    long CandidateTransactionId,
    bool HasConflicts,
    int FastPathSignatureSkips,
    int ExactComparisons,
    IReadOnlyList<OccConflictDetail> Conflicts);

public sealed record OccBatchResolutionResult(
    IReadOnlyList<long> CommittedOrder,
    IReadOnlyList<long> AbortedTransactions,
    IReadOnlyDictionary<long, IReadOnlyList<OccConflictDetail>> ConflictsByTransaction);

public sealed record ConflictCheckerStats(
    long TotalChecks,
    long TotalSignatureFastSkips,
    long TotalExactChecks,
    long TotalReadWriteConflicts,
    long TotalWriteWriteConflicts,
    long TotalPhantomConflicts);

/// <summary>
/// Multi-granularity read-set, write-set, column-mask, and range-predicate conflict detector
/// with 64-bit Bloom signature fast-path filtering and batch conflict-matrix resolution.
/// </summary>
public sealed class WriteSetConflictChecker
{
    private readonly record struct FootprintSignature(
        ulong ReadBits,
        ulong WriteBits,
        bool HasTableWideReadOrRange,
        bool HasTableWideWrite);

    private readonly object _sync = new();
    private readonly bool _enableColumnMaskGranularity;
    private readonly bool _enableSignatureFastPath;
    private readonly bool _treatBlindWriteOverlapAsConflict;

    private long _totalChecks;
    private long _totalSignatureFastSkips;
    private long _totalExactChecks;
    private long _totalReadWriteConflicts;
    private long _totalWriteWriteConflicts;
    private long _totalPhantomConflicts;

    public WriteSetConflictChecker(
        bool enableColumnMaskGranularity = true,
        bool enableSignatureFastPath = true,
        bool treatBlindWriteOverlapAsConflict = true)
    {
        _enableColumnMaskGranularity = enableColumnMaskGranularity;
        _enableSignatureFastPath = enableSignatureFastPath;
        _treatBlindWriteOverlapAsConflict = treatBlindWriteOverlapAsConflict;
    }

    public bool EnableColumnMaskGranularity => _enableColumnMaskGranularity;
    public bool EnableSignatureFastPath => _enableSignatureFastPath;
    public bool TreatBlindWriteOverlapAsConflict => _treatBlindWriteOverlapAsConflict;

    public static ulong BuildColumnMask(params int[] columnOrdinals)
    {
        ArgumentNullException.ThrowIfNull(columnOrdinals);
        if (columnOrdinals.Length == 0)
        {
            throw new ArgumentException("At least one column ordinal is required.", nameof(columnOrdinals));
        }

        ulong mask = 0UL;
        foreach (int ordinal in columnOrdinals)
        {
            if (ordinal < 0 || ordinal >= 64)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(columnOrdinals),
                    $"Column ordinal {ordinal} must be in [0..63].");
            }
            mask |= 1UL << ordinal;
        }
        return mask;
    }

    public static OccTargetId NormalizeTarget(OccTargetId target)
    {
        if (string.IsNullOrWhiteSpace(target.TableName))
        {
            throw new ArgumentException("Target table name cannot be empty.", nameof(target));
        }
        return new OccTargetId(target.TableName.Trim(), target.RowKey);
    }

    public OccConflictCheckReport CheckBackwardValidation(
        OccTransactionFootprint candidate,
        IEnumerable<OccTransactionFootprint> concurrentCommitted,
        bool checkWriteWriteConflicts = true)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(concurrentCommitted);
        ValidateFootprint(candidate);

        FootprintSignature candidateSig = ComputeSignature(candidate);
        List<OccConflictDetail> conflicts = new();
        int skips = 0;
        int exactChecks = 0;

        foreach (OccTransactionFootprint committed in concurrentCommitted)
        {
            ArgumentNullException.ThrowIfNull(committed);
            ValidateFootprint(committed);

            if (committed.TransactionId == candidate.TransactionId)
            {
                continue;
            }
            if (!committed.CommitTimestamp.HasValue || committed.CommitTimestamp.Value <= candidate.StartTimestamp)
            {
                continue;
            }
            if (committed.WriteSet.Count == 0)
            {
                continue;
            }

            FootprintSignature committedSig = ComputeSignature(committed);
            bool rwPossible = IsReadWriteOverlapPossible(candidateSig, committedSig);
            bool wwPossible = checkWriteWriteConflicts && IsWriteWriteOverlapPossible(candidateSig, committedSig);

            if (_enableSignatureFastPath && !rwPossible && !wwPossible)
            {
                skips += 1;
                continue;
            }

            exactChecks += 1;
            if (rwPossible)
            {
                DetectReadAgainstWrites(candidate, committed, conflicts);
                DetectRangePhantoms(candidate, committed, conflicts);
            }
            if (wwPossible)
            {
                DetectWriteAgainstWrites(candidate, committed, conflicts);
            }
        }

        RecordMetrics(skips, exactChecks, conflicts);
        return new OccConflictCheckReport(candidate.TransactionId, conflicts.Count > 0, skips, exactChecks, conflicts);
    }

    public OccConflictCheckReport CheckForwardValidation(
        OccTransactionFootprint committing,
        IEnumerable<OccTransactionFootprint> activeTransactions)
    {
        ArgumentNullException.ThrowIfNull(committing);
        ArgumentNullException.ThrowIfNull(activeTransactions);
        ValidateFootprint(committing);

        List<OccConflictDetail> conflicts = new();
        if (committing.WriteSet.Count == 0)
        {
            RecordMetrics(0, 0, conflicts);
            return new OccConflictCheckReport(committing.TransactionId, false, 0, 0, conflicts);
        }

        FootprintSignature writerSig = ComputeSignature(committing);
        int skips = 0;
        int exactChecks = 0;

        foreach (OccTransactionFootprint active in activeTransactions)
        {
            ArgumentNullException.ThrowIfNull(active);
            ValidateFootprint(active);

            if (active.TransactionId == committing.TransactionId)
            {
                continue;
            }

            FootprintSignature readerSig = ComputeSignature(active);
            if (_enableSignatureFastPath && !IsReadWriteOverlapPossible(readerSig, writerSig))
            {
                skips += 1;
                continue;
            }

            exactChecks += 1;
            DetectReadAgainstWrites(active, committing, conflicts, reportActiveAsConflicting: true);
            DetectRangePhantoms(active, committing, conflicts, reportActiveAsConflicting: true);
        }

        RecordMetrics(skips, exactChecks, conflicts);
        return new OccConflictCheckReport(committing.TransactionId, conflicts.Count > 0, skips, exactChecks, conflicts);
    }

    public IReadOnlyList<OccConflictDetail> CheckPairwise(
        OccTransactionFootprint first,
        OccTransactionFootprint second)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        ValidateFootprint(first);
        ValidateFootprint(second);

        if (first.TransactionId == second.TransactionId)
        {
            return Array.Empty<OccConflictDetail>();
        }

        List<OccConflictDetail> conflicts = new();
        DetectReadAgainstWrites(first, second, conflicts);
        DetectRangePhantoms(first, second, conflicts);
        DetectReadAgainstWrites(second, first, conflicts);
        DetectRangePhantoms(second, first, conflicts);
        DetectWriteAgainstWrites(first, second, conflicts);

        RecordMetrics(0, 1, conflicts);
        return conflicts;
    }

    public OccBatchResolutionResult ResolveCommitBatch(IReadOnlyList<OccTransactionFootprint> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        if (candidates.Count == 0)
        {
            return new OccBatchResolutionResult(
                Array.Empty<long>(),
                Array.Empty<long>(),
                new Dictionary<long, IReadOnlyList<OccConflictDetail>>());
        }

        HashSet<long> seenIds = new();
        foreach (OccTransactionFootprint c in candidates)
        {
            ArgumentNullException.ThrowIfNull(c);
            ValidateFootprint(c);
            if (!seenIds.Add(c.TransactionId))
            {
                throw new ArgumentException(
                    $"Duplicate transaction id {c.TransactionId} in commit batch.",
                    nameof(candidates));
            }
        }

        List<OccTransactionFootprint> ordered = candidates
            .OrderBy(static c => c.StartTimestamp)
            .ThenBy(static c => c.WriteSet.Count)
            .ThenBy(static c => c.TransactionId)
            .ToList();

        List<OccTransactionFootprint> accepted = new();
        List<long> committedOrder = new();
        List<long> aborted = new();
        Dictionary<long, IReadOnlyList<OccConflictDetail>> conflictsByTx = new();

        foreach (OccTransactionFootprint candidate in ordered)
        {
            List<OccConflictDetail> candidateConflicts = new();
            foreach (OccTransactionFootprint priorAccepted in accepted)
            {
                DetectReadAgainstWrites(candidate, priorAccepted, candidateConflicts);
                DetectRangePhantoms(candidate, priorAccepted, candidateConflicts);
                DetectWriteAgainstWrites(candidate, priorAccepted, candidateConflicts);
            }

            if (candidateConflicts.Count == 0)
            {
                long virtualCommitTs = candidate.CommitTimestamp ?? (candidate.StartTimestamp + accepted.Count + 1L);
                accepted.Add(candidate with { CommitTimestamp = virtualCommitTs });
                committedOrder.Add(candidate.TransactionId);
            }
            else
            {
                aborted.Add(candidate.TransactionId);
                conflictsByTx[candidate.TransactionId] = candidateConflicts;
                RecordMetrics(0, 1, candidateConflicts);
            }
        }

        return new OccBatchResolutionResult(committedOrder, aborted, conflictsByTx);
    }

    public ConflictCheckerStats GetStats()
    {
        lock (_sync)
        {
            return new ConflictCheckerStats(
                _totalChecks,
                _totalSignatureFastSkips,
                _totalExactChecks,
                _totalReadWriteConflicts,
                _totalWriteWriteConflicts,
                _totalPhantomConflicts);
        }
    }

    public void ResetStats()
    {
        lock (_sync)
        {
            _totalChecks = 0;
            _totalSignatureFastSkips = 0;
            _totalExactChecks = 0;
            _totalReadWriteConflicts = 0;
            _totalWriteWriteConflicts = 0;
            _totalPhantomConflicts = 0;
        }
    }

    private void DetectReadAgainstWrites(
        OccTransactionFootprint reader,
        OccTransactionFootprint writer,
        List<OccConflictDetail> conflicts,
        bool reportActiveAsConflicting = false)
    {
        long reportedTxId = reportActiveAsConflicting ? reader.TransactionId : writer.TransactionId;
        foreach (OccReadEntry read in reader.ReadSet)
        {
            foreach (OccWriteEntry write in writer.WriteSet)
            {
                if (!TargetsOverlap(read.Target, write.Target))
                {
                    continue;
                }
                ulong overlapCols = ResolveOverlappingColumns(read.ColumnMask, write.ColumnMask);
                if (overlapCols == 0UL)
                {
                    continue;
                }

                bool tableWide = read.Target.IsTableWide || write.Target.IsTableWide;
                OccConflictKind kind = tableWide ? OccConflictKind.TableLevelConflict : OccConflictKind.ReadWrite;
                string desc = reportActiveAsConflicting
                    ? $"Write by T{writer.TransactionId} invalidates active read of T{reader.TransactionId} on {read.Target}."
                    : $"Read by T{reader.TransactionId} on {read.Target} (v{read.ObservedVersion}) invalidated by commit of T{writer.TransactionId}.";

                conflicts.Add(new OccConflictDetail(
                    kind,
                    read.Target,
                    reportedTxId,
                    read.ObservedVersion,
                    writer.CommitTimestamp,
                    overlapCols,
                    desc));
            }
        }
    }

    private void DetectRangePhantoms(
        OccTransactionFootprint reader,
        OccTransactionFootprint writer,
        List<OccConflictDetail> conflicts,
        bool reportActiveAsConflicting = false)
    {
        if (reader.RangeReads.Count == 0 || writer.WriteSet.Count == 0)
        {
            return;
        }

        long reportedTxId = reportActiveAsConflicting ? reader.TransactionId : writer.TransactionId;
        foreach (OccRangePredicate range in reader.RangeReads)
        {
            foreach (OccWriteEntry write in writer.WriteSet)
            {
                if (!range.MatchesWrite(write.Target))
                {
                    continue;
                }
                ulong overlapCols = ResolveOverlappingColumns(range.ColumnMask, write.ColumnMask);
                if (overlapCols == 0UL)
                {
                    continue;
                }

                string desc =
                    $"Range scan [{range.MinRowKey?.ToString() ?? "-inf"}..{range.MaxRowKey?.ToString() ?? "+inf"}] on '{range.TableName}' conflicted with write {write.Target} by T{writer.TransactionId}.";
                conflicts.Add(new OccConflictDetail(
                    OccConflictKind.PhantomRange,
                    write.Target,
                    reportedTxId,
                    range.ObservedGeneration,
                    writer.CommitTimestamp,
                    overlapCols,
                    desc));
            }
        }
    }

    private void DetectWriteAgainstWrites(
        OccTransactionFootprint candidate,
        OccTransactionFootprint committed,
        List<OccConflictDetail> conflicts)
    {
        foreach (OccWriteEntry candWrite in candidate.WriteSet)
        {
            foreach (OccWriteEntry commWrite in committed.WriteSet)
            {
                if (!TargetsOverlap(candWrite.Target, commWrite.Target))
                {
                    continue;
                }
                ulong overlapCols = ResolveOverlappingColumns(candWrite.ColumnMask, commWrite.ColumnMask);
                if (overlapCols == 0UL)
                {
                    continue;
                }

                bool hasStaleBase = candWrite.ExpectedBaseVersion.HasValue
                    && committed.CommitTimestamp.HasValue
                    && committed.CommitTimestamp.Value > candWrite.ExpectedBaseVersion.Value;

                if (!_treatBlindWriteOverlapAsConflict && !hasStaleBase)
                {
                    continue;
                }

                bool tableWide = candWrite.Target.IsTableWide || commWrite.Target.IsTableWide;
                OccConflictKind kind = tableWide ? OccConflictKind.TableLevelConflict : OccConflictKind.WriteWrite;
                conflicts.Add(new OccConflictDetail(
                    kind,
                    candWrite.Target,
                    committed.TransactionId,
                    candWrite.ExpectedBaseVersion,
                    committed.CommitTimestamp,
                    overlapCols,
                    $"Write-write conflict on {candWrite.Target} between T{candidate.TransactionId} and committed T{committed.TransactionId}."));
            }
        }
    }

    private ulong ResolveOverlappingColumns(ulong maskA, ulong maskB)
    {
        if (!_enableColumnMaskGranularity)
        {
            return ulong.MaxValue;
        }
        return maskA & maskB;
    }

    private static bool TargetsOverlap(OccTargetId a, OccTargetId b)
    {
        if (!string.Equals(a.TableName, b.TableName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (!a.RowKey.HasValue || !b.RowKey.HasValue)
        {
            return true;
        }
        return a.RowKey.Value == b.RowKey.Value;
    }

    private static FootprintSignature ComputeSignature(OccTransactionFootprint footprint)
    {
        ulong readBits = 0UL;
        ulong writeBits = 0UL;
        bool hasTableRead = footprint.RangeReads.Count > 0;
        bool hasTableWrite = false;

        foreach (OccReadEntry read in footprint.ReadSet)
        {
            if (read.Target.IsTableWide)
            {
                hasTableRead = true;
            }
            else
            {
                readBits |= ComputePointTargetBits(read.Target);
            }
        }

        foreach (OccWriteEntry write in footprint.WriteSet)
        {
            if (write.Target.IsTableWide)
            {
                hasTableWrite = true;
            }
            else
            {
                writeBits |= ComputePointTargetBits(write.Target);
            }
        }

        return new FootprintSignature(readBits, writeBits, hasTableRead, hasTableWrite);
    }

    private static bool IsReadWriteOverlapPossible(FootprintSignature reader, FootprintSignature writer)
    {
        if (reader.HasTableWideReadOrRange || writer.HasTableWideWrite)
        {
            return true;
        }
        return BitOperations.PopCount(reader.ReadBits & writer.WriteBits) >= 2;
    }

    private static bool IsWriteWriteOverlapPossible(FootprintSignature first, FootprintSignature second)
    {
        if (first.HasTableWideWrite || second.HasTableWideWrite)
        {
            return true;
        }
        return BitOperations.PopCount(first.WriteBits & second.WriteBits) >= 2;
    }

    private static ulong ComputePointTargetBits(OccTargetId target)
    {
        uint fnv = 2166136261u;
        string normalized = target.TableName.Trim().ToUpperInvariant();
        for (int i = 0; i < normalized.Length; i++)
        {
            fnv ^= normalized[i];
            fnv *= 16777619u;
        }

        ulong row = unchecked((ulong)target.RowKey.GetValueOrDefault());
        ulong mixed = fnv ^ (row * 0x9E3779B97F4A7C15UL);
        mixed ^= mixed >> 30;
        mixed *= 0xBF58476D1CE4E5B9UL;
        mixed ^= mixed >> 27;
        mixed *= 0x94D049BB133111EBUL;
        mixed ^= mixed >> 31;

        int bit1 = (int)(mixed & 63UL);
        int bit2 = (int)((mixed >> 6) & 63UL);
        if (bit2 == bit1)
        {
            bit2 = (bit1 + 1) & 63;
        }
        return (1UL << bit1) | (1UL << bit2);
    }

    private static void ValidateFootprint(OccTransactionFootprint footprint)
    {
        if (footprint.TransactionId <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(footprint),
                $"TransactionId must be positive (received {footprint.TransactionId}).");
        }
        if (footprint.StartTimestamp < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(footprint),
                "StartTimestamp cannot be negative.");
        }
        if (footprint.CommitTimestamp.HasValue && footprint.CommitTimestamp.Value < footprint.StartTimestamp)
        {
            throw new ArgumentOutOfRangeException(
                nameof(footprint),
                "CommitTimestamp cannot precede StartTimestamp.");
        }
        ArgumentNullException.ThrowIfNull(footprint.ReadSet);
        ArgumentNullException.ThrowIfNull(footprint.WriteSet);
        ArgumentNullException.ThrowIfNull(footprint.RangeReads);

        foreach (OccReadEntry read in footprint.ReadSet)
        {
            ArgumentNullException.ThrowIfNull(read);
            _ = NormalizeTarget(read.Target);
            if (read.ObservedVersion < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(footprint), "ObservedVersion cannot be negative.");
            }
            if (read.ColumnMask == 0UL)
            {
                throw new ArgumentOutOfRangeException(nameof(footprint), "Read ColumnMask cannot be zero.");
            }
        }

        foreach (OccWriteEntry write in footprint.WriteSet)
        {
            ArgumentNullException.ThrowIfNull(write);
            _ = NormalizeTarget(write.Target);
            if (write.ColumnMask == 0UL)
            {
                throw new ArgumentOutOfRangeException(nameof(footprint), "Write ColumnMask cannot be zero.");
            }
            if (write.ExpectedBaseVersion.HasValue && write.ExpectedBaseVersion.Value < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(footprint), "ExpectedBaseVersion cannot be negative.");
            }
        }

        foreach (OccRangePredicate range in footprint.RangeReads)
        {
            ArgumentNullException.ThrowIfNull(range);
        }
    }

    private void RecordMetrics(int skips, int exactChecks, List<OccConflictDetail> conflicts)
    {
        lock (_sync)
        {
            _totalChecks += 1;
            _totalSignatureFastSkips += skips;
            _totalExactChecks += exactChecks;
            foreach (OccConflictDetail detail in conflicts)
            {
                switch (detail.Kind)
                {
                    case OccConflictKind.ReadWrite:
                    case OccConflictKind.TableLevelConflict:
                    case OccConflictKind.SnapshotDrift:
                        _totalReadWriteConflicts += 1;
                        break;
                    case OccConflictKind.WriteWrite:
                        _totalWriteWriteConflicts += 1;
                        break;
                    case OccConflictKind.PhantomRange:
                        _totalPhantomConflicts += 1;
                        break;
                }
            }
        }
    }
}
