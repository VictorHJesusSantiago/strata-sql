using System;
using System.Collections.Generic;
using Strata.Core.Catalog;
using Strata.Core.Engine;
using Strata.Core.Storage;

namespace Strata.Core.Functions.Window;

public enum WindowFunctionKind
{
    RowNumber = 1,
    Rank = 2,
    DenseRank = 3,
    Ntile = 4,
    PercentRank = 5,
    CumeDist = 6,
    Lag = 7,
    Lead = 8,
    FirstValue = 9,
    LastValue = 10,
    NthValue = 11,
    CountStar = 12,
    Count = 13,
    Sum = 14,
    Avg = 15,
    Min = 16,
    Max = 17,
    BoolAnd = 18,
    BoolOr = 19,
    StringAgg = 20,
    VariancePop = 21,
    VarianceSamp = 22,
    StdDevPop = 23,
    StdDevSamp = 24
}

public enum WindowNullTreatment
{
    RespectNulls = 1,
    IgnoreNulls = 2
}

public sealed record WindowFunctionSpec(
    string OutputName,
    WindowFunctionKind Kind,
    int ValueColumnIndex = -1,
    ColumnType ValueColumnType = ColumnType.Int,
    IReadOnlyList<int>? PartitionBy = null,
    IReadOnlyList<WindowOrderKey>? OrderBy = null,
    WindowFrameSpec? Frame = null,
    long OffsetOrBucketOrNth = 1,
    DbValue? DefaultValue = null,
    WindowNullTreatment NullTreatment = WindowNullTreatment.RespectNulls,
    string AggregateSeparator = ",",
    bool DistinctAggregate = false);

public sealed record WindowEvaluationResult(
    IReadOnlyList<string> OutputColumns,
    IReadOnlyList<DbValue[]> WindowValues,
    IReadOnlyList<int> PartitionCounts);

/// <summary>
/// Evaluates SQL window specifications (OVER PARTITION BY ... ORDER BY ... ROWS/RANGE/GROUPS)
/// including ranking, distribution, navigation (LAG/LEAD/FIRST_VALUE/LAST_VALUE/NTH_VALUE),
/// and framed aggregates with sliding-window inverse optimization, preserving input row alignment.
/// </summary>
public sealed class WindowFunctionEvaluator
{
    private readonly record struct PartitionEntry(int OriginalIndex, DbValue[] Row);

    private readonly AggregateAccumulatorFactory _accumulatorFactory;

    public WindowFunctionEvaluator(AggregateAccumulatorFactory? accumulatorFactory = null)
    {
        _accumulatorFactory = accumulatorFactory ?? new AggregateAccumulatorFactory();
    }

    public AggregateAccumulatorFactory AccumulatorFactory => _accumulatorFactory;

    public IReadOnlyList<DbValue> EvaluateSingle(IReadOnlyList<DbValue[]> rows, WindowFunctionSpec spec)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(spec);
        WindowEvaluationResult result = EvaluateAll(rows, new[] { spec });
        DbValue[] values = new DbValue[result.WindowValues.Count];
        for (int i = 0; i < result.WindowValues.Count; i++)
        {
            values[i] = result.WindowValues[i][0];
        }
        return values;
    }

    public WindowEvaluationResult EvaluateAll(
        IReadOnlyList<DbValue[]> rows,
        IReadOnlyList<WindowFunctionSpec> specs)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(specs);
        if (specs.Count == 0)
        {
            throw new StrataStorageException("ST5150", "At least one WindowFunctionSpec is required for evaluation.");
        }

        int rowWidth = rows.Count > 0 ? rows[0].Length : -1;
        for (int r = 0; r < rows.Count; r++)
        {
            if (rows[r] is null)
            {
                throw new StrataStorageException("ST5151", $"Input row #{r} cannot be null.");
            }
            if (rows[r].Length != rowWidth)
            {
                throw new StrataStorageException("ST5151", $"Input row #{r} width ({rows[r].Length}) differs from expected width ({rowWidth}).");
            }
        }

        foreach (WindowFunctionSpec spec in specs)
        {
            ValidateSpec(spec, rowWidth);
        }

        DbValue[][] outputGrid = new DbValue[rows.Count][];
        for (int r = 0; r < rows.Count; r++)
        {
            outputGrid[r] = new DbValue[specs.Count];
        }

        string[] outputCols = new string[specs.Count];
        int[] partitionCounts = new int[specs.Count];

        for (int s = 0; s < specs.Count; s++)
        {
            WindowFunctionSpec spec = specs[s];
            outputCols[s] = spec.OutputName;
            if (rows.Count == 0)
            {
                partitionCounts[s] = 0;
                continue;
            }

            (DbValue[] perRowValues, int partCount) = EvaluateSpecAcrossPartitions(rows, spec);
            partitionCounts[s] = partCount;
            for (int r = 0; r < rows.Count; r++)
            {
                outputGrid[r][s] = perRowValues[r];
            }
        }

        return new WindowEvaluationResult(outputCols, outputGrid, partitionCounts);
    }

    public IReadOnlyList<DbValue[]> AppendToRows(
        IReadOnlyList<DbValue[]> rows,
        IReadOnlyList<WindowFunctionSpec> specs)
    {
        WindowEvaluationResult result = EvaluateAll(rows, specs);
        DbValue[][] combined = new DbValue[rows.Count][];
        for (int r = 0; r < rows.Count; r++)
        {
            DbValue[] src = rows[r];
            DbValue[] win = result.WindowValues[r];
            DbValue[] merged = new DbValue[src.Length + win.Length];
            Array.Copy(src, 0, merged, 0, src.Length);
            Array.Copy(win, 0, merged, src.Length, win.Length);
            combined[r] = merged;
        }
        return combined;
    }

    public void ValidateSpec(WindowFunctionSpec spec, int knownColumnCount = -1)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (string.IsNullOrWhiteSpace(spec.OutputName))
        {
            throw new StrataStorageException("ST5152", "Window specification OutputName cannot be empty.");
        }

        IReadOnlyList<int> partCols = spec.PartitionBy ?? Array.Empty<int>();
        IReadOnlyList<WindowOrderKey> orderBy = spec.OrderBy ?? Array.Empty<WindowOrderKey>();

        if (knownColumnCount >= 0)
        {
            for (int i = 0; i < partCols.Count; i++)
            {
                if (partCols[i] < 0 || partCols[i] >= knownColumnCount)
                {
                    throw new StrataStorageException("ST5153", $"PARTITION BY column {partCols[i]} is out of range [0..{knownColumnCount - 1}].");
                }
            }
            for (int i = 0; i < orderBy.Count; i++)
            {
                if (orderBy[i].ColumnIndex < 0 || orderBy[i].ColumnIndex >= knownColumnCount)
                {
                    throw new StrataStorageException("ST5153", $"ORDER BY column {orderBy[i].ColumnIndex} is out of range [0..{knownColumnCount - 1}].");
                }
            }
        }

        bool requiresValueCol = RequiresValueColumn(spec.Kind);
        if (requiresValueCol)
        {
            if (spec.ValueColumnIndex < 0 || (knownColumnCount >= 0 && spec.ValueColumnIndex >= knownColumnCount))
            {
                throw new StrataStorageException("ST5153", $"Window function {spec.Kind} requires a valid ValueColumnIndex, got {spec.ValueColumnIndex}.");
            }
        }

        switch (spec.Kind)
        {
            case WindowFunctionKind.Ntile:
                if (spec.OffsetOrBucketOrNth <= 0)
                {
                    throw new StrataStorageException("ST5154", $"NTILE bucket count ({spec.OffsetOrBucketOrNth}) must be >= 1.");
                }
                break;
            case WindowFunctionKind.NthValue:
                if (spec.OffsetOrBucketOrNth <= 0)
                {
                    throw new StrataStorageException("ST5154", $"NTH_VALUE ordinal ({spec.OffsetOrBucketOrNth}) must be >= 1.");
                }
                break;
            case WindowFunctionKind.Lag:
            case WindowFunctionKind.Lead:
                if (spec.OffsetOrBucketOrNth < 0)
                {
                    throw new StrataStorageException("ST5154", $"{spec.Kind} offset ({spec.OffsetOrBucketOrNth}) cannot be negative.");
                }
                break;
        }

        if (spec.Frame is not null)
        {
            spec.Frame.Validate(orderBy.Count > 0, orderBy.Count);
        }

        if (TryMapAggregateKind(spec.Kind, out AggregateFunctionKind aggKind))
        {
            _accumulatorFactory.ValidateOptions(new AggregateAccumulatorOptions(
                aggKind,
                spec.ValueColumnType,
                spec.AggregateSeparator,
                spec.DistinctAggregate));
        }
    }

    private (DbValue[] Values, int PartitionCount) EvaluateSpecAcrossPartitions(
        IReadOnlyList<DbValue[]> rows,
        WindowFunctionSpec spec)
    {
        IReadOnlyList<int> partitionBy = spec.PartitionBy ?? Array.Empty<int>();
        IReadOnlyList<WindowOrderKey> orderBy = spec.OrderBy ?? Array.Empty<WindowOrderKey>();
        WindowFrameSpec effectiveFrame = spec.Frame ??
            (orderBy.Count > 0 ? WindowFrameSpec.DefaultWithOrderBy : WindowFrameSpec.DefaultWithoutOrderBy);
        effectiveFrame.Validate(orderBy.Count > 0, orderBy.Count);

        Dictionary<string, List<PartitionEntry>> partitions = new(StringComparer.Ordinal);
        List<string> partitionKeys = new();

        for (int i = 0; i < rows.Count; i++)
        {
            string key = WindowValueComparer.BuildPartitionSignature(rows[i], partitionBy);
            if (!partitions.TryGetValue(key, out List<PartitionEntry>? bucket))
            {
                bucket = new List<PartitionEntry>();
                partitions[key] = bucket;
                partitionKeys.Add(key);
            }
            bucket.Add(new PartitionEntry(i, rows[i]));
        }

        DbValue[] alignedResults = new DbValue[rows.Count];
        foreach (string key in partitionKeys)
        {
            List<PartitionEntry> entries = partitions[key];
            if (orderBy.Count > 0)
            {
                entries.Sort((a, b) =>
                {
                    int cmp = WindowValueComparer.CompareRows(a.Row, b.Row, orderBy);
                    return cmp != 0 ? cmp : a.OriginalIndex.CompareTo(b.OriginalIndex);
                });
            }

            EvaluatePartition(entries, spec, orderBy, effectiveFrame, alignedResults);
        }

        return (alignedResults, partitionKeys.Count);
    }

    private void EvaluatePartition(
        IReadOnlyList<PartitionEntry> entries,
        WindowFunctionSpec spec,
        IReadOnlyList<WindowOrderKey> orderBy,
        WindowFrameSpec frame,
        DbValue[] alignedResults)
    {
        DbValue[][] partitionRows = new DbValue[entries.Count][];
        for (int i = 0; i < entries.Count; i++)
        {
            partitionRows[i] = entries[i].Row;
        }

        if (TryMapAggregateKind(spec.Kind, out AggregateFunctionKind aggKind))
        {
            EvaluateAggregatePartition(entries, partitionRows, spec, orderBy, frame, aggKind, alignedResults);
            return;
        }

        PeerGroupRange[] peerGroups = WindowFrameSpec.ComputePeerGroups(partitionRows, orderBy);

        switch (spec.Kind)
        {
            case WindowFunctionKind.RowNumber:
                for (int i = 0; i < entries.Count; i++)
                {
                    alignedResults[entries[i].OriginalIndex] = DbValue.FromInt(i + 1L);
                }
                break;

            case WindowFunctionKind.Rank:
            case WindowFunctionKind.DenseRank:
            case WindowFunctionKind.PercentRank:
            case WindowFunctionKind.CumeDist:
                EvaluateRankingAndDistribution(entries, peerGroups, spec.Kind, alignedResults);
                break;

            case WindowFunctionKind.Ntile:
                EvaluateNtile(entries, spec.OffsetOrBucketOrNth, alignedResults);
                break;

            case WindowFunctionKind.Lag:
            case WindowFunctionKind.Lead:
                EvaluateLagLead(entries, partitionRows, spec, alignedResults);
                break;

            case WindowFunctionKind.FirstValue:
            case WindowFunctionKind.LastValue:
            case WindowFunctionKind.NthValue:
                EvaluateFrameNavigation(entries, partitionRows, spec, orderBy, frame, alignedResults);
                break;

            default:
                throw new StrataStorageException("ST5155", $"Unsupported window function kind: {spec.Kind}.");
        }
    }

    private static void EvaluateRankingAndDistribution(
        IReadOnlyList<PartitionEntry> entries,
        PeerGroupRange[] peerGroups,
        WindowFunctionKind kind,
        DbValue[] alignedResults)
    {
        int total = entries.Count;
        for (int g = 0; g < peerGroups.Length; g++)
        {
            PeerGroupRange group = peerGroups[g];
            long rank = group.StartInclusive + 1L;
            long denseRank = g + 1L;
            double percentRank = total <= 1 ? 0.0 : (double)(rank - 1L) / (total - 1L);
            double cumeDist = (double)(group.EndInclusive + 1L) / total;

            DbValue groupValue = kind switch
            {
                WindowFunctionKind.Rank => DbValue.FromInt(rank),
                WindowFunctionKind.DenseRank => DbValue.FromInt(denseRank),
                WindowFunctionKind.PercentRank => DbValue.FromReal(percentRank),
                WindowFunctionKind.CumeDist => DbValue.FromReal(cumeDist),
                _ => DbValue.Null(ColumnType.Int)
            };

            for (int idx = group.StartInclusive; idx <= group.EndInclusive; idx++)
            {
                alignedResults[entries[idx].OriginalIndex] = groupValue;
            }
        }
    }

    private static void EvaluateNtile(
        IReadOnlyList<PartitionEntry> entries,
        long bucketCount,
        DbValue[] alignedResults)
    {
        long total = entries.Count;
        long baseSize = total / bucketCount;
        long remainder = total % bucketCount;
        long threshold = remainder * (baseSize + 1L);

        for (int i = 0; i < entries.Count; i++)
        {
            long bucket = i < threshold
                ? (i / (baseSize + 1L)) + 1L
                : remainder + ((i - threshold) / baseSize) + 1L;
            alignedResults[entries[i].OriginalIndex] = DbValue.FromInt(bucket);
        }
    }

    private static void EvaluateLagLead(
        IReadOnlyList<PartitionEntry> entries,
        DbValue[][] partitionRows,
        WindowFunctionSpec spec,
        DbValue[] alignedResults)
    {
        int col = spec.ValueColumnIndex;
        bool isLag = spec.Kind == WindowFunctionKind.Lag;
        long offset = spec.OffsetOrBucketOrNth;
        DbValue fallback = spec.DefaultValue ?? DbValue.Null(spec.ValueColumnType);

        for (int i = 0; i < entries.Count; i++)
        {
            DbValue cell;
            if (offset == 0)
            {
                DbValue current = partitionRows[i][col];
                cell = spec.NullTreatment == WindowNullTreatment.IgnoreNulls && current.IsNull ? fallback : current;
            }
            else if (spec.NullTreatment == WindowNullTreatment.RespectNulls)
            {
                long target = isLag ? i - offset : i + offset;
                cell = target >= 0 && target < entries.Count ? partitionRows[(int)target][col] : fallback;
            }
            else
            {
                cell = FindNthNonNullOffset(partitionRows, i, col, offset, step: isLag ? -1 : 1) ?? fallback;
            }

            alignedResults[entries[i].OriginalIndex] = cell;
        }
    }

    private static DbValue? FindNthNonNullOffset(
        DbValue[][] partitionRows,
        int startIndex,
        int col,
        long targetSteps,
        int step)
    {
        long seen = 0;
        for (int idx = startIndex + step; idx >= 0 && idx < partitionRows.Length; idx += step)
        {
            DbValue val = partitionRows[idx][col];
            if (!val.IsNull)
            {
                seen++;
                if (seen == targetSteps)
                {
                    return val;
                }
            }
        }
        return null;
    }

    private static void EvaluateFrameNavigation(
        IReadOnlyList<PartitionEntry> entries,
        DbValue[][] partitionRows,
        WindowFunctionSpec spec,
        IReadOnlyList<WindowOrderKey> orderBy,
        WindowFrameSpec frame,
        DbValue[] alignedResults)
    {
        int col = spec.ValueColumnIndex;
        bool ignoreNulls = spec.NullTreatment == WindowNullTreatment.IgnoreNulls;

        for (int i = 0; i < entries.Count; i++)
        {
            WindowFrameResolution res = frame.ResolveFrame(partitionRows, i, orderBy);
            DbValue value = spec.Kind switch
            {
                WindowFunctionKind.FirstValue => SelectFirstValue(partitionRows, res.IncludedRowIndices, col, ignoreNulls, spec.ValueColumnType),
                WindowFunctionKind.LastValue => SelectLastValue(partitionRows, res.IncludedRowIndices, col, ignoreNulls, spec.ValueColumnType),
                WindowFunctionKind.NthValue => SelectNthValue(partitionRows, res.IncludedRowIndices, col, spec.OffsetOrBucketOrNth, ignoreNulls, spec.ValueColumnType),
                _ => DbValue.Null(spec.ValueColumnType)
            };
            alignedResults[entries[i].OriginalIndex] = value;
        }
    }

    private void EvaluateAggregatePartition(
        IReadOnlyList<PartitionEntry> entries,
        DbValue[][] partitionRows,
        WindowFunctionSpec spec,
        IReadOnlyList<WindowOrderKey> orderBy,
        WindowFrameSpec frame,
        AggregateFunctionKind aggKind,
        DbValue[] alignedResults)
    {
        AggregateAccumulatorOptions options = new(
            aggKind,
            spec.ValueColumnType,
            spec.AggregateSeparator,
            spec.DistinctAggregate);
        IAggregateAccumulator acc = _accumulatorFactory.Create(options);

        bool canSlide = acc.SupportsInverse && frame.Exclusion == WindowFrameExclusion.NoOthers;
        int activeStart = 0;
        int activeEnd = -1;

        for (int i = 0; i < entries.Count; i++)
        {
            WindowFrameResolution res = frame.ResolveFrame(partitionRows, i, orderBy);
            if (!canSlide)
            {
                acc.Reset();
                for (int k = 0; k < res.IncludedRowIndices.Count; k++)
                {
                    int rowIdx = res.IncludedRowIndices[k];
                    acc.Accumulate(ExtractAggregateInput(partitionRows[rowIdx], spec));
                }
                alignedResults[entries[i].OriginalIndex] = acc.GetResult();
                continue;
            }

            if (res.IsEmpty)
            {
                if (activeStart <= activeEnd)
                {
                    acc.Reset();
                    activeStart = 0;
                    activeEnd = -1;
                }
                alignedResults[entries[i].OriginalIndex] = acc.GetResult();
                continue;
            }

            int nextStart = res.StartIndexInclusive;
            int nextEnd = res.EndIndexInclusive;

            if (activeStart > activeEnd || nextStart < activeStart || nextEnd < activeEnd || nextStart > activeEnd)
            {
                acc.Reset();
                for (int k = nextStart; k <= nextEnd; k++)
                {
                    acc.Accumulate(ExtractAggregateInput(partitionRows[k], spec));
                }
                activeStart = nextStart;
                activeEnd = nextEnd;
            }
            else
            {
                while (activeEnd < nextEnd)
                {
                    activeEnd++;
                    acc.Accumulate(ExtractAggregateInput(partitionRows[activeEnd], spec));
                }
                while (activeStart < nextStart)
                {
                    _ = acc.TryRetract(ExtractAggregateInput(partitionRows[activeStart], spec));
                    activeStart++;
                }
            }

            alignedResults[entries[i].OriginalIndex] = acc.GetResult();
        }
    }

    private static DbValue ExtractAggregateInput(DbValue[] row, WindowFunctionSpec spec)
    {
        if (spec.Kind == WindowFunctionKind.CountStar)
        {
            return DbValue.FromInt(1L);
        }
        return row[spec.ValueColumnIndex];
    }

    private static DbValue SelectFirstValue(
        DbValue[][] partitionRows,
        IReadOnlyList<int> included,
        int col,
        bool ignoreNulls,
        ColumnType colType)
    {
        for (int i = 0; i < included.Count; i++)
        {
            DbValue candidate = partitionRows[included[i]][col];
            if (!ignoreNulls || !candidate.IsNull)
            {
                return candidate;
            }
        }
        return DbValue.Null(colType);
    }

    private static DbValue SelectLastValue(
        DbValue[][] partitionRows,
        IReadOnlyList<int> included,
        int col,
        bool ignoreNulls,
        ColumnType colType)
    {
        for (int i = included.Count - 1; i >= 0; i--)
        {
            DbValue candidate = partitionRows[included[i]][col];
            if (!ignoreNulls || !candidate.IsNull)
            {
                return candidate;
            }
        }
        return DbValue.Null(colType);
    }

    private static DbValue SelectNthValue(
        DbValue[][] partitionRows,
        IReadOnlyList<int> included,
        int col,
        long nthOneBased,
        bool ignoreNulls,
        ColumnType colType)
    {
        long seen = 0;
        for (int i = 0; i < included.Count; i++)
        {
            DbValue candidate = partitionRows[included[i]][col];
            if (ignoreNulls && candidate.IsNull)
            {
                continue;
            }
            seen++;
            if (seen == nthOneBased)
            {
                return candidate;
            }
        }
        return DbValue.Null(colType);
    }

    private static bool RequiresValueColumn(WindowFunctionKind kind) => kind switch
    {
        WindowFunctionKind.RowNumber or WindowFunctionKind.Rank or WindowFunctionKind.DenseRank or
        WindowFunctionKind.Ntile or WindowFunctionKind.PercentRank or WindowFunctionKind.CumeDist or
        WindowFunctionKind.CountStar => false,
        _ => true
    };

    private static bool TryMapAggregateKind(WindowFunctionKind kind, out AggregateFunctionKind aggKind)
    {
        aggKind = kind switch
        {
            WindowFunctionKind.CountStar => AggregateFunctionKind.CountStar,
            WindowFunctionKind.Count => AggregateFunctionKind.Count,
            WindowFunctionKind.Sum => AggregateFunctionKind.Sum,
            WindowFunctionKind.Avg => AggregateFunctionKind.Avg,
            WindowFunctionKind.Min => AggregateFunctionKind.Min,
            WindowFunctionKind.Max => AggregateFunctionKind.Max,
            WindowFunctionKind.BoolAnd => AggregateFunctionKind.BoolAnd,
            WindowFunctionKind.BoolOr => AggregateFunctionKind.BoolOr,
            WindowFunctionKind.StringAgg => AggregateFunctionKind.StringAgg,
            WindowFunctionKind.VariancePop => AggregateFunctionKind.VariancePop,
            WindowFunctionKind.VarianceSamp => AggregateFunctionKind.VarianceSamp,
            WindowFunctionKind.StdDevPop => AggregateFunctionKind.StdDevPop,
            WindowFunctionKind.StdDevSamp => AggregateFunctionKind.StdDevSamp,
            _ => default
        };
        return aggKind != default;
    }
}
