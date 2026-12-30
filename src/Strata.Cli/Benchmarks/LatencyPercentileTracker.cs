using System;
using System.Collections.Generic;

namespace Strata.Cli.Benchmarks
{
    public sealed record LatencyPercentileSnapshot(
        long Count,
        long MinMicros,
        long MaxMicros,
        double MeanMicros,
        double StdDevMicros,
        long P50Micros,
        long P90Micros,
        long P95Micros,
        long P99Micros,
        long P999Micros);

    public sealed class LatencyPercentileTracker
    {
        private readonly long _minTrackableMicros;
        private readonly long _maxTrackableMicros;
        private readonly int _subBucketCount;
        private readonly int _bucketCount;
        private readonly long[] _counts;
        private readonly long[] _bucketUpperBounds;

        private long _totalCount;
        private long _minMicros = long.MaxValue;
        private long _maxMicros = long.MinValue;
        private double _mean;
        private double _m2;
        private long _clampedLowCount;
        private long _clampedHighCount;

        public LatencyPercentileTracker(
            long minTrackableMicros = 1,
            long maxTrackableMicros = 60_000_000,
            int subBucketCount = 16)
        {
            if (minTrackableMicros <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(minTrackableMicros), "Minimum trackable latency must be positive.");
            }

            if (maxTrackableMicros <= minTrackableMicros)
            {
                throw new ArgumentOutOfRangeException(nameof(maxTrackableMicros), "Maximum trackable latency must exceed minimum.");
            }

            if (subBucketCount < 2 || subBucketCount > 256)
            {
                throw new ArgumentOutOfRangeException(nameof(subBucketCount), "Sub-bucket count must be between 2 and 256.");
            }

            _minTrackableMicros = minTrackableMicros;
            _maxTrackableMicros = maxTrackableMicros;
            _subBucketCount = subBucketCount;

            List<long> bounds = BuildBucketUpperBounds(minTrackableMicros, maxTrackableMicros, subBucketCount);
            _bucketUpperBounds = bounds.ToArray();
            _bucketCount = _bucketUpperBounds.Length;
            _counts = new long[_bucketCount];
        }

        public long Count => _totalCount;
        public long MinTrackableMicros => _minTrackableMicros;
        public long MaxTrackableMicros => _maxTrackableMicros;
        public int SubBucketCount => _subBucketCount;
        public long ClampedLowCount => _clampedLowCount;
        public long ClampedHighCount => _clampedHighCount;

        public void Record(long latencyMicros)
        {
            if (latencyMicros < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(latencyMicros), "Latency sample cannot be negative.");
            }

            long trackedValue = latencyMicros;
            if (trackedValue < _minTrackableMicros)
            {
                _clampedLowCount++;
                trackedValue = _minTrackableMicros;
            }
            else if (trackedValue > _maxTrackableMicros)
            {
                _clampedHighCount++;
                trackedValue = _maxTrackableMicros;
            }

            int index = FindBucketIndex(trackedValue);
            _counts[index]++;
            _totalCount++;

            if (latencyMicros < _minMicros)
            {
                _minMicros = latencyMicros;
            }

            if (latencyMicros > _maxMicros)
            {
                _maxMicros = latencyMicros;
            }

            double delta = latencyMicros - _mean;
            _mean += delta / _totalCount;
            double delta2 = latencyMicros - _mean;
            _m2 += delta * delta2;
        }

        public void RecordDuration(TimeSpan duration)
        {
            long micros = (long)Math.Round(duration.TotalMilliseconds * 1000.0);
            Record(Math.Max(0L, micros));
        }

        public void RecordMany(IEnumerable<long> samples)
        {
            ArgumentNullException.ThrowIfNull(samples);
            foreach (long sample in samples)
            {
                Record(sample);
            }
        }

        public long GetPercentile(double percentile)
        {
            if (double.IsNaN(percentile) || percentile < 0.0 || percentile > 100.0)
            {
                throw new ArgumentOutOfRangeException(nameof(percentile), "Percentile must be between 0 and 100.");
            }

            if (_totalCount == 0)
            {
                return 0;
            }

            if (percentile == 0.0)
            {
                return _minMicros;
            }

            if (percentile == 100.0)
            {
                return _maxMicros;
            }

            long targetRank = (long)Math.Ceiling((percentile / 100.0) * _totalCount);
            if (targetRank < 1)
            {
                targetRank = 1;
            }

            long cumulative = 0;
            for (int i = 0; i < _bucketCount; i++)
            {
                cumulative += _counts[i];
                if (cumulative >= targetRank)
                {
                    return Math.Min(_bucketUpperBounds[i], _maxMicros);
                }
            }

            return _maxMicros;
        }

        public long CountOverThreshold(long thresholdMicros)
        {
            if (thresholdMicros < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(thresholdMicros), "Threshold cannot be negative.");
            }

            long over = 0;
            for (int i = 0; i < _bucketCount; i++)
            {
                if (_bucketUpperBounds[i] > thresholdMicros)
                {
                    over += _counts[i];
                }
            }

            return over;
        }

        public bool MeetsSla(double percentile, long maxLatencyMicros)
        {
            if (maxLatencyMicros < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxLatencyMicros), "SLA latency limit cannot be negative.");
            }

            return GetPercentile(percentile) <= maxLatencyMicros;
        }

        public LatencyPercentileSnapshot Snapshot()
        {
            if (_totalCount == 0)
            {
                return new LatencyPercentileSnapshot(0, 0, 0, 0.0, 0.0, 0, 0, 0, 0, 0);
            }

            double variance = _totalCount > 1 ? _m2 / (_totalCount - 1) : 0.0;
            double stdDev = Math.Sqrt(Math.Max(0.0, variance));

            return new LatencyPercentileSnapshot(
                Count: _totalCount,
                MinMicros: _minMicros,
                MaxMicros: _maxMicros,
                MeanMicros: _mean,
                StdDevMicros: stdDev,
                P50Micros: GetPercentile(50.0),
                P90Micros: GetPercentile(90.0),
                P95Micros: GetPercentile(95.0),
                P99Micros: GetPercentile(99.0),
                P999Micros: GetPercentile(99.9));
        }

        public void Merge(LatencyPercentileTracker other)
        {
            ArgumentNullException.ThrowIfNull(other);
            if (_minTrackableMicros != other._minTrackableMicros ||
                _maxTrackableMicros != other._maxTrackableMicros ||
                _subBucketCount != other._subBucketCount)
            {
                throw new InvalidOperationException("Cannot merge latency trackers with incompatible bucket configurations.");
            }

            if (other._totalCount == 0)
            {
                return;
            }

            for (int i = 0; i < _bucketCount; i++)
            {
                _counts[i] += other._counts[i];
            }

            long combinedCount = _totalCount + other._totalCount;
            if (_totalCount == 0)
            {
                _minMicros = other._minMicros;
                _maxMicros = other._maxMicros;
                _mean = other._mean;
                _m2 = other._m2;
            }
            else
            {
                double delta = other._mean - _mean;
                _mean = ((_mean * _totalCount) + (other._mean * other._totalCount)) / combinedCount;
                _m2 += other._m2 + (delta * delta * _totalCount * other._totalCount / combinedCount);
                _minMicros = Math.Min(_minMicros, other._minMicros);
                _maxMicros = Math.Max(_maxMicros, other._maxMicros);
            }

            _totalCount = combinedCount;
            _clampedLowCount += other._clampedLowCount;
            _clampedHighCount += other._clampedHighCount;
        }

        public void Reset()
        {
            Array.Clear(_counts, 0, _counts.Length);
            _totalCount = 0;
            _minMicros = long.MaxValue;
            _maxMicros = long.MinValue;
            _mean = 0.0;
            _m2 = 0.0;
            _clampedLowCount = 0;
            _clampedHighCount = 0;
        }

        private int FindBucketIndex(long value)
        {
            int index = Array.BinarySearch(_bucketUpperBounds, value);
            if (index >= 0)
            {
                return index;
            }

            int insertionPoint = ~index;
            return insertionPoint >= _bucketCount ? _bucketCount - 1 : insertionPoint;
        }

        private static List<long> BuildBucketUpperBounds(long minValue, long maxValue, int subBuckets)
        {
            List<long> bounds = new List<long>();
            long octaveStart = minValue;
            while (octaveStart < maxValue)
            {
                long octaveEnd = octaveStart > long.MaxValue / 2 ? maxValue : Math.Min(maxValue, octaveStart * 2);
                long span = octaveEnd - octaveStart;
                for (int i = 1; i <= subBuckets; i++)
                {
                    long bound = octaveStart + ((span * i) + subBuckets - 1) / subBuckets;
                    if (bounds.Count == 0 || bound > bounds[bounds.Count - 1])
                    {
                        bounds.Add(Math.Min(bound, maxValue));
                    }
                }

                if (octaveEnd >= maxValue)
                {
                    break;
                }

                octaveStart = octaveEnd;
            }

            if (bounds.Count == 0 || bounds[bounds.Count - 1] < maxValue)
            {
                bounds.Add(maxValue);
            }

            return bounds;
        }
    }
}
