using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.TimeSeries.Queries;

public sealed class LastObservationCarryForward
{
    public readonly record struct Sample(long TimestampMs, double? Value);

    public readonly record struct SeriesSample(string SeriesKey, long TimestampMs, double? Value);

    public readonly record struct LocfPoint(
        long TimestampMs,
        double? Value,
        bool IsCarried,
        long? SourceTimestampMs,
        long StalenessMs);

    public sealed record LocfOptions(
        long? MaxCarryDistanceMs = null,
        double? InitialFallbackValue = null,
        bool ResetOnExpired = true,
        bool SortByTimestamp = false);

    public sealed record LocfResult(
        IReadOnlyList<LocfPoint> Points,
        int ObservedCount,
        int CarriedCount,
        int ExpiredCount,
        long MaxObservedStalenessMs);

    public LocfResult Apply(IReadOnlyList<Sample> samples, LocfOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(samples);
        LocfOptions effective = options ?? new LocfOptions();
        ValidateOptions(effective);

        if (samples.Count == 0)
        {
            return new LocfResult(Array.Empty<LocfPoint>(), 0, 0, 0, 0);
        }

        IReadOnlyList<Sample> ordered = PrepareSamples(samples, effective.SortByTimestamp);
        ValidateFiniteValues(ordered);

        List<LocfPoint> output = new(ordered.Count);
        double? lastValue = effective.InitialFallbackValue;
        long? lastTimestampMs = null;
        int observedCount = 0;
        int carriedCount = 0;
        int expiredCount = 0;
        long maxStaleness = 0;

        for (int i = 0; i < ordered.Count; i++)
        {
            Sample sample = ordered[i];
            if (sample.Value.HasValue)
            {
                lastValue = sample.Value.Value;
                lastTimestampMs = sample.TimestampMs;
                output.Add(new LocfPoint(sample.TimestampMs, sample.Value.Value, false, sample.TimestampMs, 0));
                observedCount++;
                continue;
            }

            if (!lastValue.HasValue)
            {
                output.Add(new LocfPoint(sample.TimestampMs, null, false, null, 0));
                continue;
            }

            if (lastTimestampMs.HasValue)
            {
                long staleness = sample.TimestampMs - lastTimestampMs.Value;
                if (effective.MaxCarryDistanceMs.HasValue && staleness > effective.MaxCarryDistanceMs.Value)
                {
                    expiredCount++;
                    if (effective.ResetOnExpired)
                    {
                        lastValue = null;
                        lastTimestampMs = null;
                    }

                    output.Add(new LocfPoint(sample.TimestampMs, null, false, null, staleness));
                    continue;
                }

                if (staleness > maxStaleness)
                {
                    maxStaleness = staleness;
                }

                carriedCount++;
                output.Add(new LocfPoint(sample.TimestampMs, lastValue.Value, true, lastTimestampMs.Value, staleness));
            }
            else
            {
                carriedCount++;
                output.Add(new LocfPoint(sample.TimestampMs, lastValue.Value, true, null, 0));
            }
        }

        return new LocfResult(output, observedCount, carriedCount, expiredCount, maxStaleness);
    }

    public LocfResult ApplyToBuckets(
        IReadOnlyList<Sample> samples,
        long rangeStartMs,
        long rangeEndMs,
        long bucketWidthMs,
        LocfOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(samples);
        if (bucketWidthMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bucketWidthMs), "Bucket width must be positive.");
        }

        if (rangeEndMs < rangeStartMs)
        {
            throw new ArgumentException("Range end must be greater than or equal to range start.", nameof(rangeEndMs));
        }

        Dictionary<long, double?> bucketMap = new();
        for (int i = 0; i < samples.Count; i++)
        {
            Sample sample = samples[i];
            if (sample.Value.HasValue && !double.IsFinite(sample.Value.Value))
            {
                throw new ArgumentException($"Sample at index {i} has a non-finite value.", nameof(samples));
            }

            long aligned = TimeBucketGapFiller.AlignToBucket(sample.TimestampMs, bucketWidthMs);
            if (aligned >= rangeStartMs && aligned <= rangeEndMs)
            {
                bucketMap[aligned] = sample.Value;
            }
        }

        long alignedStart = TimeBucketGapFiller.AlignToBucket(rangeStartMs, bucketWidthMs);
        long alignedEnd = TimeBucketGapFiller.AlignToBucket(rangeEndMs, bucketWidthMs);
        List<Sample> grid = new();
        for (long ts = alignedStart; ts <= alignedEnd; ts += bucketWidthMs)
        {
            bucketMap.TryGetValue(ts, out double? val);
            grid.Add(new Sample(ts, val));
            if (ts > alignedEnd - bucketWidthMs)
            {
                break;
            }
        }

        return Apply(grid, options);
    }

    public IReadOnlyDictionary<string, LocfResult> ApplyBySeries(
        IReadOnlyList<SeriesSample> samples,
        LocfOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(samples);
        LocfOptions effective = options ?? new LocfOptions();
        ValidateOptions(effective);

        Dictionary<string, List<Sample>> grouped = new(StringComparer.Ordinal);
        for (int i = 0; i < samples.Count; i++)
        {
            SeriesSample entry = samples[i];
            if (string.IsNullOrWhiteSpace(entry.SeriesKey))
            {
                throw new ArgumentException($"Sample at index {i} has a null or empty series key.", nameof(samples));
            }

            if (!grouped.TryGetValue(entry.SeriesKey, out List<Sample>? list))
            {
                list = new List<Sample>();
                grouped[entry.SeriesKey] = list;
            }

            list.Add(new Sample(entry.TimestampMs, entry.Value));
        }

        Dictionary<string, LocfResult> results = new(StringComparer.Ordinal);
        foreach (KeyValuePair<string, List<Sample>> pair in grouped)
        {
            results[pair.Key] = Apply(pair.Value, effective);
        }

        return results;
    }

    public int MaxConsecutiveCarries(IReadOnlyList<LocfPoint> points)
    {
        ArgumentNullException.ThrowIfNull(points);
        int maxRun = 0;
        int currentRun = 0;

        for (int i = 0; i < points.Count; i++)
        {
            if (points[i].IsCarried)
            {
                currentRun++;
                if (currentRun > maxRun)
                {
                    maxRun = currentRun;
                }
            }
            else
            {
                currentRun = 0;
            }
        }

        return maxRun;
    }

    private static IReadOnlyList<Sample> PrepareSamples(IReadOnlyList<Sample> samples, bool sortByTimestamp)
    {
        if (sortByTimestamp)
        {
            return samples.OrderBy(s => s.TimestampMs).ToList();
        }

        for (int i = 1; i < samples.Count; i++)
        {
            if (samples[i].TimestampMs < samples[i - 1].TimestampMs)
            {
                throw new ArgumentException(
                    $"Samples must be sorted by ascending timestamp; index {i} precedes index {i - 1}.",
                    nameof(samples));
            }
        }

        return samples;
    }

    private static void ValidateOptions(LocfOptions options)
    {
        if (options.MaxCarryDistanceMs.HasValue && options.MaxCarryDistanceMs.Value < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Max carry distance cannot be negative.");
        }

        if (options.InitialFallbackValue.HasValue && !double.IsFinite(options.InitialFallbackValue.Value))
        {
            throw new ArgumentException("Initial fallback value must be finite.", nameof(options));
        }
    }

    private static void ValidateFiniteValues(IReadOnlyList<Sample> samples)
    {
        for (int i = 0; i < samples.Count; i++)
        {
            double? value = samples[i].Value;
            if (value.HasValue && !double.IsFinite(value.Value))
            {
                throw new ArgumentException($"Sample at index {i} contains a non-finite value.", nameof(samples));
            }
        }
    }
}
