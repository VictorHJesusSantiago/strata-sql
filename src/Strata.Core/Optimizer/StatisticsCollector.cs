using System;
using System.Collections.Generic;
using Strata.Core.Catalog;
using Strata.Core.Engine;

namespace Strata.Core.Optimizer;

public sealed record ColumnHistogramBucket(
    long LowerBound,
    long UpperBound,
    long Frequency,
    long DistinctCount);

public sealed record TableAnalyticsSnapshot(
    string TableName,
    long TotalRows,
    long DistinctPrimaryKeys,
    IReadOnlyList<ColumnHistogramBucket> PrimaryKeyHistogram);

/// <summary>
/// Coletor de estatísticas e histogramas equi-largura para estimativa de seletividade
/// no otimizador baseado em custos.
/// </summary>
public static class StatisticsCollector
{
    public static TableAnalyticsSnapshot CollectForTable(
        StrataDatabase db,
        string tableName,
        int bucketCount = 8)
    {
        ArgumentNullException.ThrowIfNull(db);
        TableSchema schema = db.Catalog.GetTableOrThrow(tableName);
        IReadOnlyList<DbValue[]> rows = db.ScanTable(tableName);

        int pkIdx = -1;
        for (int i = 0; i < schema.Columns.Count; i++)
        {
            if (schema.Columns[i].IsPrimaryKey)
            {
                pkIdx = i;
                break;
            }
        }

        if (rows.Count == 0 || pkIdx < 0)
        {
            return new TableAnalyticsSnapshot(tableName, rows.Count, rows.Count, Array.Empty<ColumnHistogramBucket>());
        }

        List<long> keys = new(rows.Count);
        HashSet<long> distinct = new();
        long min = long.MaxValue;
        long max = long.MinValue;

        foreach (DbValue[] r in rows)
        {
            if (pkIdx < r.Length && !r[pkIdx].IsNull && r[pkIdx].Type == ColumnType.Int)
            {
                long k = r[pkIdx].IntValue;
                keys.Add(k);
                distinct.Add(k);
                if (k < min) min = k;
                if (k > max) max = k;
            }
        }

        List<ColumnHistogramBucket> buckets = BuildEquiWidthHistogram(keys, min, max, Math.Max(1, bucketCount));
        return new TableAnalyticsSnapshot(tableName, rows.Count, distinct.Count, buckets);
    }

    public static List<ColumnHistogramBucket> BuildEquiWidthHistogram(
        IReadOnlyList<long> values,
        long min,
        long max,
        int bucketCount)
    {
        if (values.Count == 0 || min > max)
        {
            return new List<ColumnHistogramBucket>();
        }

        long span = Math.Max(1L, max - min + 1);
        int actualBuckets = (int)Math.Min(bucketCount, span);
        long step = Math.Max(1L, (span + actualBuckets - 1) / actualBuckets);

        long[] freqs = new long[actualBuckets];
        HashSet<long>[] distinctSets = new HashSet<long>[actualBuckets];
        for (int i = 0; i < actualBuckets; i++)
        {
            distinctSets[i] = new HashSet<long>();
        }

        foreach (long v in values)
        {
            int idx = (int)Math.Min(actualBuckets - 1, Math.Max(0, (v - min) / step));
            freqs[idx] += 1;
            distinctSets[idx].Add(v);
        }

        List<ColumnHistogramBucket> result = new(actualBuckets);
        for (int i = 0; i < actualBuckets; i++)
        {
            long lo = min + i * step;
            long hi = i == actualBuckets - 1 ? max : Math.Min(max, lo + step - 1);
            result.Add(new ColumnHistogramBucket(lo, hi, freqs[i], distinctSets[i].Count));
        }
        return result;
    }

    public static double EstimateRangeSelectivity(IReadOnlyList<ColumnHistogramBucket> buckets, long minTarget, long maxTarget)
    {
        if (buckets.Count == 0 || minTarget > maxTarget)
        {
            return 0.1;
        }
        long total = 0;
        double matched = 0.0;
        foreach (ColumnHistogramBucket b in buckets)
        {
            total += b.Frequency;
            long overlapLo = Math.Max(minTarget, b.LowerBound);
            long overlapHi = Math.Min(maxTarget, b.UpperBound);
            if (overlapLo <= overlapHi)
            {
                double width = Math.Max(1.0, b.UpperBound - b.LowerBound + 1.0);
                double overlap = overlapHi - overlapLo + 1.0;
                matched += b.Frequency * (overlap / width);
            }
        }
        return total == 0 ? 0.1 : Math.Clamp(matched / total, 0.0001, 1.0);
    }
}
