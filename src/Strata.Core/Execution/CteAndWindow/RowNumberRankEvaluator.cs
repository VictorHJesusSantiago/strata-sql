using System;
using System.Collections.Generic;

namespace Strata.Core.Execution.CteAndWindow;

public enum RankingFunctionKind
{
    RowNumber,
    Rank,
    DenseRank,
    Ntile,
    PercentRank,
    CumeDist
}

public sealed class RowNumberRankEvaluator
{
    private readonly WindowPartitionSorter _sorter;

    public RowNumberRankEvaluator(WindowPartitionSorter? sorter = null)
    {
        _sorter = sorter ?? new WindowPartitionSorter();
    }

    public IReadOnlyList<object?[]> Evaluate(
        IReadOnlyList<object?[]> rows,
        IReadOnlyList<int> partitionColumns,
        IReadOnlyList<WindowSortKey> sortKeys,
        RankingFunctionKind kind,
        int ntileBuckets = 0,
        bool restoreOriginalOrder = true)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (rows.Count == 0)
        {
            return Array.Empty<object?[]>();
        }

        var partitions = _sorter.PartitionAndSort(rows, partitionColumns, sortKeys);
        var output = new object?[rows.Count][];
        int sequentialCursor = 0;

        foreach (var partition in partitions)
        {
            IReadOnlyList<object> scores = kind switch
            {
                RankingFunctionKind.RowNumber => EvaluateRowNumber(partition),
                RankingFunctionKind.Rank => EvaluateRank(partition, sortKeys),
                RankingFunctionKind.DenseRank => EvaluateDenseRank(partition, sortKeys),
                RankingFunctionKind.Ntile => EvaluateNtile(partition, ntileBuckets),
                RankingFunctionKind.PercentRank => EvaluatePercentRank(partition, sortKeys),
                RankingFunctionKind.CumeDist => EvaluateCumeDist(partition, sortKeys),
                _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported ranking function.")
            };

            for (var i = 0; i < partition.Rows.Count; i++)
            {
                var augmented = AppendColumn(partition.Rows[i], scores[i]);
                if (restoreOriginalOrder)
                {
                    output[partition.OriginalIndices[i]] = augmented;
                }
                else
                {
                    output[sequentialCursor++] = augmented;
                }
            }
        }

        return output;
    }

    public static IReadOnlyList<object> EvaluateRowNumber(WindowPartition partition)
    {
        ArgumentNullException.ThrowIfNull(partition);
        var values = new object[partition.Rows.Count];
        for (var i = 0; i < partition.Rows.Count; i++)
        {
            values[i] = (long)(i + 1);
        }

        return values;
    }

    public static IReadOnlyList<object> EvaluateRank(
        WindowPartition partition,
        IReadOnlyList<WindowSortKey> sortKeys)
    {
        ArgumentNullException.ThrowIfNull(partition);
        ArgumentNullException.ThrowIfNull(sortKeys);
        var count = partition.Rows.Count;
        var values = new object[count];
        long currentRank = 1;

        for (var i = 0; i < count; i++)
        {
            if (i > 0 && !WindowPartitionSorter.ArePeerRows(partition.Rows[i - 1], partition.Rows[i], sortKeys))
            {
                currentRank = i + 1;
            }

            values[i] = currentRank;
        }

        return values;
    }

    public static IReadOnlyList<object> EvaluateDenseRank(
        WindowPartition partition,
        IReadOnlyList<WindowSortKey> sortKeys)
    {
        ArgumentNullException.ThrowIfNull(partition);
        ArgumentNullException.ThrowIfNull(sortKeys);
        var count = partition.Rows.Count;
        var values = new object[count];
        long currentRank = 1;

        for (var i = 0; i < count; i++)
        {
            if (i > 0 && !WindowPartitionSorter.ArePeerRows(partition.Rows[i - 1], partition.Rows[i], sortKeys))
            {
                currentRank++;
            }

            values[i] = currentRank;
        }

        return values;
    }

    public static IReadOnlyList<object> EvaluateNtile(WindowPartition partition, int bucketCount)
    {
        ArgumentNullException.ThrowIfNull(partition);
        if (bucketCount <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(bucketCount),
                "NTILE bucket count must be a positive integer.");
        }

        var count = partition.Rows.Count;
        var values = new object[count];
        if (count == 0)
        {
            return values;
        }

        int baseSize = count / bucketCount;
        int remainder = count % bucketCount;
        int rowIndex = 0;

        for (int bucket = 1; bucket <= bucketCount && rowIndex < count; bucket++)
        {
            int thisBucketSize = baseSize + (bucket <= remainder ? 1 : 0);
            for (int k = 0; k < thisBucketSize && rowIndex < count; k++)
            {
                values[rowIndex++] = (long)bucket;
            }
        }

        return values;
    }

    public static IReadOnlyList<object> EvaluatePercentRank(
        WindowPartition partition,
        IReadOnlyList<WindowSortKey> sortKeys)
    {
        ArgumentNullException.ThrowIfNull(partition);
        ArgumentNullException.ThrowIfNull(sortKeys);
        var count = partition.Rows.Count;
        var values = new object[count];
        if (count == 0)
        {
            return values;
        }

        if (count == 1)
        {
            values[0] = 0.0;
            return values;
        }

        var ranks = EvaluateRank(partition, sortKeys);
        double denominator = count - 1;
        for (var i = 0; i < count; i++)
        {
            long rank = (long)ranks[i];
            values[i] = (rank - 1) / denominator;
        }

        return values;
    }

    public static IReadOnlyList<object> EvaluateCumeDist(
        WindowPartition partition,
        IReadOnlyList<WindowSortKey> sortKeys)
    {
        ArgumentNullException.ThrowIfNull(partition);
        ArgumentNullException.ThrowIfNull(sortKeys);
        var count = partition.Rows.Count;
        var values = new object[count];
        int groupStart = 0;

        while (groupStart < count)
        {
            int groupEnd = groupStart;
            while (groupEnd + 1 < count &&
                   WindowPartitionSorter.ArePeerRows(partition.Rows[groupStart], partition.Rows[groupEnd + 1], sortKeys))
            {
                groupEnd++;
            }

            double cumeDist = (groupEnd + 1) / (double)count;
            for (var i = groupStart; i <= groupEnd; i++)
            {
                values[i] = cumeDist;
            }

            groupStart = groupEnd + 1;
        }

        return values;
    }

    public static object?[] AppendColumn(object?[] row, object? value)
    {
        ArgumentNullException.ThrowIfNull(row);
        var copy = new object?[row.Length + 1];
        Array.Copy(row, copy, row.Length);
        copy[row.Length] = value;
        return copy;
    }
}
