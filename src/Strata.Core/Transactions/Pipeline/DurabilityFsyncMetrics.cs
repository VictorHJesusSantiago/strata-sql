using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Transactions.Pipeline;

public sealed record DurabilitySlaEvaluation(
    bool Passed,
    long ObservedP99Micros,
    long TargetP99Micros,
    double ObservedFailureRate,
    double MaxFailureRate,
    IReadOnlyList<string> Violations);

public sealed record DurabilityMetricsSnapshot(
    long TotalFsyncCount,
    long FailedFsyncCount,
    long TotalCommitsFlushed,
    long TotalBytesFlushed,
    long MinFsyncMicros,
    long MaxFsyncMicros,
    double MeanFsyncMicros,
    double StdDevFsyncMicros,
    long P50Micros,
    long P95Micros,
    long P99Micros,
    double AverageCommitsPerFsync,
    double AverageBytesPerFsync,
    double FailureRate,
    double MeanWaiterMicros,
    long MaxWaiterMicros,
    IReadOnlyDictionary<long, long> LatencyBuckets);

public sealed class DurabilityFsyncMetrics
{
    private static readonly long[] DefaultBoundsMicros =
    {
        50, 100, 250, 500, 1_000, 2_500, 5_000, 10_000, 25_000, 50_000, 100_000
    };

    private readonly object _gate = new();
    private readonly long[] _boundsMicros;
    private readonly long[] _buckets;
    private long _totalFsyncCount;
    private long _failedFsyncCount;
    private long _totalCommitsFlushed;
    private long _totalBytesFlushed;
    private long _minFsyncMicros = long.MaxValue;
    private long _maxFsyncMicros;
    private double _welfordMean;
    private double _welfordM2;
    private long _waiterSamples;
    private double _waiterSumMicros;
    private long _maxWaiterMicros;

    public DurabilityFsyncMetrics(IEnumerable<long>? bucketBoundsMicros = null)
    {
        if (bucketBoundsMicros is null)
        {
            _boundsMicros = DefaultBoundsMicros.ToArray();
        }
        else
        {
            long[] sorted = bucketBoundsMicros.OrderBy(b => b).ToArray();
            if (sorted.Length == 0 || sorted[0] <= 0)
            {
                throw new ArgumentException("Bucket bounds must be non-empty positive values.", nameof(bucketBoundsMicros));
            }

            for (int i = 1; i < sorted.Length; i++)
            {
                if (sorted[i] == sorted[i - 1])
                {
                    throw new ArgumentException("Bucket bounds must be strictly increasing.", nameof(bucketBoundsMicros));
                }
            }

            _boundsMicros = sorted;
        }

        _buckets = new long[_boundsMicros.Length + 1];
    }

    public void RecordFsync(long durationMicros, int commitCount, long bytesFlushed, bool succeeded)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(durationMicros);
        ArgumentOutOfRangeException.ThrowIfNegative(commitCount);
        ArgumentOutOfRangeException.ThrowIfNegative(bytesFlushed);

        lock (_gate)
        {
            _totalFsyncCount++;
            if (!succeeded)
            {
                _failedFsyncCount++;
            }
            else
            {
                _totalCommitsFlushed += commitCount;
                _totalBytesFlushed += bytesFlushed;
            }

            if (durationMicros < _minFsyncMicros)
            {
                _minFsyncMicros = durationMicros;
            }

            if (durationMicros > _maxFsyncMicros)
            {
                _maxFsyncMicros = durationMicros;
            }

            double delta = durationMicros - _welfordMean;
            _welfordMean += delta / _totalFsyncCount;
            double delta2 = durationMicros - _welfordMean;
            _welfordM2 += delta * delta2;

            int bucketIdx = FindBucketIndex(durationMicros);
            _buckets[bucketIdx]++;
        }
    }

    public void RecordWaiterDelay(long waitMicros)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(waitMicros);

        lock (_gate)
        {
            _waiterSamples++;
            _waiterSumMicros += waitMicros;
            if (waitMicros > _maxWaiterMicros)
            {
                _maxWaiterMicros = waitMicros;
            }
        }
    }

    public long ComputePercentileMicros(double percentile)
    {
        if (percentile < 0.0 || percentile > 100.0)
        {
            throw new ArgumentOutOfRangeException(nameof(percentile), "Percentile must be between 0 and 100.");
        }

        lock (_gate)
        {
            return ComputePercentileLocked(percentile);
        }
    }

    public DurabilitySlaEvaluation EvaluateSla(long targetP99Micros, double maxFailureRate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(targetP99Micros);
        if (maxFailureRate < 0.0 || maxFailureRate > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxFailureRate), "Failure rate must be between 0 and 1.");
        }

        lock (_gate)
        {
            long p99 = ComputePercentileLocked(99.0);
            double failureRate = _totalFsyncCount > 0
                ? (double)_failedFsyncCount / _totalFsyncCount
                : 0.0;

            List<string> violations = new();
            if (p99 > targetP99Micros)
            {
                violations.Add($"p99 latency {p99}us exceeded target {targetP99Micros}us.");
            }

            if (failureRate > maxFailureRate)
            {
                violations.Add($"failure rate {failureRate:P2} exceeded limit {maxFailureRate:P2}.");
            }

            return new DurabilitySlaEvaluation(
                violations.Count == 0,
                p99,
                targetP99Micros,
                failureRate,
                maxFailureRate,
                violations);
        }
    }

    public DurabilityMetricsSnapshot BuildSnapshot()
    {
        lock (_gate)
        {
            long succeeded = _totalFsyncCount - _failedFsyncCount;
            double variance = _totalFsyncCount > 1 ? _welfordM2 / (_totalFsyncCount - 1) : 0.0;
            double stdDev = Math.Sqrt(Math.Max(0.0, variance));
            double failureRate = _totalFsyncCount > 0 ? (double)_failedFsyncCount / _totalFsyncCount : 0.0;

            Dictionary<long, long> bucketMap = new(_buckets.Length);
            for (int i = 0; i < _boundsMicros.Length; i++)
            {
                bucketMap[_boundsMicros[i]] = _buckets[i];
            }

            bucketMap[long.MaxValue] = _buckets[_boundsMicros.Length];

            return new DurabilityMetricsSnapshot(
                _totalFsyncCount,
                _failedFsyncCount,
                _totalCommitsFlushed,
                _totalBytesFlushed,
                _totalFsyncCount > 0 ? _minFsyncMicros : 0,
                _maxFsyncMicros,
                _welfordMean,
                stdDev,
                ComputePercentileLocked(50.0),
                ComputePercentileLocked(95.0),
                ComputePercentileLocked(99.0),
                succeeded > 0 ? (double)_totalCommitsFlushed / succeeded : 0.0,
                succeeded > 0 ? (double)_totalBytesFlushed / succeeded : 0.0,
                failureRate,
                _waiterSamples > 0 ? _waiterSumMicros / _waiterSamples : 0.0,
                _maxWaiterMicros,
                bucketMap);
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            Array.Clear(_buckets, 0, _buckets.Length);
            _totalFsyncCount = 0;
            _failedFsyncCount = 0;
            _totalCommitsFlushed = 0;
            _totalBytesFlushed = 0;
            _minFsyncMicros = long.MaxValue;
            _maxFsyncMicros = 0;
            _welfordMean = 0.0;
            _welfordM2 = 0.0;
            _waiterSamples = 0;
            _waiterSumMicros = 0.0;
            _maxWaiterMicros = 0;
        }
    }

    private int FindBucketIndex(long value)
    {
        for (int i = 0; i < _boundsMicros.Length; i++)
        {
            if (value <= _boundsMicros[i])
            {
                return i;
            }
        }

        return _boundsMicros.Length;
    }

    private long ComputePercentileLocked(double percentile)
    {
        if (_totalFsyncCount == 0)
        {
            return 0;
        }

        double rank = (percentile / 100.0) * _totalFsyncCount;
        long cumulative = 0;
        long lowerBound = 0;

        for (int i = 0; i < _buckets.Length; i++)
        {
            long count = _buckets[i];
            long upperBound = i < _boundsMicros.Length ? _boundsMicros[i] : _maxFsyncMicros;
            if (cumulative + count >= rank && count > 0)
            {
                double fraction = (rank - cumulative) / count;
                fraction = Math.Clamp(fraction, 0.0, 1.0);
                double interpolated = lowerBound + (upperBound - lowerBound) * fraction;
                return (long)Math.Round(interpolated);
            }

            cumulative += count;
            if (i < _boundsMicros.Length)
            {
                lowerBound = _boundsMicros[i];
            }
        }

        return _maxFsyncMicros;
    }
}
