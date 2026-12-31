using System;
using System.Collections.Generic;

namespace Strata.Core.Index.Cursors;

/// <summary>
/// Represents a composite index entry with nullable string key components.
/// </summary>
public sealed record SkipScanEntry(IReadOnlyList<string?> KeyParts, long RowId);

/// <summary>
/// Implements index skip-scan cursor semantics over sorted composite keys, jumping across
/// duplicate leading-prefix groups using binary search instead of linear scanning.
/// </summary>
public sealed class SkipScanDistinctCursor
{
    private readonly IReadOnlyList<SkipScanEntry> _entries;
    private readonly int _prefixLength;
    private readonly bool _nullsFirst;
    private readonly StringComparer _stringComparer;
    private readonly Func<SkipScanEntry, bool>? _predicate;
    private int _cursor;

    public SkipScanDistinctCursor(
        IReadOnlyList<SkipScanEntry> sortedEntries,
        int prefixLength,
        bool nullsFirst = true,
        StringComparer? stringComparer = null,
        Func<SkipScanEntry, bool>? predicate = null)
    {
        ArgumentNullException.ThrowIfNull(sortedEntries);
        if (prefixLength <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(prefixLength), "Prefix length must be at least 1.");
        }

        _prefixLength = prefixLength;
        _nullsFirst = nullsFirst;
        _stringComparer = stringComparer ?? StringComparer.Ordinal;
        _predicate = predicate;
        _entries = sortedEntries;

        ValidateEntries();
        _cursor = 0;
    }

    public int TotalEntries => _entries.Count;
    public int PrefixLength => _prefixLength;
    public int JumpCount { get; private set; }
    public int ComparisonsCount { get; private set; }
    public int DistinctGroupsEmitted { get; private set; }
    public bool IsExhausted => _cursor >= _entries.Count;

    public void Reset()
    {
        _cursor = 0;
        JumpCount = 0;
        ComparisonsCount = 0;
        DistinctGroupsEmitted = 0;
    }

    public bool TryMoveNext(out SkipScanEntry entry)
    {
        while (_cursor < _entries.Count)
        {
            int groupStart = _cursor;
            int groupEnd = FindGroupEndExclusive(groupStart);

            if (_predicate is null)
            {
                entry = _entries[groupStart];
                DistinctGroupsEmitted++;
                JumpTo(groupEnd);
                return true;
            }

            for (int i = groupStart; i < groupEnd; i++)
            {
                if (_predicate(_entries[i]))
                {
                    entry = _entries[i];
                    DistinctGroupsEmitted++;
                    JumpTo(groupEnd);
                    return true;
                }
            }

            JumpTo(groupEnd);
        }

        entry = default!;
        return false;
    }

    public bool SeekToPrefix(IReadOnlyList<string?> targetPrefix)
    {
        ArgumentNullException.ThrowIfNull(targetPrefix);
        if (targetPrefix.Count != _prefixLength)
        {
            throw new ArgumentException($"Target prefix must have exactly {_prefixLength} components.", nameof(targetPrefix));
        }

        int low = 0;
        int high = _entries.Count;
        while (low < high)
        {
            int mid = low + ((high - low) >> 1);
            int cmp = ComparePrefixes(_entries[mid].KeyParts, targetPrefix);
            if (cmp < 0)
            {
                low = mid + 1;
            }
            else
            {
                high = mid;
            }
        }

        _cursor = low;
        return low < _entries.Count && ComparePrefixes(_entries[low].KeyParts, targetPrefix) == 0;
    }

    public IReadOnlyList<SkipScanEntry> TakeBatch(int batchSize)
    {
        if (batchSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(batchSize), "Batch size must be positive.");
        }

        List<SkipScanEntry> results = new(batchSize);
        while (results.Count < batchSize && TryMoveNext(out SkipScanEntry item))
        {
            results.Add(item);
        }

        return results;
    }

    public IReadOnlyList<SkipScanEntry> DrainAll()
    {
        List<SkipScanEntry> results = new();
        while (TryMoveNext(out SkipScanEntry item))
        {
            results.Add(item);
        }

        return results;
    }

    public IReadOnlyList<string?[]> DrainDistinctPrefixes()
    {
        List<string?[]> prefixes = new();
        while (TryMoveNext(out SkipScanEntry item))
        {
            string?[] prefix = new string?[_prefixLength];
            for (int i = 0; i < _prefixLength; i++)
            {
                prefix[i] = item.KeyParts[i];
            }

            prefixes.Add(prefix);
        }

        return prefixes;
    }

    private void JumpTo(int nextIndex)
    {
        _cursor = nextIndex;
        JumpCount++;
    }

    private int FindGroupEndExclusive(int groupStart)
    {
        IReadOnlyList<string?> anchor = _entries[groupStart].KeyParts;
        int low = groupStart + 1;
        int high = _entries.Count;

        while (low < high)
        {
            int mid = low + ((high - low) >> 1);
            if (ComparePrefixes(_entries[mid].KeyParts, anchor) == 0)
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

    private int ComparePrefixes(IReadOnlyList<string?> left, IReadOnlyList<string?> right)
    {
        ComparisonsCount++;
        for (int i = 0; i < _prefixLength; i++)
        {
            int cmp = CompareComponent(left[i], right[i]);
            if (cmp != 0)
            {
                return cmp;
            }
        }

        return 0;
    }

    private int CompareFullKeys(IReadOnlyList<string?> left, IReadOnlyList<string?> right)
    {
        int minLen = Math.Min(left.Count, right.Count);
        for (int i = 0; i < minLen; i++)
        {
            int cmp = CompareComponent(left[i], right[i]);
            if (cmp != 0)
            {
                return cmp;
            }
        }

        return left.Count.CompareTo(right.Count);
    }

    private int CompareComponent(string? left, string? right)
    {
        if (left is null && right is null)
        {
            return 0;
        }

        if (left is null)
        {
            return _nullsFirst ? -1 : 1;
        }

        if (right is null)
        {
            return _nullsFirst ? 1 : -1;
        }

        return _stringComparer.Compare(left, right);
    }

    private void ValidateEntries()
    {
        for (int i = 0; i < _entries.Count; i++)
        {
            SkipScanEntry current = _entries[i] ?? throw new ArgumentException($"Entry at index {i} is null.", nameof(_entries));
            if (current.KeyParts is null || current.KeyParts.Count < _prefixLength)
            {
                throw new ArgumentException($"Entry at index {i} has fewer than {_prefixLength} key components.");
            }

            if (i > 0 && CompareFullKeys(_entries[i - 1].KeyParts, current.KeyParts) > 0)
            {
                throw new ArgumentException($"Entries are not sorted in ascending key order at index {i}.");
            }
        }
    }
}
