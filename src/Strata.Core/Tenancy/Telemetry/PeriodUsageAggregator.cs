using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Tenancy.Telemetry;

public enum AggregationPeriod
{
    Minute = 0,
    Hour = 1,
    Day = 2
}

public sealed record UsageDataPoint(
    string TenantId,
    DateTimeOffset TimestampUtc,
    double CpuSeconds,
    double MemoryMb,
    long QueriesExecuted,
    long BytesScanned);

public sealed record PeriodBucket(
    string TenantId,
    AggregationPeriod Period,
    DateTimeOffset BucketStartUtc,
    DateTimeOffset BucketEndUtc,
    int SampleCount,
    double TotalCpuSeconds,
    double PeakMemoryMb,
    double AverageMemoryMb,
    long TotalQueriesExecuted,
    long TotalBytesScanned,
    double QueriesPerSecond);

public sealed record PeriodComparison(
    PeriodBucket Current,
    PeriodBucket Previous,
    double CpuDeltaPercent,
    double QueryDeltaPercent,
    double BytesDeltaPercent);

public sealed class PeriodUsageAggregator
{
    private readonly record struct BucketKey(string TenantId, AggregationPeriod Period, DateTimeOffset BucketStartUtc);

    private sealed class BucketState
    {
        public int SampleCount;
        public double TotalCpuSeconds;
        public double SumMemoryMb;
        public double PeakMemoryMb;
        public long TotalQueriesExecuted;
        public long TotalBytesScanned;

        public void Add(UsageDataPoint point)
        {
            SampleCount++;
            TotalCpuSeconds += point.CpuSeconds;
            SumMemoryMb += point.MemoryMb;
            if (point.MemoryMb > PeakMemoryMb)
            {
                PeakMemoryMb = point.MemoryMb;
            }

            TotalQueriesExecuted = checked(TotalQueriesExecuted + point.QueriesExecuted);
            TotalBytesScanned = checked(TotalBytesScanned + point.BytesScanned);
        }

        public PeriodBucket ToBucket(string tenantId, AggregationPeriod period, DateTimeOffset startUtc)
        {
            TimeSpan duration = GetBucketDuration(period);
            double avgMemory = SampleCount == 0 ? 0.0 : SumMemoryMb / SampleCount;
            double qps = TotalQueriesExecuted / duration.TotalSeconds;

            return new PeriodBucket(
                tenantId,
                period,
                startUtc,
                startUtc.Add(duration),
                SampleCount,
                TotalCpuSeconds,
                PeakMemoryMb,
                avgMemory,
                TotalQueriesExecuted,
                TotalBytesScanned,
                qps);
        }
    }

    private readonly object _sync = new();
    private readonly Dictionary<BucketKey, BucketState> _buckets = new();

    public static TimeSpan GetBucketDuration(AggregationPeriod period)
    {
        return period switch
        {
            AggregationPeriod.Minute => TimeSpan.FromMinutes(1),
            AggregationPeriod.Hour => TimeSpan.FromHours(1),
            AggregationPeriod.Day => TimeSpan.FromDays(1),
            _ => throw new ArgumentOutOfRangeException(nameof(period), period, "Unsupported aggregation period.")
        };
    }

    public static DateTimeOffset AlignBucketStart(DateTimeOffset timestampUtc, AggregationPeriod period)
    {
        DateTimeOffset utc = timestampUtc.ToUniversalTime();
        return period switch
        {
            AggregationPeriod.Minute => new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, utc.Minute, 0, TimeSpan.Zero),
            AggregationPeriod.Hour => new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, TimeSpan.Zero),
            AggregationPeriod.Day => new DateTimeOffset(utc.Year, utc.Month, utc.Day, 0, 0, 0, TimeSpan.Zero),
            _ => throw new ArgumentOutOfRangeException(nameof(period), period, "Unsupported aggregation period.")
        };
    }

    public PeriodBucket Ingest(UsageDataPoint dataPoint)
    {
        ArgumentNullException.ThrowIfNull(dataPoint);
        ValidateDataPoint(dataPoint);

        lock (_sync)
        {
            BucketState? minuteState = null;
            DateTimeOffset minuteStart = default;

            foreach (AggregationPeriod period in Enum.GetValues<AggregationPeriod>())
            {
                DateTimeOffset start = AlignBucketStart(dataPoint.TimestampUtc, period);
                BucketKey key = new(dataPoint.TenantId, period, start);
                if (!_buckets.TryGetValue(key, out BucketState? state))
                {
                    state = new BucketState();
                    _buckets[key] = state;
                }

                state.Add(dataPoint);
                if (period == AggregationPeriod.Minute)
                {
                    minuteState = state;
                    minuteStart = start;
                }
            }

            return minuteState!.ToBucket(dataPoint.TenantId, AggregationPeriod.Minute, minuteStart);
        }
    }

    public int IngestMany(IEnumerable<UsageDataPoint> dataPoints)
    {
        ArgumentNullException.ThrowIfNull(dataPoints);
        int count = 0;
        foreach (UsageDataPoint point in dataPoints)
        {
            Ingest(point);
            count++;
        }

        return count;
    }

    public IReadOnlyList<PeriodBucket> GetBuckets(
        string tenantId,
        AggregationPeriod period,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc)
    {
        ValidateTenantAndRange(tenantId, fromUtc, toUtc);
        DateTimeOffset start = AlignBucketStart(fromUtc, period);
        DateTimeOffset end = AlignBucketStart(toUtc, period);

        lock (_sync)
        {
            return _buckets
                .Where(pair => pair.Key.Period == period &&
                               string.Equals(pair.Key.TenantId, tenantId, StringComparison.Ordinal) &&
                               pair.Key.BucketStartUtc >= start &&
                               pair.Key.BucketStartUtc <= end)
                .OrderBy(pair => pair.Key.BucketStartUtc)
                .Select(pair => pair.Value.ToBucket(tenantId, period, pair.Key.BucketStartUtc))
                .ToList();
        }
    }

    public PeriodComparison? ComparePeriods(
        string tenantId,
        AggregationPeriod period,
        DateTimeOffset currentBucketStartUtc)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            throw new ArgumentException("Tenant ID must not be empty.", nameof(tenantId));
        }

        DateTimeOffset currentStart = AlignBucketStart(currentBucketStartUtc, period);
        DateTimeOffset previousStart = currentStart.Subtract(GetBucketDuration(period));

        lock (_sync)
        {
            BucketKey currentKey = new(tenantId, period, currentStart);
            BucketKey previousKey = new(tenantId, period, previousStart);

            if (!_buckets.TryGetValue(currentKey, out BucketState? currentState) ||
                !_buckets.TryGetValue(previousKey, out BucketState? previousState))
            {
                return null;
            }

            PeriodBucket current = currentState.ToBucket(tenantId, period, currentStart);
            PeriodBucket previous = previousState.ToBucket(tenantId, period, previousStart);

            return new PeriodComparison(
                current,
                previous,
                ComputePercentDelta(previous.TotalCpuSeconds, current.TotalCpuSeconds),
                ComputePercentDelta(previous.TotalQueriesExecuted, current.TotalQueriesExecuted),
                ComputePercentDelta(previous.TotalBytesScanned, current.TotalBytesScanned));
        }
    }

    public PeriodBucket? GetPeakBucket(
        string tenantId,
        AggregationPeriod period,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc)
    {
        IReadOnlyList<PeriodBucket> buckets = GetBuckets(tenantId, period, fromUtc, toUtc);
        if (buckets.Count == 0)
        {
            return null;
        }

        return buckets
            .OrderByDescending(b => b.TotalCpuSeconds)
            .ThenByDescending(b => b.TotalQueriesExecuted)
            .ThenBy(b => b.BucketStartUtc)
            .First();
    }

    public IReadOnlyList<PeriodBucket> Rollup(
        string tenantId,
        AggregationPeriod sourcePeriod,
        AggregationPeriod targetPeriod,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc)
    {
        if (targetPeriod < sourcePeriod)
        {
            throw new ArgumentException("Target period must be equal to or coarser than source period.");
        }

        IReadOnlyList<PeriodBucket> sourceBuckets = GetBuckets(tenantId, sourcePeriod, fromUtc, toUtc);
        TimeSpan targetDuration = GetBucketDuration(targetPeriod);

        return sourceBuckets
            .GroupBy(b => AlignBucketStart(b.BucketStartUtc, targetPeriod))
            .OrderBy(g => g.Key)
            .Select(group =>
            {
                int totalSamples = group.Sum(b => b.SampleCount);
                double totalCpu = group.Sum(b => b.TotalCpuSeconds);
                double peakMemory = group.Max(b => b.PeakMemoryMb);
                double weightedMemory = group.Sum(b => b.AverageMemoryMb * b.SampleCount);
                double avgMemory = totalSamples == 0 ? 0.0 : weightedMemory / totalSamples;
                long totalQueries = group.Sum(b => b.TotalQueriesExecuted);
                long totalBytes = group.Sum(b => b.TotalBytesScanned);

                return new PeriodBucket(
                    tenantId,
                    targetPeriod,
                    group.Key,
                    group.Key.Add(targetDuration),
                    totalSamples,
                    totalCpu,
                    peakMemory,
                    avgMemory,
                    totalQueries,
                    totalBytes,
                    totalQueries / targetDuration.TotalSeconds);
            })
            .ToList();
    }

    public int PruneOlderThan(DateTimeOffset cutoffUtc)
    {
        DateTimeOffset utc = cutoffUtc.ToUniversalTime();
        lock (_sync)
        {
            List<BucketKey> expired = _buckets
                .Where(pair => pair.Key.BucketStartUtc.Add(GetBucketDuration(pair.Key.Period)) <= utc)
                .Select(pair => pair.Key)
                .ToList();

            foreach (BucketKey key in expired)
            {
                _buckets.Remove(key);
            }

            return expired.Count;
        }
    }

    private static double ComputePercentDelta(double previous, double current)
    {
        if (previous == 0.0)
        {
            return current == 0.0 ? 0.0 : 100.0;
        }

        return ((current - previous) / previous) * 100.0;
    }

    private static void ValidateTenantAndRange(string tenantId, DateTimeOffset fromUtc, DateTimeOffset toUtc)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            throw new ArgumentException("Tenant ID must not be empty.", nameof(tenantId));
        }

        if (toUtc < fromUtc)
        {
            throw new ArgumentException("Range end time must not precede range start time.");
        }
    }

    private static void ValidateDataPoint(UsageDataPoint point)
    {
        if (string.IsNullOrWhiteSpace(point.TenantId))
        {
            throw new ArgumentException("Tenant ID must not be empty.", nameof(point));
        }

        if (double.IsNaN(point.CpuSeconds) || double.IsInfinity(point.CpuSeconds) || point.CpuSeconds < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(point), point.CpuSeconds, "CPU seconds must be finite and non-negative.");
        }

        if (double.IsNaN(point.MemoryMb) || double.IsInfinity(point.MemoryMb) || point.MemoryMb < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(point), point.MemoryMb, "Memory MB must be finite and non-negative.");
        }

        if (point.QueriesExecuted < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(point), point.QueriesExecuted, "Queries executed must be non-negative.");
        }

        if (point.BytesScanned < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(point), point.BytesScanned, "Bytes scanned must be non-negative.");
        }
    }
}
