using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Optimizer.Stats;

public sealed record EquiDepthBucket(
    int BucketIndex,
    double LowerBound,
    double UpperBound,
    long RowCount,
    long DistinctCount,
    double CumulativeFraction,
    bool IsHighFrequency);

public sealed class EquiDepthHistogram
{
    public string ColumnName { get; }
    public long TotalRows { get; }
    public long NonNullRows { get; }
    public long NullCount { get; }
    public double GlobalMin { get; }
    public double GlobalMax { get; }
    public long GlobalDistinctCount { get; }
    public IReadOnlyList<EquiDepthBucket> Buckets { get; }

    public double NullFraction => TotalRows == 0 ? 0.0 : (double)NullCount / TotalRows;

    internal EquiDepthHistogram(
        string columnName,
        long nonNullRows,
        long nullCount,
        double globalMin,
        double globalMax,
        long globalDistinctCount,
        IReadOnlyList<EquiDepthBucket> buckets)
    {
        ColumnName = columnName;
        NonNullRows = nonNullRows;
        NullCount = nullCount;
        TotalRows = nonNullRows + nullCount;
        GlobalMin = globalMin;
        GlobalMax = globalMax;
        GlobalDistinctCount = globalDistinctCount;
        Buckets = buckets;
    }

    public int GetBucketForValue(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value) || Buckets.Count == 0)
        {
            return -1;
        }

        if (value < GlobalMin || value > GlobalMax)
        {
            return -1;
        }

        int low = 0;
        int high = Buckets.Count - 1;
        while (low <= high)
        {
            int mid = low + ((high - low) / 2);
            EquiDepthBucket bucket = Buckets[mid];
            if (value < bucket.LowerBound)
            {
                high = mid - 1;
            }
            else if (value > bucket.UpperBound)
            {
                low = mid + 1;
            }
            else
            {
                return mid;
            }
        }

        return -1;
    }

    public double EstimateEqualitySelectivity(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            throw new ArgumentOutOfRangeException(nameof(value), "Value must be finite.");
        }

        if (TotalRows == 0 || Buckets.Count == 0 || value < GlobalMin || value > GlobalMax)
        {
            return 0.0;
        }

        double matchedRows = 0.0;
        for (int i = 0; i < Buckets.Count; i++)
        {
            EquiDepthBucket bucket = Buckets[i];
            if (value >= bucket.LowerBound && value <= bucket.UpperBound)
            {
                if (bucket.DistinctCount <= 1 || bucket.LowerBound == bucket.UpperBound)
                {
                    matchedRows += bucket.RowCount;
                }
                else
                {
                    matchedRows += (double)bucket.RowCount / bucket.DistinctCount;
                }
            }
        }

        return Math.Clamp(matchedRows / TotalRows, 0.0, 1.0);
    }

    public double EstimateRangeSelectivity(
        double? lower,
        bool lowerInclusive,
        double? upper,
        bool upperInclusive)
    {
        if (lower.HasValue && (double.IsNaN(lower.Value) || double.IsInfinity(lower.Value)))
        {
            throw new ArgumentOutOfRangeException(nameof(lower), "Lower bound must be finite.");
        }

        if (upper.HasValue && (double.IsNaN(upper.Value) || double.IsInfinity(upper.Value)))
        {
            throw new ArgumentOutOfRangeException(nameof(upper), "Upper bound must be finite.");
        }

        if (TotalRows == 0 || Buckets.Count == 0)
        {
            return 0.0;
        }

        double effectiveLow = lower ?? double.NegativeInfinity;
        double effectiveHigh = upper ?? double.PositiveInfinity;
        if (effectiveLow > effectiveHigh)
        {
            return 0.0;
        }

        if (effectiveLow == effectiveHigh)
        {
            return lowerInclusive && upperInclusive ? EstimateEqualitySelectivity(effectiveLow) : 0.0;
        }

        double matchedRows = 0.0;
        for (int i = 0; i < Buckets.Count; i++)
        {
            EquiDepthBucket bucket = Buckets[i];
            if (bucket.UpperBound < effectiveLow || bucket.LowerBound > effectiveHigh)
            {
                continue;
            }

            if (bucket.LowerBound == bucket.UpperBound)
            {
                bool aboveLow = bucket.LowerBound > effectiveLow || (lowerInclusive && bucket.LowerBound == effectiveLow);
                bool belowHigh = bucket.UpperBound < effectiveHigh || (upperInclusive && bucket.UpperBound == effectiveHigh);
                if (aboveLow && belowHigh)
                {
                    matchedRows += bucket.RowCount;
                }

                continue;
            }

            double overlapLow = Math.Max(bucket.LowerBound, effectiveLow);
            double overlapHigh = Math.Min(bucket.UpperBound, effectiveHigh);
            if (overlapLow >= overlapHigh)
            {
                if (overlapLow == overlapHigh)
                {
                    bool includePoint = (overlapLow == effectiveLow ? lowerInclusive : true)
                        && (overlapHigh == effectiveHigh ? upperInclusive : true);
                    if (includePoint && bucket.DistinctCount > 0)
                    {
                        matchedRows += (double)bucket.RowCount / bucket.DistinctCount;
                    }
                }

                continue;
            }

            double width = bucket.UpperBound - bucket.LowerBound;
            double fraction = Math.Clamp((overlapHigh - overlapLow) / width, 0.0, 1.0);
            matchedRows += bucket.RowCount * fraction;
        }

        return Math.Clamp(matchedRows / TotalRows, 0.0, 1.0);
    }

    public double EstimatePercentile(double percentile)
    {
        if (double.IsNaN(percentile) || percentile < 0.0 || percentile > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(percentile), "Percentile must be between 0.0 and 1.0.");
        }

        if (Buckets.Count == 0)
        {
            throw new InvalidOperationException("Cannot compute percentile on an empty histogram.");
        }

        if (percentile == 0.0)
        {
            return GlobalMin;
        }

        if (percentile == 1.0)
        {
            return GlobalMax;
        }

        double previousFraction = 0.0;
        for (int i = 0; i < Buckets.Count; i++)
        {
            EquiDepthBucket bucket = Buckets[i];
            if (percentile <= bucket.CumulativeFraction)
            {
                double span = bucket.CumulativeFraction - previousFraction;
                if (span <= 0.0 || bucket.LowerBound == bucket.UpperBound)
                {
                    return bucket.LowerBound;
                }

                double ratio = (percentile - previousFraction) / span;
                return bucket.LowerBound + (ratio * (bucket.UpperBound - bucket.LowerBound));
            }

            previousFraction = bucket.CumulativeFraction;
        }

        return GlobalMax;
    }
}

public static class EquiDepthHistogramBuilder
{
    public static EquiDepthHistogram Build(
        string columnName,
        IReadOnlyList<double> values,
        int targetBucketCount,
        long nullCount = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(columnName);
        ArgumentNullException.ThrowIfNull(values);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(targetBucketCount);
        ArgumentOutOfRangeException.ThrowIfNegative(nullCount);

        if (values.Count == 0)
        {
            return new EquiDepthHistogram(
                columnName,
                0,
                nullCount,
                double.NaN,
                double.NaN,
                0,
                Array.Empty<EquiDepthBucket>());
        }

        double[] sorted = new double[values.Count];
        for (int i = 0; i < values.Count; i++)
        {
            double v = values[i];
            if (double.IsNaN(v) || double.IsInfinity(v))
            {
                throw new ArgumentException("Histogram input values must all be finite numbers.", nameof(values));
            }

            sorted[i] = v;
        }

        Array.Sort(sorted);
        double globalMin = sorted[0];
        double globalMax = sorted[^1];
        long globalDistinct = CountDistinctSorted(sorted);

        List<EquiDepthBucket> buckets = new(targetBucketCount);
        double targetHeight = (double)sorted.Length / targetBucketCount;
        int start = 0;
        long cumulativeRows = 0;

        while (start < sorted.Length)
        {
            double current = sorted[start];
            int runEnd = start + 1;
            while (runEnd < sorted.Length && sorted[runEnd] == current)
            {
                runEnd++;
            }

            int runLength = runEnd - start;
            if (runLength > targetHeight && sorted.Length > 1)
            {
                cumulativeRows += runLength;
                buckets.Add(new EquiDepthBucket(
                    buckets.Count,
                    current,
                    current,
                    runLength,
                    1,
                    (double)cumulativeRows / sorted.Length,
                    IsHighFrequency: true));
                start = runEnd;
                continue;
            }

            int remainingBuckets = Math.Max(1, targetBucketCount - buckets.Count);
            int remainingRows = sorted.Length - start;
            int chunkSize = remainingBuckets == 1
                ? remainingRows
                : (int)Math.Ceiling((double)remainingRows / remainingBuckets);
            int end = Math.Min(sorted.Length, start + Math.Max(1, chunkSize));

            while (end < sorted.Length && sorted[end] == sorted[end - 1])
            {
                end++;
            }

            long bucketCount = end - start;
            long distinctInBucket = CountDistinctSortedRange(sorted, start, end);
            cumulativeRows += bucketCount;
            buckets.Add(new EquiDepthBucket(
                buckets.Count,
                sorted[start],
                sorted[end - 1],
                bucketCount,
                distinctInBucket,
                (double)cumulativeRows / sorted.Length,
                IsHighFrequency: false));
            start = end;
        }

        return new EquiDepthHistogram(
            columnName,
            sorted.Length,
            nullCount,
            globalMin,
            globalMax,
            globalDistinct,
            buckets);
    }

    public static EquiDepthHistogram BuildFromNullable(
        string columnName,
        IReadOnlyList<double?> values,
        int targetBucketCount)
    {
        ArgumentNullException.ThrowIfNull(values);
        List<double> nonNull = new(values.Count);
        long nullCount = 0;

        for (int i = 0; i < values.Count; i++)
        {
            double? v = values[i];
            if (v.HasValue)
            {
                nonNull.Add(v.Value);
            }
            else
            {
                nullCount++;
            }
        }

        return Build(columnName, nonNull, targetBucketCount, nullCount);
    }

    public static EquiDepthHistogram BuildFromLongs(
        string columnName,
        IReadOnlyList<long> values,
        int targetBucketCount,
        long nullCount = 0)
    {
        ArgumentNullException.ThrowIfNull(values);
        double[] converted = values.Select(v => (double)v).ToArray();
        return Build(columnName, converted, targetBucketCount, nullCount);
    }

    private static long CountDistinctSorted(double[] sorted)
    {
        return CountDistinctSortedRange(sorted, 0, sorted.Length);
    }

    private static long CountDistinctSortedRange(double[] sorted, int start, int end)
    {
        if (end <= start)
        {
            return 0;
        }

        long count = 1;
        double prev = sorted[start];
        for (int i = start + 1; i < end; i++)
        {
            if (sorted[i] != prev)
            {
                count++;
                prev = sorted[i];
            }
        }

        return count;
    }
}
