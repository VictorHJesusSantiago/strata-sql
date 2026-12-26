using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Strata.Core.Storage;

namespace Strata.Core.Transactions.Locks;

public enum PredicateKeyKind : byte
{
    NegativeInfinity = 0,
    Int64 = 1,
    Text = 2,
    PositiveInfinity = 3
}

public readonly struct PredicateKey : IComparable<PredicateKey>, IEquatable<PredicateKey>
{
    private PredicateKey(PredicateKeyKind kind, long intValue, string? textValue)
    {
        Kind = kind;
        IntValue = intValue;
        TextValue = textValue;
    }

    public PredicateKeyKind Kind { get; }
    public long IntValue { get; }
    public string? TextValue { get; }
    public bool IsFinite => Kind is PredicateKeyKind.Int64 or PredicateKeyKind.Text;

    public static PredicateKey NegativeInfinity { get; } = new(PredicateKeyKind.NegativeInfinity, 0, null);
    public static PredicateKey PositiveInfinity { get; } = new(PredicateKeyKind.PositiveInfinity, 0, null);

    public static PredicateKey FromInt64(long value) => new(PredicateKeyKind.Int64, value, null);

    public static PredicateKey FromText(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new(PredicateKeyKind.Text, 0, value);
    }

    public int CompareTo(PredicateKey other)
    {
        if (Kind == other.Kind)
        {
            return Kind switch
            {
                PredicateKeyKind.NegativeInfinity => 0,
                PredicateKeyKind.PositiveInfinity => 0,
                PredicateKeyKind.Int64 => IntValue.CompareTo(other.IntValue),
                PredicateKeyKind.Text => StringComparer.Ordinal.Compare(TextValue, other.TextValue),
                _ => 0
            };
        }

        if (Kind == PredicateKeyKind.NegativeInfinity || other.Kind == PredicateKeyKind.PositiveInfinity)
        {
            return -1;
        }
        if (Kind == PredicateKeyKind.PositiveInfinity || other.Kind == PredicateKeyKind.NegativeInfinity)
        {
            return 1;
        }

        throw new StrataStorageException(
            "ST8111",
            $"Cannot compare incompatible predicate key kinds {Kind} and {other.Kind}.");
    }

    public bool Equals(PredicateKey other)
    {
        if (Kind != other.Kind)
        {
            return false;
        }
        return Kind switch
        {
            PredicateKeyKind.NegativeInfinity => true,
            PredicateKeyKind.PositiveInfinity => true,
            PredicateKeyKind.Int64 => IntValue == other.IntValue,
            PredicateKeyKind.Text => StringComparer.Ordinal.Equals(TextValue, other.TextValue),
            _ => false
        };
    }

    public override bool Equals(object? obj) => obj is PredicateKey other && Equals(other);

    public override int GetHashCode()
    {
        return Kind switch
        {
            PredicateKeyKind.Int64 => HashCode.Combine(Kind, IntValue),
            PredicateKeyKind.Text => HashCode.Combine(Kind, StringComparer.Ordinal.GetHashCode(TextValue ?? string.Empty)),
            _ => (int)Kind
        };
    }

    public static bool operator ==(PredicateKey left, PredicateKey right) => left.Equals(right);
    public static bool operator !=(PredicateKey left, PredicateKey right) => !left.Equals(right);
    public static bool operator <(PredicateKey left, PredicateKey right) => left.CompareTo(right) < 0;
    public static bool operator <=(PredicateKey left, PredicateKey right) => left.CompareTo(right) <= 0;
    public static bool operator >(PredicateKey left, PredicateKey right) => left.CompareTo(right) > 0;
    public static bool operator >=(PredicateKey left, PredicateKey right) => left.CompareTo(right) >= 0;

    public override string ToString()
    {
        return Kind switch
        {
            PredicateKeyKind.NegativeInfinity => "-inf",
            PredicateKeyKind.PositiveInfinity => "+inf",
            PredicateKeyKind.Int64 => IntValue.ToString(),
            PredicateKeyKind.Text => $"'{TextValue}'",
            _ => string.Empty
        };
    }
}

public enum RangeLockMode : byte
{
    RecordShared = 1,
    RecordExclusive = 2,
    GapShared = 3,
    GapExclusive = 4,
    NextKeyShared = 5,
    NextKeyExclusive = 6,
    InsertIntention = 7
}

public sealed record PredicateGapLockEntry(
    long LockId,
    long TransactionId,
    string IndexName,
    PredicateKey LowerBound,
    PredicateKey UpperBound,
    RangeLockMode Mode);

public sealed record PredicateLockConflict(
    long BlockingLockId,
    long BlockingTransactionId,
    RangeLockMode BlockingMode,
    PredicateKey LowerBound,
    PredicateKey UpperBound);

/// <summary>
/// Implements InnoDB/ARIES-KVL predicate range locking with Record, Gap, Next-Key, and
/// Insert-Intention locks, range-scan decomposition, and gap split/merge maintenance.
/// </summary>
public sealed class PredicateGapLockManager
{
    private readonly Dictionary<string, List<PredicateGapLockEntry>> _locksByIndex =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<long, PredicateGapLockEntry> _locksById = new();
    private long _nextLockId = 1;

    public int ActiveLockCount => _locksById.Count;

    public bool TryAcquireRecordLock(
        long txId,
        string indexName,
        PredicateKey key,
        bool exclusive,
        [NotNullWhen(true)] out PredicateGapLockEntry? acquired,
        [NotNullWhen(false)] out PredicateLockConflict? conflict)
    {
        ValidateTxId(txId);
        string normalizedIndex = NormalizeIndex(indexName);
        if (!key.IsFinite)
        {
            throw new StrataStorageException("ST8112", "Record locks require a finite index key.");
        }

        RangeLockMode mode = exclusive ? RangeLockMode.RecordExclusive : RangeLockMode.RecordShared;
        return TryAcquireInternal(txId, normalizedIndex, key, key, mode, out acquired, out conflict);
    }

    public bool TryAcquireGapLock(
        long txId,
        string indexName,
        PredicateKey lowerExclusive,
        PredicateKey upperExclusive,
        bool exclusive,
        [NotNullWhen(true)] out PredicateGapLockEntry? acquired,
        [NotNullWhen(false)] out PredicateLockConflict? conflict)
    {
        ValidateTxId(txId);
        string normalizedIndex = NormalizeIndex(indexName);
        ValidateStrictInterval(lowerExclusive, upperExclusive);

        RangeLockMode mode = exclusive ? RangeLockMode.GapExclusive : RangeLockMode.GapShared;
        return TryAcquireInternal(txId, normalizedIndex, lowerExclusive, upperExclusive, mode, out acquired, out conflict);
    }

    public bool TryAcquireNextKeyLock(
        long txId,
        string indexName,
        PredicateKey lowerExclusive,
        PredicateKey upperInclusive,
        bool exclusive,
        [NotNullWhen(true)] out PredicateGapLockEntry? acquired,
        [NotNullWhen(false)] out PredicateLockConflict? conflict)
    {
        ValidateTxId(txId);
        string normalizedIndex = NormalizeIndex(indexName);
        ValidateStrictInterval(lowerExclusive, upperInclusive);

        RangeLockMode mode = exclusive ? RangeLockMode.NextKeyExclusive : RangeLockMode.NextKeyShared;
        return TryAcquireInternal(txId, normalizedIndex, lowerExclusive, upperInclusive, mode, out acquired, out conflict);
    }

    public bool TryAcquireInsertIntention(
        long txId,
        string indexName,
        PredicateKey candidateKey,
        [NotNullWhen(true)] out PredicateGapLockEntry? acquired,
        [NotNullWhen(false)] out PredicateLockConflict? conflict)
    {
        ValidateTxId(txId);
        string normalizedIndex = NormalizeIndex(indexName);
        if (!candidateKey.IsFinite)
        {
            throw new StrataStorageException("ST8112", "Insert-intention locks require a finite candidate key.");
        }

        return TryAcquireInternal(
            txId,
            normalizedIndex,
            candidateKey,
            candidateKey,
            RangeLockMode.InsertIntention,
            out acquired,
            out conflict);
    }

    public bool TryAcquireRangeScan(
        long txId,
        string indexName,
        PredicateKey lowerBound,
        bool lowerInclusive,
        PredicateKey upperBound,
        bool upperInclusive,
        IReadOnlyList<PredicateKey> sortedExistingKeys,
        bool exclusive,
        out IReadOnlyList<PredicateGapLockEntry> acquired,
        [NotNullWhen(false)] out PredicateLockConflict? conflict)
    {
        ValidateTxId(txId);
        string normalizedIndex = NormalizeIndex(indexName);
        ArgumentNullException.ThrowIfNull(sortedExistingKeys);
        ValidateScanBounds(lowerBound, lowerInclusive, upperBound, upperInclusive);
        ValidateSortedFiniteKeys(sortedExistingKeys);

        List<(PredicateKey Low, PredicateKey High, RangeLockMode Mode)> plan = BuildRangeScanPlan(
            lowerBound,
            lowerInclusive,
            upperBound,
            upperInclusive,
            sortedExistingKeys,
            exclusive);

        List<PredicateGapLockEntry> newlyAdded = new();
        List<PredicateGapLockEntry> allSatisfied = new(plan.Count);

        foreach ((PredicateKey low, PredicateKey high, RangeLockMode mode) in plan)
        {
            bool existed = HasExactLock(txId, normalizedIndex, low, high, mode);
            if (!TryAcquireInternal(txId, normalizedIndex, low, high, mode, out PredicateGapLockEntry? entry, out conflict))
            {
                foreach (PredicateGapLockEntry added in newlyAdded)
                {
                    ReleaseLock(added.LockId);
                }
                acquired = Array.Empty<PredicateGapLockEntry>();
                return false;
            }

            if (!existed)
            {
                newlyAdded.Add(entry);
            }
            allSatisfied.Add(entry);
        }

        conflict = null;
        acquired = allSatisfied;
        return true;
    }

    public int SplitGapLocksOnInsert(string indexName, PredicateKey insertedKey)
    {
        string normalizedIndex = NormalizeIndex(indexName);
        if (!insertedKey.IsFinite)
        {
            throw new StrataStorageException("ST8112", "Inserted key must be finite to split gap locks.");
        }
        if (!_locksByIndex.TryGetValue(normalizedIndex, out List<PredicateGapLockEntry>? list) || list.Count == 0)
        {
            return 0;
        }

        int splitCount = 0;
        List<PredicateGapLockEntry> additions = new();
        for (int i = list.Count - 1; i >= 0; i--)
        {
            PredicateGapLockEntry entry = list[i];
            if (!IsGapBearingMode(entry.Mode))
            {
                continue;
            }
            if (entry.LowerBound < insertedKey && insertedKey < entry.UpperBound)
            {
                list.RemoveAt(i);
                _locksById.Remove(entry.LockId);

                RangeLockMode leftMode = IsExclusiveGapOrNextKey(entry.Mode)
                    ? RangeLockMode.GapExclusive
                    : RangeLockMode.GapShared;
                PredicateGapLockEntry leftHalf = AddEntryDirect(
                    entry.TransactionId,
                    normalizedIndex,
                    entry.LowerBound,
                    insertedKey,
                    leftMode);
                PredicateGapLockEntry rightHalf = AddEntryDirect(
                    entry.TransactionId,
                    normalizedIndex,
                    insertedKey,
                    entry.UpperBound,
                    entry.Mode);
                additions.Add(leftHalf);
                additions.Add(rightHalf);
                splitCount += 1;
            }
        }

        foreach (PredicateGapLockEntry added in additions)
        {
            list.Add(added);
        }
        return splitCount;
    }

    public int MergeGapLocksOnDelete(
        string indexName,
        PredicateKey deletedKey,
        PredicateKey leftNeighbor,
        PredicateKey rightNeighbor)
    {
        string normalizedIndex = NormalizeIndex(indexName);
        if (!deletedKey.IsFinite)
        {
            throw new StrataStorageException("ST8112", "Deleted key must be finite.");
        }
        if (!(leftNeighbor < deletedKey && deletedKey < rightNeighbor))
        {
            throw new StrataStorageException(
                "ST8113",
                $"Neighbors must strictly bracket deleted key {deletedKey}: got ({leftNeighbor}, {rightNeighbor}).");
        }
        if (!_locksByIndex.TryGetValue(normalizedIndex, out List<PredicateGapLockEntry>? list) || list.Count == 0)
        {
            return 0;
        }

        int rewritten = 0;
        for (int i = 0; i < list.Count; i++)
        {
            PredicateGapLockEntry entry = list[i];
            if (entry.UpperBound == deletedKey && entry.Mode is RangeLockMode.NextKeyShared or RangeLockMode.NextKeyExclusive or RangeLockMode.GapShared or RangeLockMode.GapExclusive)
            {
                RangeLockMode mergedMode = entry.Mode switch
                {
                    RangeLockMode.NextKeyExclusive => RangeLockMode.GapExclusive,
                    RangeLockMode.NextKeyShared => RangeLockMode.GapShared,
                    _ => entry.Mode
                };
                PredicateGapLockEntry updated = entry with { UpperBound = rightNeighbor, Mode = mergedMode };
                list[i] = updated;
                _locksById[updated.LockId] = updated;
                rewritten += 1;
            }
            else if (entry.LowerBound == deletedKey && IsGapBearingMode(entry.Mode))
            {
                PredicateGapLockEntry updated = entry with { LowerBound = leftNeighbor };
                list[i] = updated;
                _locksById[updated.LockId] = updated;
                rewritten += 1;
            }
        }

        return rewritten;
    }

    public bool ReleaseLock(long lockId)
    {
        if (!_locksById.Remove(lockId, out PredicateGapLockEntry? entry))
        {
            return false;
        }

        if (_locksByIndex.TryGetValue(entry.IndexName, out List<PredicateGapLockEntry>? list))
        {
            list.RemoveAll(e => e.LockId == lockId);
            if (list.Count == 0)
            {
                _locksByIndex.Remove(entry.IndexName);
            }
        }
        return true;
    }

    public int ReleaseAllForTransaction(long txId)
    {
        ValidateTxId(txId);
        List<long> toRemove = new();
        foreach (PredicateGapLockEntry entry in _locksById.Values)
        {
            if (entry.TransactionId == txId)
            {
                toRemove.Add(entry.LockId);
            }
        }
        foreach (long lockId in toRemove)
        {
            ReleaseLock(lockId);
        }
        return toRemove.Count;
    }

    public IReadOnlyList<PredicateGapLockEntry> GetLocksForIndex(string indexName)
    {
        string normalizedIndex = NormalizeIndex(indexName);
        if (!_locksByIndex.TryGetValue(normalizedIndex, out List<PredicateGapLockEntry>? list))
        {
            return Array.Empty<PredicateGapLockEntry>();
        }
        return list.OrderBy(static e => e.LockId).ToList();
    }

    public IReadOnlyList<PredicateGapLockEntry> GetLocksForTransaction(long txId)
    {
        ValidateTxId(txId);
        return _locksById.Values
            .Where(e => e.TransactionId == txId)
            .OrderBy(static e => e.LockId)
            .ToList();
    }

    private bool TryAcquireInternal(
        long txId,
        string indexName,
        PredicateKey lowerBound,
        PredicateKey upperBound,
        RangeLockMode mode,
        [NotNullWhen(true)] out PredicateGapLockEntry? acquired,
        [NotNullWhen(false)] out PredicateLockConflict? conflict)
    {
        if (!_locksByIndex.TryGetValue(indexName, out List<PredicateGapLockEntry>? list))
        {
            list = new List<PredicateGapLockEntry>();
            _locksByIndex[indexName] = list;
        }

        foreach (PredicateGapLockEntry existing in list)
        {
            if (existing.TransactionId == txId
                && existing.LowerBound == lowerBound
                && existing.UpperBound == upperBound
                && existing.Mode == mode)
            {
                conflict = null;
                acquired = existing;
                return true;
            }
        }

        foreach (PredicateGapLockEntry existing in list)
        {
            if (existing.TransactionId == txId)
            {
                continue;
            }
            if (HasConflict(existing, lowerBound, upperBound, mode))
            {
                acquired = null;
                conflict = new PredicateLockConflict(
                    existing.LockId,
                    existing.TransactionId,
                    existing.Mode,
                    existing.LowerBound,
                    existing.UpperBound);
                return false;
            }
        }

        PredicateGapLockEntry created = AddEntryDirect(txId, indexName, lowerBound, upperBound, mode);
        list.Add(created);
        conflict = null;
        acquired = created;
        return true;
    }

    private bool HasExactLock(
        long txId,
        string indexName,
        PredicateKey lower,
        PredicateKey upper,
        RangeLockMode mode)
    {
        if (!_locksByIndex.TryGetValue(indexName, out List<PredicateGapLockEntry>? list))
        {
            return false;
        }
        foreach (PredicateGapLockEntry entry in list)
        {
            if (entry.TransactionId == txId
                && entry.LowerBound == lower
                && entry.UpperBound == upper
                && entry.Mode == mode)
            {
                return true;
            }
        }
        return false;
    }

    private PredicateGapLockEntry AddEntryDirect(
        long txId,
        string indexName,
        PredicateKey lower,
        PredicateKey upper,
        RangeLockMode mode)
    {
        long id = _nextLockId++;
        PredicateGapLockEntry entry = new(id, txId, indexName, lower, upper, mode);
        _locksById[id] = entry;
        return entry;
    }

    private static bool HasConflict(
        PredicateGapLockEntry existing,
        PredicateKey reqLow,
        PredicateKey reqHigh,
        RangeLockMode reqMode)
    {
        if (reqMode == RangeLockMode.InsertIntention)
        {
            if (IsGapBearingMode(existing.Mode))
            {
                return existing.LowerBound < reqLow && reqLow < existing.UpperBound;
            }
            return false;
        }

        bool reqChecksRecord = reqMode is RangeLockMode.RecordShared
            or RangeLockMode.RecordExclusive
            or RangeLockMode.NextKeyShared
            or RangeLockMode.NextKeyExclusive;

        if (!reqChecksRecord || !reqHigh.IsFinite)
        {
            return false;
        }

        bool existingHoldsRecord = existing.Mode is RangeLockMode.RecordShared
            or RangeLockMode.RecordExclusive
            or RangeLockMode.NextKeyShared
            or RangeLockMode.NextKeyExclusive;

        if (!existingHoldsRecord || !existing.UpperBound.IsFinite || existing.UpperBound != reqHigh)
        {
            return false;
        }

        bool reqExclusive = reqMode is RangeLockMode.RecordExclusive or RangeLockMode.NextKeyExclusive;
        bool existingExclusive = existing.Mode is RangeLockMode.RecordExclusive or RangeLockMode.NextKeyExclusive;
        return reqExclusive || existingExclusive;
    }

    private static List<(PredicateKey Low, PredicateKey High, RangeLockMode Mode)> BuildRangeScanPlan(
        PredicateKey lowerBound,
        bool lowerInclusive,
        PredicateKey upperBound,
        bool upperInclusive,
        IReadOnlyList<PredicateKey> sortedKeys,
        bool exclusive)
    {
        List<(PredicateKey, PredicateKey, RangeLockMode)> plan = new();
        RangeLockMode nextKeyMode = exclusive ? RangeLockMode.NextKeyExclusive : RangeLockMode.NextKeyShared;
        RangeLockMode gapMode = exclusive ? RangeLockMode.GapExclusive : RangeLockMode.GapShared;

        PredicateKey prevKey = PredicateKey.NegativeInfinity;
        bool foundInRange = false;
        PredicateKey trailingUpper = PredicateKey.PositiveInfinity;

        for (int i = 0; i < sortedKeys.Count; i++)
        {
            PredicateKey k = sortedKeys[i];
            int cmpLow = k.CompareTo(lowerBound);
            bool aboveLower = lowerInclusive ? cmpLow >= 0 : cmpLow > 0;
            if (!aboveLower)
            {
                prevKey = k;
                continue;
            }

            int cmpHigh = k.CompareTo(upperBound);
            bool withinUpper = upperInclusive ? cmpHigh <= 0 : cmpHigh < 0;
            if (withinUpper)
            {
                plan.Add((prevKey, k, nextKeyMode));
                prevKey = k;
                foundInRange = true;
            }
            else
            {
                trailingUpper = k;
                break;
            }
        }

        if (!foundInRange)
        {
            plan.Add((prevKey, trailingUpper, gapMode));
        }
        else if (prevKey < trailingUpper)
        {
            bool upperBoundaryExactMatch = upperInclusive && prevKey == upperBound;
            if (!upperBoundaryExactMatch)
            {
                plan.Add((prevKey, trailingUpper, gapMode));
            }
        }

        return plan;
    }

    private static bool IsGapBearingMode(RangeLockMode mode)
    {
        return mode is RangeLockMode.GapShared
            or RangeLockMode.GapExclusive
            or RangeLockMode.NextKeyShared
            or RangeLockMode.NextKeyExclusive;
    }

    private static bool IsExclusiveGapOrNextKey(RangeLockMode mode)
    {
        return mode is RangeLockMode.GapExclusive or RangeLockMode.NextKeyExclusive;
    }

    private static void ValidateStrictInterval(PredicateKey lower, PredicateKey upper)
    {
        if (lower >= upper)
        {
            throw new StrataStorageException(
                "ST8113",
                $"Predicate gap lower bound ({lower}) must be strictly less than upper bound ({upper}).");
        }
    }

    private static void ValidateScanBounds(
        PredicateKey lower,
        bool lowerInclusive,
        PredicateKey upper,
        bool upperInclusive)
    {
        int cmp = lower.CompareTo(upper);
        if (cmp > 0 || (cmp == 0 && (!lowerInclusive || !upperInclusive)))
        {
            throw new StrataStorageException(
                "ST8113",
                $"Invalid scan range [{lower}, {upper}] (lowerInclusive={lowerInclusive}, upperInclusive={upperInclusive}).");
        }
    }

    private static void ValidateSortedFiniteKeys(IReadOnlyList<PredicateKey> keys)
    {
        for (int i = 0; i < keys.Count; i++)
        {
            if (!keys[i].IsFinite)
            {
                throw new StrataStorageException("ST8112", "Existing index keys must all be finite.");
            }
            if (i > 0 && keys[i - 1] >= keys[i])
            {
                throw new StrataStorageException("ST8113", "Existing index keys must be strictly ascending.");
            }
        }
    }

    private static string NormalizeIndex(string indexName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(indexName);
        return indexName.Trim();
    }

    private static void ValidateTxId(long txId)
    {
        if (txId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(txId), "Transaction id must be positive.");
        }
    }
}
