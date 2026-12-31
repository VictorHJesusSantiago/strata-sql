using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Strata.Core.Runtime.Scheduler;

public readonly record struct HistogramBucket(double LowerBoundMs, double UpperBoundMs, long Count);

public sealed record LatencySnapshot(
    long Count,
    double MinMs,
    double MaxMs,
    double MeanMs,
    double StdDevMs,
    double SumMs,
    double P50Ms,
    double P90Ms,
    double P95Ms,
    double P99Ms,
    double P999Ms,
    IReadOnlyList<HistogramBucket> Buckets);

public sealed class StatementLatencyHistogram
{
    public static readonly double[] DefaultBoundariesMs =
    {
        0.1, 0.25, 0.5, 1.0, 2.5, 5.0, 10.0, 25.0, 50.0, 100.0,
        250.0, 500.0, 1000.0, 2500.0, 5000.0, 10000.0, 30000.0
    };

    private readonly object _sync = new();
    private readonly double[] _boundariesMs;
    private readonly long[] _bucketCounts;
    private long _count;
    private double _minMs = double.PositiveInfinity;
    private double _maxMs;
    private double _sumMs;
    private double _meanMs;
    private double _m2;

    public StatementLatencyHistogram()
        : this(DefaultBoundariesMs)
    {
    }

    public StatementLatencyHistogram(double[] boundariesMs)
    {
        ArgumentNullException.ThrowIfNull(boundariesMs);
        if (boundariesMs.Length == 0)
        {
            throw new ArgumentException("At least one bucket boundary is required.", nameof(boundariesMs));
        }

        double previous = 0.0;
        for (int i = 0; i < boundariesMs.Length; i++)
        {
            double value = boundariesMs[i];
            if (double.IsNaN(value) || double.IsInfinity(value) || value <= previous)
            {
                throw new ArgumentException("Boundaries must be finite, positive, and strictly ascending.", nameof(boundariesMs));
            }

            previous = value;
        }

        _boundariesMs = (double[])boundariesMs.Clone();
        _bucketCounts = new long[_boundariesMs.Length + 1];
    }

    public long Count
    {
        get
        {
            lock (_sync)
            {
                return _count;
            }
        }
    }

    public double MinMs
    {
        get
        {
            lock (_sync)
            {
                return _count == 0 ? 0.0 : _minMs;
            }
        }
    }

    public double MaxMs
    {
        get
        {
            lock (_sync)
            {
                return _count == 0 ? 0.0 : _maxMs;
            }
        }
    }

    public double MeanMs
    {
        get
        {
            lock (_sync)
            {
                return _meanMs;
            }
        }
    }

    public void Record(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(duration), "Duration must be non-negative.");
        }

        RecordMs(duration.TotalMilliseconds);
    }

    public void RecordMs(double latencyMs)
    {
        if (double.IsNaN(latencyMs) || double.IsInfinity(latencyMs) || latencyMs < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(latencyMs), "Latency must be finite and non-negative.");
        }

        int bucketIndex = FindBucketIndex(latencyMs);

        lock (_sync)
        {
            _bucketCounts[bucketIndex]++;
            _count++;
            _sumMs += latencyMs;

            if (latencyMs < _minMs)
            {
                _minMs = latencyMs;
            }

            if (latencyMs > _maxMs)
            {
                _maxMs = latencyMs;
            }

            double delta = latencyMs - _meanMs;
            _meanMs += delta / _count;
            double delta2 = latencyMs - _meanMs;
            _m2 += delta * delta2;
        }
    }

    public void Measure(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        long start = Stopwatch.GetTimestamp();
        try
        {
            action();
        }
        finally
        {
            Record(Stopwatch.GetElapsedTime(start));
        }
    }

    public T Measure<T>(Func<T> func)
    {
        ArgumentNullException.ThrowIfNull(func);
        long start = Stopwatch.GetTimestamp();
        try
        {
            return func();
        }
        finally
        {
            Record(Stopwatch.GetElapsedTime(start));
        }
    }

    public double GetPercentile(double percentile)
    {
        if (double.IsNaN(percentile) || percentile < 0.0 || percentile > 100.0)
        {
            throw new ArgumentOutOfRangeException(nameof(percentile), "Percentile must be between 0 and 100.");
        }

        lock (_sync)
        {
            return ComputePercentileLocked(percentile);
        }
    }

    public LatencySnapshot GetSnapshot()
    {
        lock (_sync)
        {
            var buckets = new List<HistogramBucket>(_bucketCounts.Length);
            double lower = 0.0;
            for (int i = 0; i < _boundariesMs.Length; i++)
            {
                double upper = _boundariesMs[i];
                buckets.Add(new HistogramBucket(lower, upper, _bucketCounts[i]));
                lower = upper;
            }

            buckets.Add(new HistogramBucket(lower, double.PositiveInfinity, _bucketCounts[_boundariesMs.Length]));

            double variance = _count > 1 ? _m2 / (_count - 1) : 0.0;
            double stdDev = Math.Sqrt(Math.Max(0.0, variance));

            return new LatencySnapshot(
                _count,
                _count == 0 ? 0.0 : _minMs,
                _count == 0 ? 0.0 : _maxMs,
                _meanMs,
                stdDev,
                _sumMs,
                ComputePercentileLocked(50.0),
                ComputePercentileLocked(90.0),
                ComputePercentileLocked(95.0),
                ComputePercentileLocked(99.0),
                ComputePercentileLocked(99.9),
                buckets);
        }
    }

    public void MergeFrom(StatementLatencyHistogram other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (ReferenceEquals(this, other))
        {
            return;
        }

        if (_boundariesMs.Length != other._boundariesMs.Length)
        {
            throw new ArgumentException("Histogram bucket boundaries do not match.", nameof(other));
        }

        for (int i = 0; i < _boundariesMs.Length; i++)
        {
            if (!_boundariesMs[i].Equals(other._boundariesMs[i]))
            {
                throw new ArgumentException("Histogram bucket boundaries do not match.", nameof(other));
            }
        }

        LatencySnapshot otherSnap = other.GetSnapshot();
        lock (_sync)
        {
            if (otherSnap.Count == 0)
            {
                return;
            }

            for (int i = 0; i < _bucketCounts.Length; i++)
            {
                _bucketCounts[i] += otherSnap.Buckets[i].Count;
            }

            double otherM2 = otherSnap.Count > 1
                ? otherSnap.StdDevMs * otherSnap.StdDevMs * (otherSnap.Count - 1)
                : 0.0;

            long combinedCount = _count + otherSnap.Count;
            double delta = otherSnap.MeanMs - _meanMs;
            double combinedMean = (_count * _meanMs + otherSnap.Count * otherSnap.MeanMs) / combinedCount;
            _m2 += otherM2 + delta * delta * _count * otherSnap.Count / combinedCount;
            _meanMs = combinedMean;
            _sumMs += otherSnap.SumMs;
            _minMs = Math.Min(_minMs, otherSnap.MinMs);
            _maxMs = Math.Max(_maxMs, otherSnap.MaxMs);
            _count = combinedCount;
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            Array.Clear(_bucketCounts);
            _count = 0;
            _minMs = double.PositiveInfinity;
            _maxMs = 0.0;
            _sumMs = 0.0;
            _meanMs = 0.0;
            _m2 = 0.0;
        }
    }

    private int FindBucketIndex(double latencyMs)
    {
        int index = Array.BinarySearch(_boundariesMs, latencyMs);
        if (index >= 0)
        {
            return index;
        }

        int insertionPoint = ~index;
        return insertionPoint;
    }

    private double ComputePercentileLocked(double percentile)
    {
        if (_count == 0)
        {
            return 0.0;
        }

        if (percentile == 0.0)
        {
            return _minMs;
        }

        if (percentile == 100.0)
        {
            return _maxMs;
        }

        double targetRank = percentile / 100.0 * _count;
        long cumulative = 0;
        double lower = 0.0;

        for (int i = 0; i < _bucketCounts.Length; i++)
        {
            long bucketCount = _bucketCounts[i];
            if (bucketCount == 0)
            {
                if (i < _boundariesMs.Length)
                {
                    lower = _boundariesMs[i];
                }

                continue;
            }

            long nextCumulative = cumulative + bucketCount;
            if (nextCumulative >= targetRank)
            {
                if (i >= _boundariesMs.Length)
                {
                    return _maxMs;
                }

                double upper = Math.Min(_boundariesMs[i], _maxMs);
                double effectiveLower = Math.Max(lower, _minMs);
                double fraction = (targetRank - cumulative) / bucketCount;
                double interpolated = effectiveLower + fraction * (upper - effectiveLower);
                return Math.Clamp(interpolated, _minMs, _maxMs);
            }

            cumulative = nextCumulative;
            if (i < _boundariesMs.Length)
            {
                lower = _boundariesMs[i];
            }
        }

        return _maxMs;
    }
}
