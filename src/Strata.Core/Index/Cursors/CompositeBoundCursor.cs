using System;
using System.Collections.Generic;

namespace Strata.Core.Index.Cursors;

/// <summary>
/// Represents a single byte-encoded composite index entry paired with its row identifier.
/// </summary>
public readonly record struct CompositeIndexEntry(byte[] EncodedKey, long RowId);

/// <summary>
/// Defines a single bound endpoint for a composite key range scan.
/// </summary>
public sealed class CompositeKeyBound
{
    public byte[]? KeyBytes { get; }
    public bool IsInclusive { get; }
    public bool IsUnbounded => KeyBytes is null;

    private CompositeKeyBound(byte[]? keyBytes, bool isInclusive)
    {
        KeyBytes = keyBytes is null ? null : (byte[])keyBytes.Clone();
        IsInclusive = isInclusive;
    }

    public static CompositeKeyBound Unbounded() => new(null, false);

    public static CompositeKeyBound Inclusive(byte[] keyBytes)
    {
        ArgumentNullException.ThrowIfNull(keyBytes);
        return new CompositeKeyBound(keyBytes, true);
    }

    public static CompositeKeyBound Exclusive(byte[] keyBytes)
    {
        ArgumentNullException.ThrowIfNull(keyBytes);
        return new CompositeKeyBound(keyBytes, false);
    }

    public static CompositeKeyBound FromPrefix(byte[] prefix)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        return new CompositeKeyBound(prefix, true);
    }
}

/// <summary>
/// Cursor over lexicographically sorted composite index keys supporting inclusive/exclusive
/// lower and upper bounds, prefix scans, dynamic bound narrowing, and binary-search seeking.
/// </summary>
public sealed class CompositeBoundCursor
{
    private readonly IReadOnlyList<CompositeIndexEntry> _entries;
    private CompositeKeyBound _lowerBound;
    private CompositeKeyBound _upperBound;
    private int _startIndex;
    private int _endIndexExclusive;
    private int _cursor;

    public CompositeBoundCursor(
        IReadOnlyList<CompositeIndexEntry> sortedEntries,
        CompositeKeyBound lowerBound,
        CompositeKeyBound upperBound)
    {
        ArgumentNullException.ThrowIfNull(sortedEntries);
        ArgumentNullException.ThrowIfNull(lowerBound);
        ArgumentNullException.ThrowIfNull(upperBound);

        ValidateEntriesAndOrder(sortedEntries);
        _entries = sortedEntries;
        _lowerBound = lowerBound;
        _upperBound = upperBound;

        RecomputeWindow();
    }

    public int MatchedCount => Math.Max(0, _endIndexExclusive - _startIndex);
    public int RemainingCount => Math.Max(0, _endIndexExclusive - _cursor);
    public bool IsEmpty => MatchedCount == 0;
    public CompositeKeyBound LowerBound => _lowerBound;
    public CompositeKeyBound UpperBound => _upperBound;

    public bool TryMoveNext(out CompositeIndexEntry entry)
    {
        if (_cursor >= _endIndexExclusive)
        {
            entry = default;
            return false;
        }

        entry = _entries[_cursor++];
        return true;
    }

    public bool TryPeekNext(out CompositeIndexEntry entry)
    {
        if (_cursor >= _endIndexExclusive)
        {
            entry = default;
            return false;
        }

        entry = _entries[_cursor];
        return true;
    }

    public void Reset() => _cursor = _startIndex;

    public bool SeekGreaterOrEqual(ReadOnlySpan<byte> targetKey)
    {
        int index = BinarySearchLower(targetKey, inclusive: true, _startIndex, _endIndexExclusive);
        if (index >= _endIndexExclusive)
        {
            _cursor = _endIndexExclusive;
            return false;
        }

        _cursor = index;
        return true;
    }

    public bool NarrowBounds(CompositeKeyBound newLower, CompositeKeyBound newUpper)
    {
        ArgumentNullException.ThrowIfNull(newLower);
        ArgumentNullException.ThrowIfNull(newUpper);

        _lowerBound = PickTighterLower(_lowerBound, newLower);
        _upperBound = PickTighterUpper(_upperBound, newUpper);
        RecomputeWindow();
        return !IsEmpty;
    }

    public IReadOnlyList<CompositeIndexEntry> TakeBatch(int batchSize)
    {
        if (batchSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(batchSize), "Batch size must be positive.");
        }

        List<CompositeIndexEntry> batch = new(Math.Min(batchSize, RemainingCount));
        while (batch.Count < batchSize && TryMoveNext(out CompositeIndexEntry entry))
        {
            batch.Add(entry);
        }

        return batch;
    }

    public IReadOnlyList<CompositeIndexEntry> DrainAll()
    {
        List<CompositeIndexEntry> results = new(RemainingCount);
        while (TryMoveNext(out CompositeIndexEntry entry))
        {
            results.Add(entry);
        }

        return results;
    }

    public static CompositeKeyBound ComputePrefixUpperBound(byte[] prefix)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        if (prefix.Length == 0)
        {
            return CompositeKeyBound.Unbounded();
        }

        byte[] upper = (byte[])prefix.Clone();
        for (int i = upper.Length - 1; i >= 0; i--)
        {
            if (upper[i] < byte.MaxValue)
            {
                upper[i]++;
                Array.Resize(ref upper, i + 1);
                return CompositeKeyBound.Exclusive(upper);
            }
        }

        return CompositeKeyBound.Unbounded();
    }

    private void RecomputeWindow()
    {
        _startIndex = _lowerBound.IsUnbounded
            ? 0
            : BinarySearchLower(_lowerBound.KeyBytes!, _lowerBound.IsInclusive, 0, _entries.Count);

        _endIndexExclusive = _upperBound.IsUnbounded
            ? _entries.Count
            : BinarySearchUpperExclusive(_upperBound.KeyBytes!, _upperBound.IsInclusive, _startIndex, _entries.Count);

        if (_endIndexExclusive < _startIndex)
        {
            _endIndexExclusive = _startIndex;
        }

        _cursor = _startIndex;
    }

    private int BinarySearchLower(ReadOnlySpan<byte> key, bool inclusive, int low, int high)
    {
        while (low < high)
        {
            int mid = low + ((high - low) >> 1);
            int cmp = _entries[mid].EncodedKey.AsSpan().SequenceCompareTo(key);
            if (cmp < 0 || (!inclusive && cmp == 0))
            {
                low = mid + 1;
            }
            else
            {
                high = mid;
            }
        }

        return low;
    }

    private int BinarySearchUpperExclusive(ReadOnlySpan<byte> key, bool inclusive, int low, int high)
    {
        while (low < high)
        {
            int mid = low + ((high - low) >> 1);
            int cmp = _entries[mid].EncodedKey.AsSpan().SequenceCompareTo(key);
            if (cmp < 0 || (inclusive && cmp == 0))
            {
                low = mid + 1;
            }
            else
            {
                high = mid;
            }
        }

        return low;
    }

    private static CompositeKeyBound PickTighterLower(CompositeKeyBound current, CompositeKeyBound candidate)
    {
        if (current.IsUnbounded)
        {
            return candidate;
        }

        if (candidate.IsUnbounded)
        {
            return current;
        }

        int cmp = candidate.KeyBytes!.AsSpan().SequenceCompareTo(current.KeyBytes!);
        if (cmp > 0)
        {
            return candidate;
        }

        if (cmp == 0 && !candidate.IsInclusive && current.IsInclusive)
        {
            return candidate;
        }

        return current;
    }

    private static CompositeKeyBound PickTighterUpper(CompositeKeyBound current, CompositeKeyBound candidate)
    {
        if (current.IsUnbounded)
        {
            return candidate;
        }

        if (candidate.IsUnbounded)
        {
            return current;
        }

        int cmp = candidate.KeyBytes!.AsSpan().SequenceCompareTo(current.KeyBytes!);
        if (cmp < 0)
        {
            return candidate;
        }

        if (cmp == 0 && !candidate.IsInclusive && current.IsInclusive)
        {
            return candidate;
        }

        return current;
    }

    private static void ValidateEntriesAndOrder(IReadOnlyList<CompositeIndexEntry> entries)
    {
        for (int i = 0; i < entries.Count; i++)
        {
            if (entries[i].EncodedKey is null)
            {
                throw new ArgumentException($"Entry at index {i} has a null encoded key.", nameof(entries));
            }

            if (i > 0)
            {
                int cmp = entries[i - 1].EncodedKey.AsSpan().SequenceCompareTo(entries[i].EncodedKey);
                if (cmp > 0)
                {
                    throw new ArgumentException($"Entries are not sorted in ascending key order at index {i}.", nameof(entries));
                }
            }
        }
    }
}
