using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.TimeSeries.Storage;

public enum ChunkSealState
{
    Open,
    Sealing,
    Sealed,
    Failed
}

public sealed record SealPolicy(
    long BucketGraceTicks,
    long IdleTimeoutTicks,
    int MaxSamplesPerChunk);

public sealed record SealCandidate(
    string SeriesKey,
    long BucketStartTicks,
    string Reason);

public sealed record SealOperationResult(
    string SeriesKey,
    long BucketStartTicks,
    ChunkSealState State,
    int SampleCount,
    string? ErrorMessage);

public sealed class ChunkSealCoordinator
{
    private readonly TimeBucketChunkStore _store;
    private readonly SealPolicy _policy;
    private readonly Dictionary<(string SeriesKey, long BucketStartTicks), ChunkTrackingEntry> _entries =
        new Dictionary<(string SeriesKey, long BucketStartTicks), ChunkTrackingEntry>();

    public ChunkSealCoordinator(TimeBucketChunkStore store, SealPolicy policy)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));

        if (policy.BucketGraceTicks < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(policy),
                policy.BucketGraceTicks,
                "Bucket grace ticks cannot be negative.");
        }

        if (policy.IdleTimeoutTicks < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(policy),
                policy.IdleTimeoutTicks,
                "Idle timeout ticks cannot be negative.");
        }

        if (policy.MaxSamplesPerChunk <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(policy),
                policy.MaxSamplesPerChunk,
                "Max samples per chunk must be greater than zero.");
        }
    }

    public SealPolicy Policy => _policy;

    public void RecordWrite(string seriesKey, long bucketStartTicks, long observedAtTicks)
    {
        ValidateSeriesKey(seriesKey);
        (string SeriesKey, long BucketStartTicks) key = (seriesKey, bucketStartTicks);
        if (!_entries.TryGetValue(key, out ChunkTrackingEntry? entry))
        {
            entry = new ChunkTrackingEntry();
            _entries[key] = entry;
        }

        if (entry.State == ChunkSealState.Sealed)
        {
            throw new InvalidOperationException(
                $"Cannot record write for sealed chunk '{seriesKey}' at bucket {bucketStartTicks}.");
        }

        if (!entry.HasWriteTime || observedAtTicks > entry.LastWriteTicks)
        {
            entry.LastWriteTicks = observedAtTicks;
            entry.HasWriteTime = true;
        }

        entry.State = ChunkSealState.Open;
        entry.LastError = null;
    }

    public ChunkSealState GetState(string seriesKey, long bucketStartTicks)
    {
        ValidateSeriesKey(seriesKey);
        if (_entries.TryGetValue((seriesKey, bucketStartTicks), out ChunkTrackingEntry? entry))
        {
            return entry.State;
        }

        if (_store.TryGetChunkDescriptor(seriesKey, bucketStartTicks, out ChunkDescriptor? descriptor) &&
            descriptor is not null &&
            descriptor.IsSealed)
        {
            return ChunkSealState.Sealed;
        }

        return ChunkSealState.Open;
    }

    public string? GetLastError(string seriesKey, long bucketStartTicks)
    {
        ValidateSeriesKey(seriesKey);
        return _entries.TryGetValue((seriesKey, bucketStartTicks), out ChunkTrackingEntry? entry)
            ? entry.LastError
            : null;
    }

    public IReadOnlyList<SealCandidate> FindEligibleChunks(long nowTicks)
    {
        List<SealCandidate> eligible = new List<SealCandidate>();
        foreach (ChunkDescriptor chunk in _store.ListAllChunks())
        {
            if (chunk.IsSealed)
            {
                continue;
            }

            (string SeriesKey, long BucketStartTicks) key = (chunk.SeriesKey, chunk.BucketStartTicks);
            _entries.TryGetValue(key, out ChunkTrackingEntry? entry);

            if (chunk.SampleCount >= _policy.MaxSamplesPerChunk)
            {
                eligible.Add(new SealCandidate(chunk.SeriesKey, chunk.BucketStartTicks, "max_samples"));
                continue;
            }

            if (nowTicks >= chunk.BucketEndTicks + _policy.BucketGraceTicks)
            {
                eligible.Add(new SealCandidate(chunk.SeriesKey, chunk.BucketStartTicks, "bucket_grace_elapsed"));
                continue;
            }

            if (_policy.IdleTimeoutTicks > 0 &&
                entry is not null &&
                entry.HasWriteTime &&
                nowTicks - entry.LastWriteTicks >= _policy.IdleTimeoutTicks)
            {
                eligible.Add(new SealCandidate(chunk.SeriesKey, chunk.BucketStartTicks, "idle_timeout"));
            }
        }

        return eligible;
    }

    public SealOperationResult SealChunk(
        string seriesKey,
        long bucketStartTicks,
        Action<ChunkDescriptor>? onBeforeSeal = null)
    {
        ValidateSeriesKey(seriesKey);
        if (!_store.TryGetChunkDescriptor(seriesKey, bucketStartTicks, out ChunkDescriptor? descriptor) ||
            descriptor is null)
        {
            throw new InvalidOperationException(
                $"Chunk '{seriesKey}' at bucket {bucketStartTicks} does not exist.");
        }

        (string SeriesKey, long BucketStartTicks) key = (seriesKey, bucketStartTicks);
        if (!_entries.TryGetValue(key, out ChunkTrackingEntry? entry))
        {
            entry = new ChunkTrackingEntry();
            _entries[key] = entry;
        }

        if (descriptor.IsSealed || entry.State == ChunkSealState.Sealed)
        {
            entry.State = ChunkSealState.Sealed;
            entry.LastError = null;
            return new SealOperationResult(seriesKey, bucketStartTicks, ChunkSealState.Sealed, descriptor.SampleCount, null);
        }

        entry.State = ChunkSealState.Sealing;
        try
        {
            onBeforeSeal?.Invoke(descriptor);
            _store.SealChunk(seriesKey, bucketStartTicks);
            entry.State = ChunkSealState.Sealed;
            entry.LastError = null;
            return new SealOperationResult(seriesKey, bucketStartTicks, ChunkSealState.Sealed, descriptor.SampleCount, null);
        }
        catch (Exception ex)
        {
            entry.State = ChunkSealState.Failed;
            entry.LastError = ex.Message;
            return new SealOperationResult(seriesKey, bucketStartTicks, ChunkSealState.Failed, descriptor.SampleCount, ex.Message);
        }
    }

    public IReadOnlyList<SealOperationResult> SealEligible(
        long nowTicks,
        Action<ChunkDescriptor>? onBeforeSeal = null)
    {
        IReadOnlyList<SealCandidate> eligible = FindEligibleChunks(nowTicks);
        List<SealOperationResult> results = new List<SealOperationResult>(eligible.Count);
        foreach (SealCandidate candidate in eligible)
        {
            results.Add(SealChunk(candidate.SeriesKey, candidate.BucketStartTicks, onBeforeSeal));
        }

        return results;
    }

    public IReadOnlyList<SealOperationResult> RetryFailed(Action<ChunkDescriptor>? onBeforeSeal = null)
    {
        List<(string SeriesKey, long BucketStartTicks)> failedKeys = _entries
            .Where(pair => pair.Value.State == ChunkSealState.Failed)
            .Select(pair => pair.Key)
            .ToList();

        List<SealOperationResult> results = new List<SealOperationResult>(failedKeys.Count);
        foreach ((string seriesKey, long bucketStartTicks) in failedKeys)
        {
            results.Add(SealChunk(seriesKey, bucketStartTicks, onBeforeSeal));
        }

        return results;
    }

    private static void ValidateSeriesKey(string seriesKey)
    {
        if (string.IsNullOrWhiteSpace(seriesKey))
        {
            throw new ArgumentException("Series key must not be null or whitespace.", nameof(seriesKey));
        }
    }

    private sealed class ChunkTrackingEntry
    {
        public ChunkSealState State { get; set; } = ChunkSealState.Open;
        public long LastWriteTicks { get; set; }
        public bool HasWriteTime { get; set; }
        public string? LastError { get; set; }
    }
}
