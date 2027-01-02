using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.TimeSeries.Queries;

public sealed class TimeBucketGapFiller
{
    public enum AggregationMode
    {
        Average,
        Sum,
        Min,
        Max,
        First,
        Last,
        Count
    }

    public enum GapFillStrategy
    {
        Null,
        Zero,
        Constant
    }

    public readonly record struct RawPoint(long TimestampMs, double Value);

    public readonly record struct BucketPoint(
        long BucketTimestampMs,
        double? Value,
        bool IsGapFilled,
        int SampleCount);

    public readonly record struct GapSpan(
        long StartBucketMs,
        long EndBucketMs,
        int BucketCount);

    public sealed record GapFillOptions(
        long RangeStartMs,
        long RangeEndMs,
        long BucketWidthMs,
        long OriginMs = 0,
        AggregationMode Aggregation = AggregationMode.Average,
        GapFillStrategy Strategy = GapFillStrategy.Null,
        double ConstantFillValue = 0.0);

    public sealed record GapFillResult(
        IReadOnlyList<BucketPoint> Buckets,
        int ObservedBucketCount,
        int FilledBucketCount,
        int TotalInputPoints,
        int OutOfRangePointCount);

    private sealed class BucketAccumulator
    {
        public double Sum { get; private set; }
        public double Min { get; private set; } = double.PositiveInfinity;
        public double Max { get; private set; } = double.NegativeInfinity;
        public double First { get; private set; }
        public double Last { get; private set; }
        public long FirstTimestampMs { get; private set; } = long.MaxValue;
        public long LastTimestampMs { get; private set; } = long.MinValue;
        public int Count { get; private set; }

        public void Add(long timestampMs, double value)
        {
            Sum += value;
            if (value < Min)
            {
                Min = value;
            }

            if (value > Max)
            {
                Max = value;
            }

            if (Count == 0 || timestampMs < FirstTimestampMs)
            {
                FirstTimestampMs = timestampMs;
                First = value;
            }

            if (Count == 0 || timestampMs >= LastTimestampMs)
            {
                LastTimestampMs = timestampMs;
                Last = value;
            }

            Count++;
        }

        public double Resolve(AggregationMode mode)
        {
            return mode switch
            {
                AggregationMode.Average => Sum / Count,
                AggregationMode.Sum => Sum,
                AggregationMode.Min => Min,
                AggregationMode.Max => Max,
                AggregationMode.First => First,
                AggregationMode.Last => Last,
                AggregationMode.Count => Count,
                _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported aggregation mode.")
            };
        }
    }

    public static long AlignToBucket(long timestampMs, long bucketWidthMs, long originMs = 0)
    {
        if (bucketWidthMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bucketWidthMs), "Bucket width must be positive.");
        }

        long delta = timestampMs - originMs;
        long remainder = delta % bucketWidthMs;
        if (remainder < 0)
        {
            remainder += bucketWidthMs;
        }

        return timestampMs - remainder;
    }

    public GapFillResult FillGaps(IReadOnlyList<RawPoint> points, GapFillOptions options)
    {
        ArgumentNullException.ThrowIfNull(points);
        ArgumentNullException.ThrowIfNull(options);
        ValidateOptions(options);

        long alignedStart = AlignToBucket(options.RangeStartMs, options.BucketWidthMs, options.OriginMs);
        long alignedEnd = AlignToBucket(options.RangeEndMs, options.BucketWidthMs, options.OriginMs);
        long bucketCountLong = ((alignedEnd - alignedStart) / options.BucketWidthMs) + 1;
        if (bucketCountLong > int.MaxValue)
        {
            throw new ArgumentException("Requested bucket range exceeds maximum supported size.", nameof(options));
        }

        Dictionary<long, BucketAccumulator> accumulators = new();
        int outOfRangeCount = 0;

        for (int i = 0; i < points.Count; i++)
        {
            RawPoint point = points[i];
            if (!double.IsFinite(point.Value))
            {
                throw new ArgumentException($"Point at index {i} contains a non-finite value.", nameof(points));
            }

            long bucketTs = AlignToBucket(point.TimestampMs, options.BucketWidthMs, options.OriginMs);
            if (bucketTs < alignedStart || bucketTs > alignedEnd)
            {
                outOfRangeCount++;
                continue;
            }

            if (!accumulators.TryGetValue(bucketTs, out BucketAccumulator? accumulator))
            {
                accumulator = new BucketAccumulator();
                accumulators[bucketTs] = accumulator;
            }

            accumulator.Add(point.TimestampMs, point.Value);
        }

        int totalBuckets = (int)bucketCountLong;
        List<BucketPoint> result = new(totalBuckets);
        int observedCount = 0;
        int filledCount = 0;
        double? gapValue = ResolveGapFillValue(options);

        for (long current = alignedStart; current <= alignedEnd; current += options.BucketWidthMs)
        {
            if (accumulators.TryGetValue(current, out BucketAccumulator? accumulator))
            {
                double aggregated = accumulator.Resolve(options.Aggregation);
                result.Add(new BucketPoint(current, aggregated, false, accumulator.Count));
                observedCount++;
            }
            else
            {
                result.Add(new BucketPoint(current, gapValue, true, 0));
                filledCount++;
            }

            if (current > alignedEnd - options.BucketWidthMs)
            {
                break;
            }
        }

        return new GapFillResult(result, observedCount, filledCount, points.Count, outOfRangeCount);
    }

    public IReadOnlyList<GapSpan> FindGapRanges(IReadOnlyList<BucketPoint> buckets)
    {
        ArgumentNullException.ThrowIfNull(buckets);
        List<GapSpan> spans = new();
        int i = 0;

        while (i < buckets.Count)
        {
            if (!buckets[i].IsGapFilled)
            {
                i++;
                continue;
            }

            long start = buckets[i].BucketTimestampMs;
            int count = 0;
            while (i < buckets.Count && buckets[i].IsGapFilled)
            {
                count++;
                i++;
            }

            long end = buckets[i - 1].BucketTimestampMs;
            spans.Add(new GapSpan(start, end, count));
        }

        return spans;
    }

    public double ComputeBucketCoverage(IReadOnlyList<BucketPoint> buckets)
    {
        ArgumentNullException.ThrowIfNull(buckets);
        if (buckets.Count == 0)
        {
            return 0.0;
        }

        int observed = buckets.Count(b => !b.IsGapFilled);
        return (double)observed / buckets.Count;
    }

    public IReadOnlyList<BucketPoint> FilterByRange(
        IReadOnlyList<BucketPoint> buckets,
        long startTimestampMs,
        long endTimestampMs)
    {
        ArgumentNullException.ThrowIfNull(buckets);
        if (endTimestampMs < startTimestampMs)
        {
            throw new ArgumentException("End timestamp must be greater than or equal to start timestamp.", nameof(endTimestampMs));
        }

        return buckets
            .Where(b => b.BucketTimestampMs >= startTimestampMs && b.BucketTimestampMs <= endTimestampMs)
            .ToList();
    }

    private static void ValidateOptions(GapFillOptions options)
    {
        if (options.BucketWidthMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Bucket width must be positive.");
        }

        if (options.RangeEndMs < options.RangeStartMs)
        {
            throw new ArgumentException("Range end must be greater than or equal to range start.", nameof(options));
        }

        if (options.Strategy == GapFillStrategy.Constant && !double.IsFinite(options.ConstantFillValue))
        {
            throw new ArgumentException("Constant fill value must be finite.", nameof(options));
        }
    }

    private static double? ResolveGapFillValue(GapFillOptions options)
    {
        return options.Strategy switch
        {
            GapFillStrategy.Null => null,
            GapFillStrategy.Zero => 0.0,
            GapFillStrategy.Constant => options.ConstantFillValue,
            _ => throw new ArgumentOutOfRangeException(nameof(options), options.Strategy, "Unsupported gap fill strategy.")
        };
    }
}
