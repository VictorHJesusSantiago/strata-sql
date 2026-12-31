using System;
using System.Collections.Generic;

namespace Strata.Core.Index.Probabilistic;

public enum SkipPruneReason
{
    None,
    ZoneMap,
    BloomFilter,
    NullStats
}

public abstract record SkipPredicate;

public sealed record SkipEqualsNumeric(string ColumnName, long Value) : SkipPredicate;

public sealed record SkipEqualsString(string ColumnName, string Value) : SkipPredicate;

public sealed record SkipRangeNumeric(
    string ColumnName,
    long Lower,
    long Upper,
    bool LowerInclusive = true,
    bool UpperInclusive = true) : SkipPredicate;

public sealed record SkipInSetNumeric(string ColumnName, IReadOnlyList<long> Values) : SkipPredicate;

public sealed record SkipInSetString(string ColumnName, IReadOnlyList<string> Values) : SkipPredicate;

public sealed record SkipIsNull(string ColumnName) : SkipPredicate;

public sealed record SkipIsNotNull(string ColumnName) : SkipPredicate;

public sealed record SkipAnd(SkipPredicate Left, SkipPredicate Right) : SkipPredicate;

public sealed record SkipOr(SkipPredicate Left, SkipPredicate Right) : SkipPredicate;

public sealed record SkipPruneResult(
    IReadOnlyList<int> CandidateBlockIds,
    IReadOnlyList<int> SkippedBlockIds,
    int TotalBlocks,
    int PrunedByZoneMap,
    int PrunedByBloom,
    int PrunedByNullStats)
{
    public double PruningRatio => TotalBlocks == 0 ? 0.0 : (double)SkippedBlockIds.Count / TotalBlocks;
}

public sealed class SkipIndexBlockPruner
{
    private readonly SortedDictionary<int, BlockSkipMetadata> _blocks;

    public SkipIndexBlockPruner()
    {
        _blocks = new SortedDictionary<int, BlockSkipMetadata>();
    }

    public int BlockCount => _blocks.Count;

    public void RegisterBlock(int blockId, int rowCount)
    {
        if (blockId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(blockId), "Block ID cannot be negative.");
        }

        if (rowCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(rowCount), "Row count cannot be negative.");
        }

        _blocks[blockId] = new BlockSkipMetadata(rowCount);
    }

    public void AddNumericColumnStats(
        int blockId,
        string columnName,
        IReadOnlyList<long> nonNullValues,
        int nullCount = 0,
        double bloomFalsePositiveRate = 0.01)
    {
        BlockSkipMetadata block = GetRequiredBlock(blockId);
        ValidateColumnName(columnName);
        ArgumentNullException.ThrowIfNull(nonNullValues);

        if (nullCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(nullCount), "Null count cannot be negative.");
        }

        ZoneMapMinMaxIndex<long> zoneMap = new ZoneMapMinMaxIndex<long>();
        zoneMap.RecordBlock(blockId, nonNullValues, nullCount);
        zoneMap.TryGetEntry(blockId, out ZoneMapEntry<long>? entry);

        BloomFilterIndexGuard? bloom = null;
        if (nonNullValues.Count > 0)
        {
            bloom = BloomFilterIndexGuard.CreateOptimal(nonNullValues.Count, bloomFalsePositiveRate);
            for (int i = 0; i < nonNullValues.Count; i++)
            {
                bloom.Add(nonNullValues[i]);
            }
        }

        block.NumericColumns[columnName] = new NumericColumnSkipStats(entry!, bloom);
    }

    public void AddStringColumnStats(
        int blockId,
        string columnName,
        IReadOnlyList<string> nonNullValues,
        int nullCount = 0,
        double bloomFalsePositiveRate = 0.01)
    {
        BlockSkipMetadata block = GetRequiredBlock(blockId);
        ValidateColumnName(columnName);
        ArgumentNullException.ThrowIfNull(nonNullValues);

        if (nullCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(nullCount), "Null count cannot be negative.");
        }

        ZoneMapMinMaxIndex<string> zoneMap = new ZoneMapMinMaxIndex<string>(StringComparer.Ordinal);
        zoneMap.RecordBlock(blockId, nonNullValues, nullCount);
        zoneMap.TryGetEntry(blockId, out ZoneMapEntry<string>? entry);

        BloomFilterIndexGuard? bloom = null;
        if (nonNullValues.Count > 0)
        {
            bloom = BloomFilterIndexGuard.CreateOptimal(nonNullValues.Count, bloomFalsePositiveRate);
            for (int i = 0; i < nonNullValues.Count; i++)
            {
                bloom.Add(nonNullValues[i]);
            }
        }

        block.StringColumns[columnName] = new StringColumnSkipStats(entry!, bloom);
    }

    public bool EvaluateBlock(int blockId, SkipPredicate predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        BlockSkipMetadata block = GetRequiredBlock(blockId);
        return Evaluate(block, predicate, out _);
    }

    public SkipPruneResult PruneBlocks(SkipPredicate predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        List<int> candidates = new List<int>();
        List<int> skipped = new List<int>();
        int prunedByZoneMap = 0;
        int prunedByBloom = 0;
        int prunedByNullStats = 0;

        foreach ((int blockId, BlockSkipMetadata block) in _blocks)
        {
            if (Evaluate(block, predicate, out SkipPruneReason reason))
            {
                candidates.Add(blockId);
            }
            else
            {
                skipped.Add(blockId);
                switch (reason)
                {
                    case SkipPruneReason.ZoneMap:
                        prunedByZoneMap++;
                        break;
                    case SkipPruneReason.BloomFilter:
                        prunedByBloom++;
                        break;
                    case SkipPruneReason.NullStats:
                        prunedByNullStats++;
                        break;
                }
            }
        }

        return new SkipPruneResult(
            candidates,
            skipped,
            _blocks.Count,
            prunedByZoneMap,
            prunedByBloom,
            prunedByNullStats);
    }

    public void Clear()
    {
        _blocks.Clear();
    }

    private BlockSkipMetadata GetRequiredBlock(int blockId)
    {
        if (!_blocks.TryGetValue(blockId, out BlockSkipMetadata? block))
        {
            throw new KeyNotFoundException($"Block {blockId} is not registered in the skip index.");
        }

        return block;
    }

    private static void ValidateColumnName(string columnName)
    {
        if (string.IsNullOrWhiteSpace(columnName))
        {
            throw new ArgumentException("Column name cannot be null or whitespace.", nameof(columnName));
        }
    }

    private static bool Evaluate(BlockSkipMetadata block, SkipPredicate predicate, out SkipPruneReason reason)
    {
        reason = SkipPruneReason.None;
        switch (predicate)
        {
            case SkipEqualsNumeric eqNum:
                return EvaluateNumericEquals(block, eqNum.ColumnName, eqNum.Value, out reason);
            case SkipEqualsString eqStr:
                return EvaluateStringEquals(block, eqStr.ColumnName, eqStr.Value, out reason);
            case SkipRangeNumeric rangeNum:
                return EvaluateNumericRange(block, rangeNum, out reason);
            case SkipInSetNumeric inNum:
                return EvaluateNumericInSet(block, inNum, out reason);
            case SkipInSetString inStr:
                return EvaluateStringInSet(block, inStr, out reason);
            case SkipIsNull isNull:
                return EvaluateIsNull(block, isNull.ColumnName, out reason);
            case SkipIsNotNull isNotNull:
                return EvaluateIsNotNull(block, isNotNull.ColumnName, out reason);
            case SkipAnd andPred:
                if (!Evaluate(block, andPred.Left, out reason))
                {
                    return false;
                }

                return Evaluate(block, andPred.Right, out reason);
            case SkipOr orPred:
                if (Evaluate(block, orPred.Left, out _))
                {
                    return true;
                }

                return Evaluate(block, orPred.Right, out reason);
            default:
                throw new NotSupportedException($"Unsupported predicate type: {predicate.GetType().Name}.");
        }
    }

    private static bool EvaluateNumericEquals(
        BlockSkipMetadata block,
        string columnName,
        long value,
        out SkipPruneReason reason)
    {
        reason = SkipPruneReason.None;
        if (!block.NumericColumns.TryGetValue(columnName, out NumericColumnSkipStats? stats))
        {
            return true;
        }

        if (!stats.ZoneMap.HasValues)
        {
            reason = SkipPruneReason.NullStats;
            return false;
        }

        if (value < stats.ZoneMap.MinValue || value > stats.ZoneMap.MaxValue)
        {
            reason = SkipPruneReason.ZoneMap;
            return false;
        }

        if (stats.BloomFilter is not null && !stats.BloomFilter.MayContain(value))
        {
            reason = SkipPruneReason.BloomFilter;
            return false;
        }

        return true;
    }

    private static bool EvaluateStringEquals(
        BlockSkipMetadata block,
        string columnName,
        string value,
        out SkipPruneReason reason)
    {
        reason = SkipPruneReason.None;
        if (!block.StringColumns.TryGetValue(columnName, out StringColumnSkipStats? stats))
        {
            return true;
        }

        if (!stats.ZoneMap.HasValues)
        {
            reason = SkipPruneReason.NullStats;
            return false;
        }

        if (StringComparer.Ordinal.Compare(value, stats.ZoneMap.MinValue) < 0
            || StringComparer.Ordinal.Compare(value, stats.ZoneMap.MaxValue) > 0)
        {
            reason = SkipPruneReason.ZoneMap;
            return false;
        }

        if (stats.BloomFilter is not null && !stats.BloomFilter.MayContain(value))
        {
            reason = SkipPruneReason.BloomFilter;
            return false;
        }

        return true;
    }

    private static bool EvaluateNumericRange(
        BlockSkipMetadata block,
        SkipRangeNumeric range,
        out SkipPruneReason reason)
    {
        reason = SkipPruneReason.None;
        if (range.Lower > range.Upper)
        {
            throw new ArgumentException("Lower bound cannot be greater than upper bound.", nameof(range));
        }

        if (!block.NumericColumns.TryGetValue(range.ColumnName, out NumericColumnSkipStats? stats))
        {
            return true;
        }

        if (!stats.ZoneMap.HasValues)
        {
            reason = SkipPruneReason.NullStats;
            return false;
        }

        bool belowLower = range.LowerInclusive
            ? stats.ZoneMap.MaxValue < range.Lower
            : stats.ZoneMap.MaxValue <= range.Lower;
        bool aboveUpper = range.UpperInclusive
            ? stats.ZoneMap.MinValue > range.Upper
            : stats.ZoneMap.MinValue >= range.Upper;

        if (belowLower || aboveUpper)
        {
            reason = SkipPruneReason.ZoneMap;
            return false;
        }

        return true;
    }

    private static bool EvaluateNumericInSet(
        BlockSkipMetadata block,
        SkipInSetNumeric inSet,
        out SkipPruneReason reason)
    {
        reason = SkipPruneReason.ZoneMap;
        if (inSet.Values.Count == 0)
        {
            return false;
        }

        for (int i = 0; i < inSet.Values.Count; i++)
        {
            if (EvaluateNumericEquals(block, inSet.ColumnName, inSet.Values[i], out reason))
            {
                reason = SkipPruneReason.None;
                return true;
            }
        }

        return false;
    }

    private static bool EvaluateStringInSet(
        BlockSkipMetadata block,
        SkipInSetString inSet,
        out SkipPruneReason reason)
    {
        reason = SkipPruneReason.ZoneMap;
        if (inSet.Values.Count == 0)
        {
            return false;
        }

        for (int i = 0; i < inSet.Values.Count; i++)
        {
            if (EvaluateStringEquals(block, inSet.ColumnName, inSet.Values[i], out reason))
            {
                reason = SkipPruneReason.None;
                return true;
            }
        }

        return false;
    }

    private static bool EvaluateIsNull(BlockSkipMetadata block, string columnName, out SkipPruneReason reason)
    {
        reason = SkipPruneReason.None;
        if (block.NumericColumns.TryGetValue(columnName, out NumericColumnSkipStats? numStats))
        {
            if (numStats.ZoneMap.NullCount > 0)
            {
                return true;
            }

            reason = SkipPruneReason.NullStats;
            return false;
        }

        if (block.StringColumns.TryGetValue(columnName, out StringColumnSkipStats? strStats))
        {
            if (strStats.ZoneMap.NullCount > 0)
            {
                return true;
            }

            reason = SkipPruneReason.NullStats;
            return false;
        }

        return true;
    }

    private static bool EvaluateIsNotNull(BlockSkipMetadata block, string columnName, out SkipPruneReason reason)
    {
        reason = SkipPruneReason.None;
        if (block.NumericColumns.TryGetValue(columnName, out NumericColumnSkipStats? numStats))
        {
            if (numStats.ZoneMap.HasValues)
            {
                return true;
            }

            reason = SkipPruneReason.NullStats;
            return false;
        }

        if (block.StringColumns.TryGetValue(columnName, out StringColumnSkipStats? strStats))
        {
            if (strStats.ZoneMap.HasValues)
            {
                return true;
            }

            reason = SkipPruneReason.NullStats;
            return false;
        }

        return true;
    }

    private sealed class BlockSkipMetadata
    {
        public BlockSkipMetadata(int rowCount)
        {
            RowCount = rowCount;
            NumericColumns = new Dictionary<string, NumericColumnSkipStats>(StringComparer.OrdinalIgnoreCase);
            StringColumns = new Dictionary<string, StringColumnSkipStats>(StringComparer.OrdinalIgnoreCase);
        }

        public int RowCount { get; }

        public Dictionary<string, NumericColumnSkipStats> NumericColumns { get; }

        public Dictionary<string, StringColumnSkipStats> StringColumns { get; }
    }

    private sealed record NumericColumnSkipStats(ZoneMapEntry<long> ZoneMap, BloomFilterIndexGuard? BloomFilter);

    private sealed record StringColumnSkipStats(ZoneMapEntry<string> ZoneMap, BloomFilterIndexGuard? BloomFilter);
}
