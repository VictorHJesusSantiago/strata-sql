using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Buffer.Analytics;

public readonly record struct BufferAccessSample(
    bool IsHit,
    long LatencyMicros,
    long Tick,
    bool IsDirty = false,
    bool IsSequential = false);

public sealed record HitRateEpochBucket(
    long BucketIndex,
    long StartTick,
    long EndTick,
    long Hits,
    long Misses,
    long DirtyAccesses,
    long SequentialAccesses,
    long TotalLatencyMicros)
{
    public long TotalAccesses => Hits + Misses;
    public double HitRate => TotalAccesses == 0 ? 0.0 : (double)Hits / TotalAccesses;
    public double AverageLatencyMicros => TotalAccesses == 0 ? 0.0 : (double)TotalLatencyMicros / TotalAccesses;
}

public sealed record HitRateDecileBin(
    int DecileIndex,
    double LowerBoundInclusive,
    double UpperBoundExclusive,
    bool IsUpperInclusive,
    long BucketCount);

public sealed record HitRateDropAlert(
    bool DropDetected,
    double BaselineHitRate,
    double RecentHitRate,
    double DropMagnitude,
    int BaselineBucketsUsed,
    int RecentBucketsUsed);

/// <summary>
/// Tracks buffer pool hit rates across sliding tick epochs, hit-rate decile distributions,
/// and power-of-two access latency histograms separated by cache hits and misses.
/// </summary>
public sealed class BufferHitRateHistogram
{
    public const long DefaultBucketSpanTicks = 1000L;
    public const int DefaultMaxBuckets = 128;
    public const int LatencyBucketCount = 24;

    private sealed class MutableBucket
    {
        public MutableBucket(long bucketIndex, long startTick, long endTick)
        {
            BucketIndex = bucketIndex;
            StartTick = startTick;
            EndTick = endTick;
        }

        public long BucketIndex { get; }
        public long StartTick { get; }
        public long EndTick { get; }
        public long Hits { get; set; }
        public long Misses { get; set; }
        public long DirtyAccesses { get; set; }
        public long SequentialAccesses { get; set; }
        public long TotalLatencyMicros { get; set; }

        public HitRateEpochBucket ToImmutable()
        {
            return new HitRateEpochBucket(
                BucketIndex,
                StartTick,
                EndTick,
                Hits,
                Misses,
                DirtyAccesses,
                SequentialAccesses,
                TotalLatencyMicros);
        }
    }

    private readonly long _bucketSpanTicks;
    private readonly int _maxBuckets;
    private readonly List<MutableBucket> _buckets = new();
    private readonly long[] _hitLatencyBins = new long[LatencyBucketCount];
    private readonly long[] _missLatencyBins = new long[LatencyBucketCount];
    private long _totalHits;
    private long _totalMisses;
    private long _totalDirtyAccesses;
    private long _totalSequentialAccesses;
    private long _totalHitLatencyMicros;
    private long _totalMissLatencyMicros;

    public BufferHitRateHistogram(
        long bucketSpanTicks = DefaultBucketSpanTicks,
        int maxBuckets = DefaultMaxBuckets)
    {
        if (bucketSpanTicks < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(bucketSpanTicks), "Bucket span ticks must be >= 1.");
        }
        if (maxBuckets < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBuckets), "Max buckets must be >= 1.");
        }

        _bucketSpanTicks = bucketSpanTicks;
        _maxBuckets = maxBuckets;
    }

    public long BucketSpanTicks => _bucketSpanTicks;
    public int MaxBuckets => _maxBuckets;
    public int BucketCount => _buckets.Count;
    public long TotalHits => _totalHits;
    public long TotalMisses => _totalMisses;
    public long TotalAccesses => _totalHits + _totalMisses;
    public long TotalDirtyAccesses => _totalDirtyAccesses;
    public long TotalSequentialAccesses => _totalSequentialAccesses;
    public double OverallHitRate => TotalAccesses == 0 ? 0.0 : (double)_totalHits / TotalAccesses;
    public double OverallMissRate => TotalAccesses == 0 ? 0.0 : (double)_totalMisses / TotalAccesses;
    public double AverageHitLatencyMicros => _totalHits == 0 ? 0.0 : (double)_totalHitLatencyMicros / _totalHits;
    public double AverageMissLatencyMicros => _totalMisses == 0 ? 0.0 : (double)_totalMissLatencyMicros / _totalMisses;

    public double MissToHitLatencyRatio
    {
        get
        {
            double avgHit = AverageHitLatencyMicros;
            if (avgHit <= 0.0)
            {
                return AverageMissLatencyMicros > 0.0 ? double.PositiveInfinity : 1.0;
            }
            return AverageMissLatencyMicros / avgHit;
        }
    }

    public void RecordAccess(
        bool isHit,
        long latencyMicros,
        long tick,
        bool isDirty = false,
        bool isSequential = false)
    {
        if (latencyMicros < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(latencyMicros), "Latency cannot be negative.");
        }
        if (tick < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(tick), "Tick cannot be negative.");
        }

        if (isHit)
        {
            _totalHits += 1;
            _totalHitLatencyMicros += latencyMicros;
            _hitLatencyBins[ResolveLatencyBin(latencyMicros)] += 1;
        }
        else
        {
            _totalMisses += 1;
            _totalMissLatencyMicros += latencyMicros;
            _missLatencyBins[ResolveLatencyBin(latencyMicros)] += 1;
        }

        if (isDirty)
        {
            _totalDirtyAccesses += 1;
        }
        if (isSequential)
        {
            _totalSequentialAccesses += 1;
        }

        long bucketIndex = tick / _bucketSpanTicks;
        MutableBucket? bucket = GetOrInsertBucket(bucketIndex);
        if (bucket is not null)
        {
            if (isHit)
            {
                bucket.Hits += 1;
            }
            else
            {
                bucket.Misses += 1;
            }
            if (isDirty)
            {
                bucket.DirtyAccesses += 1;
            }
            if (isSequential)
            {
                bucket.SequentialAccesses += 1;
            }
            bucket.TotalLatencyMicros += latencyMicros;
        }
    }

    public void RecordBatch(IEnumerable<BufferAccessSample> samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        foreach (BufferAccessSample sample in samples)
        {
            RecordAccess(sample.IsHit, sample.LatencyMicros, sample.Tick, sample.IsDirty, sample.IsSequential);
        }
    }

    public double GetOverallHitRate()
    {
        return OverallHitRate;
    }

    public double GetRecentHitRate(int lastNBuckets)
    {
        if (lastNBuckets < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(lastNBuckets), "Bucket count must be >= 1.");
        }
        if (_buckets.Count == 0)
        {
            return 0.0;
        }

        int start = Math.Max(0, _buckets.Count - lastNBuckets);
        long hits = 0;
        long total = 0;
        for (int i = start; i < _buckets.Count; i++)
        {
            MutableBucket b = _buckets[i];
            hits += b.Hits;
            total += b.Hits + b.Misses;
        }
        return total == 0 ? 0.0 : (double)hits / total;
    }

    public IReadOnlyList<HitRateEpochBucket> GetBucketSnapshots()
    {
        return _buckets.Select(b => b.ToImmutable()).ToArray();
    }

    public IReadOnlyList<HitRateDecileBin> GetHitRateDecileDistribution()
    {
        long[] counts = new long[10];
        foreach (MutableBucket bucket in _buckets)
        {
            long total = bucket.Hits + bucket.Misses;
            if (total == 0)
            {
                continue;
            }
            double scaled = (double)bucket.Hits * 10.0 / total;
            int idx = Math.Clamp((int)scaled, 0, 9);
            counts[idx] += 1;
        }

        HitRateDecileBin[] result = new HitRateDecileBin[10];
        for (int i = 0; i < 10; i++)
        {
            result[i] = new HitRateDecileBin(
                i,
                i * 0.1,
                (i + 1) * 0.1,
                i == 9,
                counts[i]);
        }
        return result;
    }

    public double GetLatencyPercentileMicros(double percentile, bool forMisses = false)
    {
        if (double.IsNaN(percentile) || double.IsInfinity(percentile) || percentile < 0.0 || percentile > 100.0)
        {
            throw new ArgumentOutOfRangeException(nameof(percentile), "Percentile must be within [0, 100].");
        }

        long[] bins = forMisses ? _missLatencyBins : _hitLatencyBins;
        long total = 0;
        for (int i = 0; i < bins.Length; i++)
        {
            total += bins[i];
        }
        if (total == 0)
        {
            return 0.0;
        }

        double targetRank = (percentile / 100.0) * total;
        long cumulative = 0;
        for (int i = 0; i < bins.Length; i++)
        {
            long binCount = bins[i];
            if (binCount == 0)
            {
                continue;
            }

            long nextCumulative = cumulative + binCount;
            if (targetRank <= nextCumulative || i == bins.Length - 1)
            {
                double low = i == 0 ? 0.0 : (double)(1L << (i - 1));
                double high = i == bins.Length - 1 ? low : (double)(1L << i);
                double fraction = Math.Clamp((targetRank - cumulative) / binCount, 0.0, 1.0);
                return low + (high - low) * fraction;
            }
            cumulative = nextCumulative;
        }
        return 0.0;
    }

    public HitRateDropAlert DetectHitRateDrop(
        double dropThreshold = 0.15,
        int baselineBuckets = 4,
        int recentBuckets = 2)
    {
        if (double.IsNaN(dropThreshold) || double.IsInfinity(dropThreshold) || dropThreshold <= 0.0 || dropThreshold > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(dropThreshold), "Drop threshold must be in (0, 1].");
        }
        if (baselineBuckets < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(baselineBuckets), "Baseline bucket count must be >= 1.");
        }
        if (recentBuckets < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(recentBuckets), "Recent bucket count must be >= 1.");
        }

        int required = baselineBuckets + recentBuckets;
        if (_buckets.Count < required)
        {
            double current = GetRecentHitRate(Math.Max(1, _buckets.Count));
            return new HitRateDropAlert(false, current, current, 0.0, 0, Math.Min(_buckets.Count, recentBuckets));
        }

        int recentStart = _buckets.Count - recentBuckets;
        int baselineStart = recentStart - baselineBuckets;

        (long baseHits, long baseTotal) = SumBucketRange(baselineStart, recentStart);
        (long recentHits, long recentTotal) = SumBucketRange(recentStart, _buckets.Count);

        double baseRate = baseTotal == 0 ? 0.0 : (double)baseHits / baseTotal;
        double recentRate = recentTotal == 0 ? 0.0 : (double)recentHits / recentTotal;
        double drop = baseRate - recentRate;
        bool detected = baseTotal > 0 && recentTotal > 0 && drop >= dropThreshold;
        return new HitRateDropAlert(detected, baseRate, recentRate, Math.Max(0.0, drop), baselineBuckets, recentBuckets);
    }

    public void MergeFrom(BufferHitRateHistogram other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (other._bucketSpanTicks != _bucketSpanTicks)
        {
            throw new ArgumentException("Cannot merge histograms with different BucketSpanTicks.", nameof(other));
        }

        _totalHits += other._totalHits;
        _totalMisses += other._totalMisses;
        _totalDirtyAccesses += other._totalDirtyAccesses;
        _totalSequentialAccesses += other._totalSequentialAccesses;
        _totalHitLatencyMicros += other._totalHitLatencyMicros;
        _totalMissLatencyMicros += other._totalMissLatencyMicros;

        for (int i = 0; i < LatencyBucketCount; i++)
        {
            _hitLatencyBins[i] += other._hitLatencyBins[i];
            _missLatencyBins[i] += other._missLatencyBins[i];
        }

        foreach (MutableBucket src in other._buckets)
        {
            MutableBucket? dst = GetOrInsertBucket(src.BucketIndex);
            if (dst is not null)
            {
                dst.Hits += src.Hits;
                dst.Misses += src.Misses;
                dst.DirtyAccesses += src.DirtyAccesses;
                dst.SequentialAccesses += src.SequentialAccesses;
                dst.TotalLatencyMicros += src.TotalLatencyMicros;
            }
        }
    }

    public void Reset()
    {
        _buckets.Clear();
        Array.Clear(_hitLatencyBins);
        Array.Clear(_missLatencyBins);
        _totalHits = 0;
        _totalMisses = 0;
        _totalDirtyAccesses = 0;
        _totalSequentialAccesses = 0;
        _totalHitLatencyMicros = 0;
        _totalMissLatencyMicros = 0;
    }

    private (long Hits, long Total) SumBucketRange(int startInclusive, int endExclusive)
    {
        long hits = 0;
        long total = 0;
        for (int i = startInclusive; i < endExclusive; i++)
        {
            MutableBucket b = _buckets[i];
            hits += b.Hits;
            total += b.Hits + b.Misses;
        }
        return (hits, total);
    }

    private MutableBucket? GetOrInsertBucket(long bucketIndex)
    {
        if (_buckets.Count > 0)
        {
            MutableBucket last = _buckets[^1];
            if (last.BucketIndex == bucketIndex)
            {
                return last;
            }
            if (bucketIndex > last.BucketIndex)
            {
                MutableBucket appended = CreateBucket(bucketIndex);
                _buckets.Add(appended);
                TrimOldestBuckets();
                return appended;
            }
        }

        int lo = 0;
        int hi = _buckets.Count - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            long midIdx = _buckets[mid].BucketIndex;
            if (midIdx == bucketIndex)
            {
                return _buckets[mid];
            }
            if (midIdx < bucketIndex)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        if (_buckets.Count >= _maxBuckets && lo == 0)
        {
            return null;
        }

        MutableBucket inserted = CreateBucket(bucketIndex);
        _buckets.Insert(lo, inserted);
        TrimOldestBuckets();
        return inserted;
    }

    private MutableBucket CreateBucket(long bucketIndex)
    {
        long startTick = checked(bucketIndex * _bucketSpanTicks);
        long endTick = startTick + _bucketSpanTicks - 1;
        return new MutableBucket(bucketIndex, startTick, endTick);
    }

    private void TrimOldestBuckets()
    {
        if (_buckets.Count > _maxBuckets)
        {
            int excess = _buckets.Count - _maxBuckets;
            _buckets.RemoveRange(0, excess);
        }
    }

    private static int ResolveLatencyBin(long latencyMicros)
    {
        if (latencyMicros <= 0)
        {
            return 0;
        }
        int bin = 1;
        long threshold = 2;
        while (bin < LatencyBucketCount - 1 && latencyMicros >= threshold)
        {
            bin += 1;
            threshold <<= 1;
        }
        return bin;
    }
}
