using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.TimeSeries.Storage;

public readonly record struct TimeSeriesSample(long TimestampTicks, double Value);

public sealed record ChunkDescriptor(
    string SeriesKey,
    long BucketStartTicks,
    long BucketEndTicks,
    int SampleCount,
    bool IsSealed,
    double MinValue,
    double MaxValue,
    double SumValue);

public sealed class TimeBucketChunkStore
{
    private readonly long _bucketDurationTicks;
    private readonly object _gate = new object();
    private readonly Dictionary<string, SortedDictionary<long, ChunkEntry>> _seriesChunks =
        new Dictionary<string, SortedDictionary<long, ChunkEntry>>(StringComparer.Ordinal);

    public TimeBucketChunkStore(TimeSpan bucketDuration)
        : this(bucketDuration.Ticks)
    {
    }

    public TimeBucketChunkStore(long bucketDurationTicks)
    {
        if (bucketDurationTicks <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(bucketDurationTicks),
                bucketDurationTicks,
                "Bucket duration must be greater than zero ticks.");
        }

        _bucketDurationTicks = bucketDurationTicks;
    }

    public long BucketDurationTicks => _bucketDurationTicks;

    public long BucketStartFor(long timestampTicks)
    {
        long quotient = timestampTicks / _bucketDurationTicks;
        long remainder = timestampTicks % _bucketDurationTicks;
        if (remainder < 0)
        {
            quotient -= 1;
        }

        return quotient * _bucketDurationTicks;
    }

    public ChunkDescriptor Append(string seriesKey, long timestampTicks, double value)
    {
        ValidateSeriesKey(seriesKey);
        if (!double.IsFinite(value))
        {
            throw new ArgumentOutOfRangeException(
                nameof(value),
                value,
                "Sample value must be a finite number.");
        }

        long bucketStart = BucketStartFor(timestampTicks);
        lock (_gate)
        {
            if (!_seriesChunks.TryGetValue(seriesKey, out SortedDictionary<long, ChunkEntry>? buckets))
            {
                buckets = new SortedDictionary<long, ChunkEntry>();
                _seriesChunks[seriesKey] = buckets;
            }

            if (!buckets.TryGetValue(bucketStart, out ChunkEntry? entry))
            {
                entry = new ChunkEntry(bucketStart, checked(bucketStart + _bucketDurationTicks));
                buckets[bucketStart] = entry;
            }

            if (entry.IsSealed)
            {
                throw new InvalidOperationException(
                    $"Cannot append sample to sealed chunk '{seriesKey}' at bucket {bucketStart}.");
            }

            entry.Add(new TimeSeriesSample(timestampTicks, value));
            return entry.ToDescriptor(seriesKey);
        }
    }

    public bool SealChunk(string seriesKey, long bucketStartTicks)
    {
        ValidateSeriesKey(seriesKey);
        lock (_gate)
        {
            if (!TryGetEntry(seriesKey, bucketStartTicks, out ChunkEntry? entry) || entry is null)
            {
                return false;
            }

            if (entry.IsSealed)
            {
                return false;
            }

            entry.EnsureSorted();
            entry.IsSealed = true;
            return true;
        }
    }

    public bool RemoveChunk(string seriesKey, long bucketStartTicks)
    {
        ValidateSeriesKey(seriesKey);
        lock (_gate)
        {
            if (!_seriesChunks.TryGetValue(seriesKey, out SortedDictionary<long, ChunkEntry>? buckets))
            {
                return false;
            }

            bool removed = buckets.Remove(bucketStartTicks);
            if (removed && buckets.Count == 0)
            {
                _seriesChunks.Remove(seriesKey);
            }

            return removed;
        }
    }

    public IReadOnlyList<TimeSeriesSample> QueryRange(
        string seriesKey,
        long startInclusiveTicks,
        long endExclusiveTicks)
    {
        ValidateSeriesKey(seriesKey);
        if (endExclusiveTicks < startInclusiveTicks)
        {
            throw new ArgumentOutOfRangeException(
                nameof(endExclusiveTicks),
                endExclusiveTicks,
                "Range end must be greater than or equal to range start.");
        }

        if (endExclusiveTicks == startInclusiveTicks)
        {
            return Array.Empty<TimeSeriesSample>();
        }

        long firstBucket = BucketStartFor(startInclusiveTicks);
        long lastBucket = BucketStartFor(endExclusiveTicks - 1);

        lock (_gate)
        {
            if (!_seriesChunks.TryGetValue(seriesKey, out SortedDictionary<long, ChunkEntry>? buckets))
            {
                return Array.Empty<TimeSeriesSample>();
            }

            List<TimeSeriesSample> results = new List<TimeSeriesSample>();
            foreach (KeyValuePair<long, ChunkEntry> pair in buckets)
            {
                if (pair.Key < firstBucket)
                {
                    continue;
                }

                if (pair.Key > lastBucket)
                {
                    break;
                }

                pair.Value.EnsureSorted();
                foreach (TimeSeriesSample sample in pair.Value.Samples)
                {
                    if (sample.TimestampTicks >= startInclusiveTicks && sample.TimestampTicks < endExclusiveTicks)
                    {
                        results.Add(sample);
                    }
                }
            }

            return results;
        }
    }

    public bool TryGetChunkDescriptor(
        string seriesKey,
        long bucketStartTicks,
        out ChunkDescriptor? descriptor)
    {
        ValidateSeriesKey(seriesKey);
        lock (_gate)
        {
            if (TryGetEntry(seriesKey, bucketStartTicks, out ChunkEntry? entry) && entry is not null)
            {
                descriptor = entry.ToDescriptor(seriesKey);
                return true;
            }

            descriptor = null;
            return false;
        }
    }

    public IReadOnlyList<ChunkDescriptor> ListChunks(string seriesKey)
    {
        ValidateSeriesKey(seriesKey);
        lock (_gate)
        {
            if (!_seriesChunks.TryGetValue(seriesKey, out SortedDictionary<long, ChunkEntry>? buckets))
            {
                return Array.Empty<ChunkDescriptor>();
            }

            return buckets.Values.Select(entry => entry.ToDescriptor(seriesKey)).ToList();
        }
    }

    public IReadOnlyList<ChunkDescriptor> ListAllChunks()
    {
        lock (_gate)
        {
            List<ChunkDescriptor> descriptors = new List<ChunkDescriptor>();
            foreach (KeyValuePair<string, SortedDictionary<long, ChunkEntry>> series in _seriesChunks)
            {
                foreach (ChunkEntry entry in series.Value.Values)
                {
                    descriptors.Add(entry.ToDescriptor(series.Key));
                }
            }

            return descriptors;
        }
    }

    public IReadOnlyList<string> ListSeriesKeys()
    {
        lock (_gate)
        {
            return _seriesChunks.Keys.OrderBy(key => key, StringComparer.Ordinal).ToList();
        }
    }

    private bool TryGetEntry(string seriesKey, long bucketStartTicks, out ChunkEntry? entry)
    {
        if (_seriesChunks.TryGetValue(seriesKey, out SortedDictionary<long, ChunkEntry>? buckets) &&
            buckets.TryGetValue(bucketStartTicks, out entry))
        {
            return true;
        }

        entry = null;
        return false;
    }

    private static void ValidateSeriesKey(string seriesKey)
    {
        if (string.IsNullOrWhiteSpace(seriesKey))
        {
            throw new ArgumentException("Series key must not be null or whitespace.", nameof(seriesKey));
        }
    }

    private sealed class ChunkEntry
    {
        public ChunkEntry(long bucketStartTicks, long bucketEndTicks)
        {
            BucketStartTicks = bucketStartTicks;
            BucketEndTicks = bucketEndTicks;
            MinValue = double.PositiveInfinity;
            MaxValue = double.NegativeInfinity;
            IsSorted = true;
        }

        public long BucketStartTicks { get; }
        public long BucketEndTicks { get; }
        public List<TimeSeriesSample> Samples { get; } = new List<TimeSeriesSample>();
        public bool IsSealed { get; set; }
        public bool IsSorted { get; private set; }
        public double MinValue { get; private set; }
        public double MaxValue { get; private set; }
        public double SumValue { get; private set; }

        public void Add(TimeSeriesSample sample)
        {
            if (Samples.Count > 0 && sample.TimestampTicks < Samples[^1].TimestampTicks)
            {
                IsSorted = false;
            }

            Samples.Add(sample);
            if (sample.Value < MinValue)
            {
                MinValue = sample.Value;
            }

            if (sample.Value > MaxValue)
            {
                MaxValue = sample.Value;
            }

            SumValue += sample.Value;
        }

        public void EnsureSorted()
        {
            if (IsSorted || Samples.Count <= 1)
            {
                IsSorted = true;
                return;
            }

            Samples.Sort((left, right) => left.TimestampTicks.CompareTo(right.TimestampTicks));
            IsSorted = true;
        }

        public ChunkDescriptor ToDescriptor(string seriesKey)
        {
            double min = Samples.Count == 0 ? 0.0 : MinValue;
            double max = Samples.Count == 0 ? 0.0 : MaxValue;
            return new ChunkDescriptor(
                seriesKey,
                BucketStartTicks,
                BucketEndTicks,
                Samples.Count,
                IsSealed,
                min,
                max,
                SumValue);
        }
    }
}
