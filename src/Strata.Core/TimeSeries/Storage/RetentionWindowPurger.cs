using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.TimeSeries.Storage;

public sealed record RetentionPolicy(
    string? SeriesPrefix,
    long RetentionTicks,
    bool RequireSealed,
    int MinChunksToKeep);

public sealed record PurgeCandidate(
    string SeriesKey,
    long BucketStartTicks,
    long BucketEndTicks,
    int SampleCount,
    bool IsSealed,
    string PolicySource);

public sealed record PurgeReport(
    long AsOfTicks,
    int EvaluatedChunks,
    int PurgedChunks,
    long PurgedSamples,
    bool DryRun,
    IReadOnlyList<PurgeCandidate> Candidates);

public sealed class RetentionWindowPurger
{
    private readonly TimeBucketChunkStore _store;
    private readonly RetentionPolicy _defaultPolicy;
    private readonly Dictionary<string, RetentionPolicy> _seriesPolicies =
        new Dictionary<string, RetentionPolicy>(StringComparer.Ordinal);
    private readonly HashSet<(string SeriesKey, long BucketStartTicks)> _pinnedBuckets =
        new HashSet<(string SeriesKey, long BucketStartTicks)>();

    public RetentionWindowPurger(
        TimeBucketChunkStore store,
        long defaultRetentionTicks,
        bool requireSealedByDefault = false,
        int defaultMinChunksToKeep = 0)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        ValidatePolicyParameters(defaultRetentionTicks, defaultMinChunksToKeep);
        _defaultPolicy = new RetentionPolicy(
            null,
            defaultRetentionTicks,
            requireSealedByDefault,
            defaultMinChunksToKeep);
    }

    public RetentionPolicy DefaultPolicy => _defaultPolicy;

    public void SetSeriesPolicy(
        string seriesPrefix,
        long retentionTicks,
        bool requireSealed = false,
        int minChunksToKeep = 0)
    {
        if (string.IsNullOrWhiteSpace(seriesPrefix))
        {
            throw new ArgumentException("Series prefix must not be null or whitespace.", nameof(seriesPrefix));
        }

        ValidatePolicyParameters(retentionTicks, minChunksToKeep);
        _seriesPolicies[seriesPrefix] = new RetentionPolicy(
            seriesPrefix,
            retentionTicks,
            requireSealed,
            minChunksToKeep);
    }

    public bool RemoveSeriesPolicy(string seriesPrefix)
    {
        if (string.IsNullOrWhiteSpace(seriesPrefix))
        {
            throw new ArgumentException("Series prefix must not be null or whitespace.", nameof(seriesPrefix));
        }

        return _seriesPolicies.Remove(seriesPrefix);
    }

    public void PinBucket(string seriesKey, long bucketStartTicks)
    {
        if (string.IsNullOrWhiteSpace(seriesKey))
        {
            throw new ArgumentException("Series key must not be null or whitespace.", nameof(seriesKey));
        }

        _pinnedBuckets.Add((seriesKey, bucketStartTicks));
    }

    public bool UnpinBucket(string seriesKey, long bucketStartTicks)
    {
        if (string.IsNullOrWhiteSpace(seriesKey))
        {
            throw new ArgumentException("Series key must not be null or whitespace.", nameof(seriesKey));
        }

        return _pinnedBuckets.Remove((seriesKey, bucketStartTicks));
    }

    public bool IsPinned(string seriesKey, long bucketStartTicks)
    {
        return _pinnedBuckets.Contains((seriesKey, bucketStartTicks));
    }

    public RetentionPolicy ResolvePolicy(string seriesKey)
    {
        RetentionPolicy? bestMatch = null;
        int bestLength = -1;

        foreach (KeyValuePair<string, RetentionPolicy> pair in _seriesPolicies)
        {
            if (seriesKey.StartsWith(pair.Key, StringComparison.Ordinal) && pair.Key.Length > bestLength)
            {
                bestLength = pair.Key.Length;
                bestMatch = pair.Value;
            }
        }

        return bestMatch ?? _defaultPolicy;
    }

    public PurgeReport Evaluate(long asOfTicks)
    {
        return ExecuteInternal(asOfTicks, dryRun: true);
    }

    public PurgeReport Purge(long asOfTicks)
    {
        return ExecuteInternal(asOfTicks, dryRun: false);
    }

    private PurgeReport ExecuteInternal(long asOfTicks, bool dryRun)
    {
        IReadOnlyList<string> seriesKeys = _store.ListSeriesKeys();
        List<PurgeCandidate> candidates = new List<PurgeCandidate>();
        int evaluatedChunks = 0;
        int purgedChunks = 0;
        long purgedSamples = 0;

        foreach (string seriesKey in seriesKeys)
        {
            IReadOnlyList<ChunkDescriptor> chunks = _store.ListChunks(seriesKey);
            evaluatedChunks += chunks.Count;
            if (chunks.Count == 0)
            {
                continue;
            }

            RetentionPolicy policy = ResolvePolicy(seriesKey);
            int removableCount = Math.Max(0, chunks.Count - policy.MinChunksToKeep);
            long cutoffTicks = asOfTicks - policy.RetentionTicks;
            string source = policy.SeriesPrefix is null ? "default" : $"prefix:{policy.SeriesPrefix}";

            for (int index = 0; index < removableCount; index++)
            {
                ChunkDescriptor chunk = chunks[index];
                if (chunk.BucketEndTicks > cutoffTicks)
                {
                    continue;
                }

                if (policy.RequireSealed && !chunk.IsSealed)
                {
                    continue;
                }

                if (_pinnedBuckets.Contains((chunk.SeriesKey, chunk.BucketStartTicks)))
                {
                    continue;
                }

                candidates.Add(new PurgeCandidate(
                    chunk.SeriesKey,
                    chunk.BucketStartTicks,
                    chunk.BucketEndTicks,
                    chunk.SampleCount,
                    chunk.IsSealed,
                    source));

                if (!dryRun && _store.RemoveChunk(chunk.SeriesKey, chunk.BucketStartTicks))
                {
                    purgedChunks += 1;
                    purgedSamples += chunk.SampleCount;
                }
            }
        }

        return new PurgeReport(
            asOfTicks,
            evaluatedChunks,
            dryRun ? 0 : purgedChunks,
            dryRun ? 0 : purgedSamples,
            dryRun,
            candidates);
    }

    private static void ValidatePolicyParameters(long retentionTicks, int minChunksToKeep)
    {
        if (retentionTicks <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(retentionTicks),
                retentionTicks,
                "Retention ticks must be greater than zero.");
        }

        if (minChunksToKeep < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(minChunksToKeep),
                minChunksToKeep,
                "Minimum chunks to keep cannot be negative.");
        }
    }
}
