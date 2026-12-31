using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Index.Probabilistic;

public sealed record ZoneMapEntry<T>(
    int BlockId,
    int RowCount,
    int NullCount,
    bool HasValues,
    T? MinValue,
    T? MaxValue,
    bool IsSortedAscending);

public sealed class ZoneMapMinMaxIndex<T>
{
    private readonly SortedDictionary<int, ZoneMapEntry<T>> _entries;
    private readonly IComparer<T> _comparer;
    private long _totalRowCount;
    private long _totalNullCount;

    public ZoneMapMinMaxIndex(IComparer<T>? comparer = null)
    {
        _entries = new SortedDictionary<int, ZoneMapEntry<T>>();
        _comparer = comparer ?? Comparer<T>.Default;
    }

    public int BlockCount => _entries.Count;

    public long TotalRowCount => _totalRowCount;

    public long TotalNullCount => _totalNullCount;

    public void RecordBlock(int blockId, IReadOnlyList<T> nonNullValues, int nullCount = 0)
    {
        ArgumentNullException.ThrowIfNull(nonNullValues);
        if (blockId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(blockId), "Block ID cannot be negative.");
        }

        if (nullCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(nullCount), "Null count cannot be negative.");
        }

        int rowCount = nonNullValues.Count + nullCount;
        if (nonNullValues.Count == 0)
        {
            SetEntry(new ZoneMapEntry<T>(blockId, rowCount, nullCount, false, default, default, true));
            return;
        }

        T min = nonNullValues[0];
        T max = nonNullValues[0];
        T previous = nonNullValues[0];
        bool sorted = true;

        for (int i = 1; i < nonNullValues.Count; i++)
        {
            T current = nonNullValues[i];
            if (_comparer.Compare(current, min) < 0)
            {
                min = current;
            }

            if (_comparer.Compare(current, max) > 0)
            {
                max = current;
            }

            if (sorted && _comparer.Compare(current, previous) < 0)
            {
                sorted = false;
            }

            previous = current;
        }

        SetEntry(new ZoneMapEntry<T>(blockId, rowCount, nullCount, true, min, max, sorted));
    }

    public void RecordSummary(
        int blockId,
        T minValue,
        T maxValue,
        int rowCount,
        int nullCount = 0,
        bool isSortedAscending = false)
    {
        if (blockId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(blockId), "Block ID cannot be negative.");
        }

        if (rowCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(rowCount), "Row count cannot be negative.");
        }

        if (nullCount < 0 || nullCount > rowCount)
        {
            throw new ArgumentOutOfRangeException(nameof(nullCount), "Null count must be between 0 and row count.");
        }

        if (_comparer.Compare(minValue, maxValue) > 0)
        {
            throw new ArgumentException("Minimum value cannot be greater than maximum value.", nameof(minValue));
        }

        SetEntry(new ZoneMapEntry<T>(blockId, rowCount, nullCount, true, minValue, maxValue, isSortedAscending));
    }

    public void RecordAllNullBlock(int blockId, int rowCount)
    {
        if (blockId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(blockId), "Block ID cannot be negative.");
        }

        if (rowCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(rowCount), "Row count cannot be negative.");
        }

        SetEntry(new ZoneMapEntry<T>(blockId, rowCount, rowCount, false, default, default, true));
    }

    public bool RemoveBlock(int blockId)
    {
        if (!_entries.TryGetValue(blockId, out ZoneMapEntry<T>? existing))
        {
            return false;
        }

        _entries.Remove(blockId);
        _totalRowCount -= existing.RowCount;
        _totalNullCount -= existing.NullCount;
        return true;
    }

    public bool TryGetEntry(int blockId, out ZoneMapEntry<T>? entry)
    {
        return _entries.TryGetValue(blockId, out entry);
    }

    public IReadOnlyList<int> FindCandidateBlocksForEquals(T target)
    {
        List<int> candidates = new List<int>();
        foreach (ZoneMapEntry<T> entry in _entries.Values)
        {
            if (BlockMayContainEquals(entry, target))
            {
                candidates.Add(entry.BlockId);
            }
        }

        return candidates;
    }

    public IReadOnlyList<int> FindCandidateBlocksForRange(
        T lower,
        T upper,
        bool lowerInclusive = true,
        bool upperInclusive = true)
    {
        int boundComparison = _comparer.Compare(lower, upper);
        if (boundComparison > 0)
        {
            throw new ArgumentException("Lower bound cannot be greater than upper bound.", nameof(lower));
        }

        if (boundComparison == 0 && (!lowerInclusive || !upperInclusive))
        {
            return Array.Empty<int>();
        }

        List<int> candidates = new List<int>();
        foreach (ZoneMapEntry<T> entry in _entries.Values)
        {
            if (BlockOverlapsRange(entry, lower, upper, lowerInclusive, upperInclusive))
            {
                candidates.Add(entry.BlockId);
            }
        }

        return candidates;
    }

    public IReadOnlyList<int> FindCandidateBlocksForGreaterThan(T value, bool inclusive = false)
    {
        List<int> candidates = new List<int>();
        foreach (ZoneMapEntry<T> entry in _entries.Values)
        {
            if (!entry.HasValues)
            {
                continue;
            }

            int cmp = _comparer.Compare(entry.MaxValue!, value);
            if (inclusive ? cmp >= 0 : cmp > 0)
            {
                candidates.Add(entry.BlockId);
            }
        }

        return candidates;
    }

    public IReadOnlyList<int> FindCandidateBlocksForLessThan(T value, bool inclusive = false)
    {
        List<int> candidates = new List<int>();
        foreach (ZoneMapEntry<T> entry in _entries.Values)
        {
            if (!entry.HasValues)
            {
                continue;
            }

            int cmp = _comparer.Compare(entry.MinValue!, value);
            if (inclusive ? cmp <= 0 : cmp < 0)
            {
                candidates.Add(entry.BlockId);
            }
        }

        return candidates;
    }

    public IReadOnlyList<int> FindCandidateBlocksForIsNull()
    {
        return _entries.Values
            .Where(static e => e.NullCount > 0)
            .Select(static e => e.BlockId)
            .ToList();
    }

    public IReadOnlyList<int> FindCandidateBlocksForIsNotNull()
    {
        return _entries.Values
            .Where(static e => e.HasValues)
            .Select(static e => e.BlockId)
            .ToList();
    }

    public (bool HasValues, T? MinValue, T? MaxValue) GetGlobalBounds()
    {
        bool found = false;
        T? globalMin = default;
        T? globalMax = default;

        foreach (ZoneMapEntry<T> entry in _entries.Values)
        {
            if (!entry.HasValues)
            {
                continue;
            }

            if (!found)
            {
                globalMin = entry.MinValue;
                globalMax = entry.MaxValue;
                found = true;
            }
            else
            {
                if (_comparer.Compare(entry.MinValue!, globalMin!) < 0)
                {
                    globalMin = entry.MinValue;
                }

                if (_comparer.Compare(entry.MaxValue!, globalMax!) > 0)
                {
                    globalMax = entry.MaxValue;
                }
            }
        }

        return (found, globalMin, globalMax);
    }

    public double CalculatePruningRatio(IReadOnlyList<int> survivingBlocks)
    {
        ArgumentNullException.ThrowIfNull(survivingBlocks);
        if (_entries.Count == 0)
        {
            return 0.0;
        }

        int pruned = _entries.Count - survivingBlocks.Count;
        if (pruned <= 0)
        {
            return 0.0;
        }

        return (double)pruned / _entries.Count;
    }

    public void Clear()
    {
        _entries.Clear();
        _totalRowCount = 0;
        _totalNullCount = 0;
    }

    private void SetEntry(ZoneMapEntry<T> entry)
    {
        if (_entries.TryGetValue(entry.BlockId, out ZoneMapEntry<T>? previous))
        {
            _totalRowCount -= previous.RowCount;
            _totalNullCount -= previous.NullCount;
        }

        _entries[entry.BlockId] = entry;
        _totalRowCount += entry.RowCount;
        _totalNullCount += entry.NullCount;
    }

    private bool BlockMayContainEquals(ZoneMapEntry<T> entry, T target)
    {
        if (!entry.HasValues)
        {
            return false;
        }

        return _comparer.Compare(target, entry.MinValue!) >= 0
            && _comparer.Compare(target, entry.MaxValue!) <= 0;
    }

    private bool BlockOverlapsRange(
        ZoneMapEntry<T> entry,
        T lower,
        T upper,
        bool lowerInclusive,
        bool upperInclusive)
    {
        if (!entry.HasValues)
        {
            return false;
        }

        int maxVsLower = _comparer.Compare(entry.MaxValue!, lower);
        if (lowerInclusive ? maxVsLower < 0 : maxVsLower <= 0)
        {
            return false;
        }

        int minVsUpper = _comparer.Compare(entry.MinValue!, upper);
        if (upperInclusive ? minVsUpper > 0 : minVsUpper >= 0)
        {
            return false;
        }

        return true;
    }
}
