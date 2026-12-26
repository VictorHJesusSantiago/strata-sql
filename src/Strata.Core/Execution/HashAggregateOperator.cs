using System;
using System.Collections.Generic;
using Strata.Core.Engine;

namespace Strata.Core.Execution;

public enum AggregateKind
{
    Count,
    Sum,
    Min,
    Max,
    Avg
}

public sealed record AggregateRequest(
    string OutputName,
    AggregateKind Kind,
    int ColumnIndex);

/// <summary>
/// Operador físico de agregação por hash (GROUP BY) calculando COUNT, SUM, MIN, MAX e AVG
/// em uma única passada sobre as linhas de entrada.
/// </summary>
public static class HashAggregateOperator
{
    private sealed class GroupAccumulator
    {
        public DbValue[] GroupKeys { get; }
        public long RowCount { get; set; }
        public long[] Sums { get; }
        public long[] Mins { get; }
        public long[] Maxs { get; }
        public long[] NonNullCounts { get; }

        public GroupAccumulator(DbValue[] keys, int metricCount)
        {
            GroupKeys = keys;
            Sums = new long[metricCount];
            Mins = new long[metricCount];
            Maxs = new long[metricCount];
            NonNullCounts = new long[metricCount];
            Array.Fill(Mins, long.MaxValue);
            Array.Fill(Maxs, long.MinValue);
        }
    }

    public static IReadOnlyList<DbValue[]> Aggregate(
        IReadOnlyList<DbValue[]> rows,
        IReadOnlyList<int> groupColumnIndices,
        IReadOnlyList<AggregateRequest> aggregates)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(groupColumnIndices);
        ArgumentNullException.ThrowIfNull(aggregates);

        Dictionary<string, GroupAccumulator> buckets = new(StringComparer.Ordinal);
        List<string> insertionOrder = new();

        if (rows.Count == 0 && groupColumnIndices.Count == 0)
        {
            GroupAccumulator emptyBucket = new(Array.Empty<DbValue>(), aggregates.Count);
            return new[] { BuildOutputRow(emptyBucket, aggregates) };
        }

        foreach (DbValue[] row in rows)
        {
            DbValue[] keys = new DbValue[groupColumnIndices.Count];
            for (int k = 0; k < groupColumnIndices.Count; k++)
            {
                keys[k] = row[groupColumnIndices[k]];
            }
            string signature = BuildGroupSignature(keys);
            if (!buckets.TryGetValue(signature, out GroupAccumulator? acc))
            {
                acc = new GroupAccumulator(keys, aggregates.Count);
                buckets[signature] = acc;
                insertionOrder.Add(signature);
            }

            acc.RowCount += 1;
            for (int m = 0; m < aggregates.Count; m++)
            {
                AggregateRequest req = aggregates[m];
                if (req.ColumnIndex < 0 || req.ColumnIndex >= row.Length)
                {
                    continue;
                }
                DbValue cell = row[req.ColumnIndex];
                if (cell.IsNull)
                {
                    continue;
                }

                long val = cell.IntValue;
                acc.NonNullCounts[m] += 1;
                acc.Sums[m] += val;
                if (val < acc.Mins[m]) acc.Mins[m] = val;
                if (val > acc.Maxs[m]) acc.Maxs[m] = val;
            }
        }

        List<DbValue[]> results = new(insertionOrder.Count);
        foreach (string sig in insertionOrder)
        {
            results.Add(BuildOutputRow(buckets[sig], aggregates));
        }
        return results;
    }

    private static DbValue[] BuildOutputRow(GroupAccumulator acc, IReadOnlyList<AggregateRequest> aggregates)
    {
        DbValue[] outRow = new DbValue[acc.GroupKeys.Length + aggregates.Count];
        acc.GroupKeys.CopyTo(outRow, 0);

        for (int m = 0; m < aggregates.Count; m++)
        {
            AggregateRequest req = aggregates[m];
            int dest = acc.GroupKeys.Length + m;
            outRow[dest] = req.Kind switch
            {
                AggregateKind.Count => DbValue.FromInt(acc.RowCount),
                AggregateKind.Sum => DbValue.FromInt(acc.Sums[m]),
                AggregateKind.Min => acc.NonNullCounts[m] == 0 ? DbValue.Null(Catalog.ColumnType.Int) : DbValue.FromInt(acc.Mins[m]),
                AggregateKind.Max => acc.NonNullCounts[m] == 0 ? DbValue.Null(Catalog.ColumnType.Int) : DbValue.FromInt(acc.Maxs[m]),
                AggregateKind.Avg => acc.NonNullCounts[m] == 0 ? DbValue.FromReal(0.0) : DbValue.FromReal((double)acc.Sums[m] / acc.NonNullCounts[m]),
                _ => DbValue.FromInt(0)
            };
        }
        return outRow;
    }

    private static string BuildGroupSignature(DbValue[] keys)
    {
        if (keys.Length == 0)
        {
            return "__ALL__";
        }
        string[] parts = new string[keys.Length];
        for (int i = 0; i < keys.Length; i++)
        {
            parts[i] = keys[i].IsNull ? "<NULL>" : $"{(int)keys[i].Type}:{keys[i].FormatDisplay()}";
        }
        return string.Join("|", parts);
    }
}
