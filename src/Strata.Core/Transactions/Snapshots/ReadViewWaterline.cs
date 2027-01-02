using System;
using System.Collections.Generic;

namespace Strata.Core.Transactions.Snapshots;

public enum ReadViewVisibility
{
    BootstrapVisible,
    OwnWriteVisible,
    CommittedBeforeSnapshot,
    UncommittedAtSnapshot,
    StartedAfterSnapshot
}

public sealed class ReadViewWaterline : IEquatable<ReadViewWaterline>
{
    public long CreatorTxId { get; }

    public long LowLimitTxId { get; }

    public long HighLimitTxId { get; }

    public long SnapshotSequence { get; }

    public ActiveTxSnapshotArray ActiveTransactions { get; }

    public ReadViewWaterline(
        long creatorTxId,
        long highLimitTxId,
        ActiveTxSnapshotArray activeTransactions,
        long snapshotSequence = 0)
    {
        ArgumentNullException.ThrowIfNull(activeTransactions);

        if (creatorTxId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(creatorTxId), creatorTxId, "Creator transaction ID cannot be negative.");
        }

        if (highLimitTxId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(highLimitTxId), highLimitTxId, "High limit transaction ID must be strictly positive.");
        }

        if (snapshotSequence < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(snapshotSequence), snapshotSequence, "Snapshot sequence cannot be negative.");
        }

        if (creatorTxId >= highLimitTxId)
        {
            throw new ArgumentException("Creator transaction ID must be strictly less than high limit transaction ID.", nameof(creatorTxId));
        }

        if (!activeTransactions.IsEmpty && activeTransactions.MaxTxId >= highLimitTxId)
        {
            throw new ArgumentException("Active transactions cannot contain IDs at or above the high limit transaction ID.", nameof(activeTransactions));
        }

        if (creatorTxId > 0 && activeTransactions.Contains(creatorTxId))
        {
            throw new ArgumentException("Active transaction set must exclude the creator transaction ID.", nameof(activeTransactions));
        }

        CreatorTxId = creatorTxId;
        HighLimitTxId = highLimitTxId;
        ActiveTransactions = activeTransactions;
        SnapshotSequence = snapshotSequence;
        LowLimitTxId = activeTransactions.IsEmpty ? highLimitTxId : activeTransactions.MinTxId;
    }

    public static ReadViewWaterline CreateNormalized(
        long creatorTxId,
        long highLimitTxId,
        IEnumerable<long> rawActiveTransactionIds,
        long snapshotSequence = 0)
    {
        ArgumentNullException.ThrowIfNull(rawActiveTransactionIds);

        var filtered = new List<long>();
        foreach (long txId in rawActiveTransactionIds)
        {
            if (txId <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(rawActiveTransactionIds), txId, "Active transaction IDs must be strictly positive.");
            }

            if (txId == creatorTxId || txId >= highLimitTxId)
            {
                continue;
            }

            filtered.Add(txId);
        }

        var array = filtered.Count == 0 ? ActiveTxSnapshotArray.Empty : new ActiveTxSnapshotArray(filtered);
        return new ReadViewWaterline(creatorTxId, highLimitTxId, array, snapshotSequence);
    }

    public bool IsVisible(long writerTxId)
    {
        ReadViewVisibility classification = ClassifyVisibility(writerTxId);
        return classification is ReadViewVisibility.BootstrapVisible
            or ReadViewVisibility.OwnWriteVisible
            or ReadViewVisibility.CommittedBeforeSnapshot;
    }

    public ReadViewVisibility ClassifyVisibility(long writerTxId)
    {
        if (writerTxId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(writerTxId), writerTxId, "Writer transaction ID cannot be negative.");
        }

        if (writerTxId == 0)
        {
            return ReadViewVisibility.BootstrapVisible;
        }

        if (CreatorTxId > 0 && writerTxId == CreatorTxId)
        {
            return ReadViewVisibility.OwnWriteVisible;
        }

        if (writerTxId < LowLimitTxId)
        {
            return ReadViewVisibility.CommittedBeforeSnapshot;
        }

        if (writerTxId >= HighLimitTxId)
        {
            return ReadViewVisibility.StartedAfterSnapshot;
        }

        return ActiveTransactions.Contains(writerTxId)
            ? ReadViewVisibility.UncommittedAtSnapshot
            : ReadViewVisibility.CommittedBeforeSnapshot;
    }

    public bool CanPurgeVersion(long deletedByTxId)
    {
        if (deletedByTxId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(deletedByTxId), deletedByTxId, "Deleted-by transaction ID cannot be negative.");
        }

        return deletedByTxId > 0 && deletedByTxId < LowLimitTxId;
    }

    public bool IsStricterThan(ReadViewWaterline other)
    {
        ArgumentNullException.ThrowIfNull(other);

        if (LowLimitTxId != other.LowLimitTxId)
        {
            return LowLimitTxId < other.LowLimitTxId;
        }

        if (HighLimitTxId != other.HighLimitTxId)
        {
            return HighLimitTxId < other.HighLimitTxId;
        }

        return ActiveTransactions.Count > other.ActiveTransactions.Count;
    }

    public ReadViewWaterline WithAdvancedHighLimit(long newHighLimitTxId, long newSnapshotSequence)
    {
        if (newHighLimitTxId < HighLimitTxId)
        {
            throw new ArgumentOutOfRangeException(
                nameof(newHighLimitTxId),
                newHighLimitTxId,
                "Cannot regress high limit transaction ID backwards.");
        }

        if (newSnapshotSequence < SnapshotSequence)
        {
            throw new ArgumentOutOfRangeException(
                nameof(newSnapshotSequence),
                newSnapshotSequence,
                "Cannot regress snapshot sequence backwards.");
        }

        return new ReadViewWaterline(CreatorTxId, newHighLimitTxId, ActiveTransactions, newSnapshotSequence);
    }

    public int EstimateConcurrentWriterCount(long rangeStartInclusive, long rangeEndExclusive)
    {
        if (rangeEndExclusive <= rangeStartInclusive)
        {
            return 0;
        }

        int belowStart = ActiveTransactions.CountBelow(rangeStartInclusive);
        int belowEnd = ActiveTransactions.CountBelow(rangeEndExclusive);
        return Math.Max(0, belowEnd - belowStart);
    }

    public bool Equals(ReadViewWaterline? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null)
        {
            return false;
        }

        return CreatorTxId == other.CreatorTxId
            && LowLimitTxId == other.LowLimitTxId
            && HighLimitTxId == other.HighLimitTxId
            && SnapshotSequence == other.SnapshotSequence
            && ActiveTransactions.Equals(other.ActiveTransactions);
    }

    public override bool Equals(object? obj)
    {
        return obj is ReadViewWaterline other && Equals(other);
    }

    public override int GetHashCode()
    {
        return HashCode.Combine(CreatorTxId, LowLimitTxId, HighLimitTxId, SnapshotSequence, ActiveTransactions);
    }

    public override string ToString()
    {
        return $"ReadView(seq={SnapshotSequence}, creator={CreatorTxId}, low={LowLimitTxId}, high={HighLimitTxId}, active={ActiveTransactions.Count})";
    }
}
