using System;
using System.Collections.Generic;
using System.Numerics;
using Strata.Core.Storage;

namespace Strata.Core.Buffer.Concurrency;

public readonly record struct BufferPageKey(int SpaceId, PageId PageId);

public readonly record struct PartitionFrameRange(int PartitionId, int StartFrameId, int FrameCount)
{
    public int EndFrameIdExclusive => StartFrameId + FrameCount;

    public bool ContainsFrame(int frameId) => frameId >= StartFrameId && frameId < EndFrameIdExclusive;
}

public sealed record PartitionStatsSnapshot(
    int PartitionId,
    int FrameCapacity,
    int ResidentCount,
    int FreeFrameCount,
    int PinnedCount,
    long Lookups,
    long Hits,
    long Misses,
    long Evictions,
    long ContentionEvents);

public sealed record PartitionSkewReport(
    int PartitionCount,
    long TotalLookups,
    double MeanLookupsPerPartition,
    double SkewRatio,
    int HottestPartitionId,
    int ColdestPartitionId,
    bool RebalanceRecommended);

public sealed record RepartitionMigrationPlan(
    int CurrentPartitions,
    int TargetPartitions,
    int TotalPagesEvaluated,
    int PagesMigrated,
    double MigrationRatio);

/// <summary>
/// Particiona o pool de buffers em shards independentes por hash determinístico de página,
/// reduzindo contenção na tabela de páginas e isolando despejos Clock por partição.
/// </summary>
public sealed class BufferPoolPartitioner
{
    private sealed class PartitionShard
    {
        public PartitionShard(int partitionId, int startFrameId, int frameCount)
        {
            PartitionId = partitionId;
            StartFrameId = startFrameId;
            FrameCount = frameCount;
            SlotKeys = new BufferPageKey[frameCount];
            Array.Fill(SlotKeys, new BufferPageKey(-1, PageId.Invalid));
            Occupied = new bool[frameCount];
            RefBits = new bool[frameCount];
            PinCounts = new int[frameCount];
        }

        public object Sync { get; } = new();
        public int PartitionId { get; }
        public int StartFrameId { get; }
        public int FrameCount { get; }
        public Dictionary<BufferPageKey, int> ResidentMap { get; } = new();
        public BufferPageKey[] SlotKeys { get; }
        public bool[] Occupied { get; }
        public bool[] RefBits { get; }
        public int[] PinCounts { get; }
        public int ClockHand { get; set; }
        public long Lookups { get; set; }
        public long Hits { get; set; }
        public long Misses { get; set; }
        public long Evictions { get; set; }
        public long ContentionEvents { get; set; }
    }

    private readonly int _totalFrames;
    private readonly int _partitionCount;
    private readonly uint _hashSeed;
    private readonly int _baseSliceSize;
    private readonly int _remainderSlices;
    private readonly PartitionShard[] _shards;

    public BufferPoolPartitioner(int totalFrames, int partitionCount, uint hashSeed = 0x9E3779B9u)
    {
        if (partitionCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(partitionCount), "Partition count must be >= 1.");
        }
        if (totalFrames < partitionCount)
        {
            throw new ArgumentOutOfRangeException(
                nameof(totalFrames),
                $"Total frames ({totalFrames}) must be >= partition count ({partitionCount}).");
        }

        _totalFrames = totalFrames;
        _partitionCount = partitionCount;
        _hashSeed = hashSeed;
        _baseSliceSize = totalFrames / partitionCount;
        _remainderSlices = totalFrames % partitionCount;
        _shards = new PartitionShard[partitionCount];

        int offset = 0;
        for (int i = 0; i < partitionCount; i++)
        {
            int count = _baseSliceSize + (i < _remainderSlices ? 1 : 0);
            _shards[i] = new PartitionShard(i, offset, count);
            offset += count;
        }
    }

    public int TotalFrames => _totalFrames;

    public int PartitionCount => _partitionCount;

    public int RoutePartition(PageId pageId, int spaceId = 0)
    {
        ValidatePageKey(pageId, spaceId);
        return ComputePartitionIndex(pageId, spaceId, _partitionCount, _hashSeed);
    }

    public PartitionFrameRange GetPartitionRange(int partitionId)
    {
        ValidatePartitionId(partitionId);
        PartitionShard shard = _shards[partitionId];
        return new PartitionFrameRange(shard.PartitionId, shard.StartFrameId, shard.FrameCount);
    }

    public int GetFramePartition(int frameId)
    {
        if (frameId < 0 || frameId >= _totalFrames)
        {
            throw new ArgumentOutOfRangeException(
                nameof(frameId),
                $"Frame id {frameId} out of bounds [0..{_totalFrames - 1}].");
        }

        int splitBoundary = _remainderSlices * (_baseSliceSize + 1);
        if (frameId < splitBoundary)
        {
            return frameId / (_baseSliceSize + 1);
        }
        return _remainderSlices + ((frameId - splitBoundary) / _baseSliceSize);
    }

    public bool TryPinPage(PageId pageId, int spaceId, out int frameId, out bool cacheHit)
    {
        ValidatePageKey(pageId, spaceId);
        int partitionId = ComputePartitionIndex(pageId, spaceId, _partitionCount, _hashSeed);
        PartitionShard shard = _shards[partitionId];
        BufferPageKey key = new(spaceId, pageId);

        lock (shard.Sync)
        {
            shard.Lookups += 1;
            if (shard.ResidentMap.TryGetValue(key, out int existingSlot))
            {
                shard.Hits += 1;
                shard.PinCounts[existingSlot] += 1;
                shard.RefBits[existingSlot] = true;
                frameId = shard.StartFrameId + existingSlot;
                cacheHit = true;
                return true;
            }

            shard.Misses += 1;
            int chosenSlot = FindFreeOrEvictableSlot(shard);
            if (chosenSlot < 0)
            {
                frameId = -1;
                cacheHit = false;
                return false;
            }

            if (shard.Occupied[chosenSlot])
            {
                BufferPageKey evictedKey = shard.SlotKeys[chosenSlot];
                shard.ResidentMap.Remove(evictedKey);
                shard.Evictions += 1;
            }

            shard.Occupied[chosenSlot] = true;
            shard.SlotKeys[chosenSlot] = key;
            shard.PinCounts[chosenSlot] = 1;
            shard.RefBits[chosenSlot] = true;
            shard.ResidentMap[key] = chosenSlot;

            frameId = shard.StartFrameId + chosenSlot;
            cacheHit = false;
            return true;
        }
    }

    public int PinPageOrThrow(PageId pageId, int spaceId, out bool cacheHit)
    {
        if (!TryPinPage(pageId, spaceId, out int frameId, out cacheHit))
        {
            int partitionId = RoutePartition(pageId, spaceId);
            throw new StrataStorageException(
                "ST3101",
                $"All frames in buffer partition {partitionId} are pinned; cannot admit page {pageId} (space {spaceId}).");
        }
        return frameId;
    }

    public bool UnpinPage(PageId pageId, int spaceId = 0)
    {
        ValidatePageKey(pageId, spaceId);
        int partitionId = ComputePartitionIndex(pageId, spaceId, _partitionCount, _hashSeed);
        PartitionShard shard = _shards[partitionId];
        BufferPageKey key = new(spaceId, pageId);

        lock (shard.Sync)
        {
            if (!shard.ResidentMap.TryGetValue(key, out int slot))
            {
                return false;
            }
            if (shard.PinCounts[slot] <= 0)
            {
                throw new StrataStorageException(
                    "ST3102",
                    $"Frame {shard.StartFrameId + slot} for page {pageId} (space {spaceId}) is already unpinned.");
            }
            shard.PinCounts[slot] -= 1;
            return true;
        }
    }

    public bool InvalidatePage(PageId pageId, int spaceId = 0)
    {
        ValidatePageKey(pageId, spaceId);
        int partitionId = ComputePartitionIndex(pageId, spaceId, _partitionCount, _hashSeed);
        PartitionShard shard = _shards[partitionId];
        BufferPageKey key = new(spaceId, pageId);

        lock (shard.Sync)
        {
            if (!shard.ResidentMap.TryGetValue(key, out int slot))
            {
                return false;
            }
            if (shard.PinCounts[slot] > 0)
            {
                throw new StrataStorageException(
                    "ST3103",
                    $"Cannot invalidate pinned page {pageId} (space {spaceId}, pinCount={shard.PinCounts[slot]}).");
            }

            shard.ResidentMap.Remove(key);
            shard.Occupied[slot] = false;
            shard.RefBits[slot] = false;
            shard.SlotKeys[slot] = new BufferPageKey(-1, PageId.Invalid);
            return true;
        }
    }

    public bool TryLookupFrame(PageId pageId, int spaceId, out int frameId)
    {
        ValidatePageKey(pageId, spaceId);
        int partitionId = ComputePartitionIndex(pageId, spaceId, _partitionCount, _hashSeed);
        PartitionShard shard = _shards[partitionId];
        BufferPageKey key = new(spaceId, pageId);

        lock (shard.Sync)
        {
            if (shard.ResidentMap.TryGetValue(key, out int slot))
            {
                frameId = shard.StartFrameId + slot;
                return true;
            }
            frameId = -1;
            return false;
        }
    }

    public void RecordContentionWait(int partitionId)
    {
        ValidatePartitionId(partitionId);
        PartitionShard shard = _shards[partitionId];
        lock (shard.Sync)
        {
            shard.ContentionEvents += 1;
        }
    }

    public PartitionStatsSnapshot GetPartitionStats(int partitionId)
    {
        ValidatePartitionId(partitionId);
        PartitionShard shard = _shards[partitionId];
        lock (shard.Sync)
        {
            int pinnedCount = 0;
            for (int i = 0; i < shard.FrameCount; i++)
            {
                if (shard.Occupied[i] && shard.PinCounts[i] > 0)
                {
                    pinnedCount += 1;
                }
            }

            int resident = shard.ResidentMap.Count;
            return new PartitionStatsSnapshot(
                shard.PartitionId,
                shard.FrameCount,
                resident,
                shard.FrameCount - resident,
                pinnedCount,
                shard.Lookups,
                shard.Hits,
                shard.Misses,
                shard.Evictions,
                shard.ContentionEvents);
        }
    }

    public IReadOnlyList<PartitionStatsSnapshot> GetAllPartitionStats()
    {
        PartitionStatsSnapshot[] results = new PartitionStatsSnapshot[_partitionCount];
        for (int i = 0; i < _partitionCount; i++)
        {
            results[i] = GetPartitionStats(i);
        }
        return results;
    }

    public PartitionSkewReport AnalyzeSkew(double skewThreshold = 2.0)
    {
        if (skewThreshold < 1.0 || double.IsNaN(skewThreshold) || double.IsInfinity(skewThreshold))
        {
            throw new ArgumentOutOfRangeException(nameof(skewThreshold), "Skew threshold must be >= 1.0.");
        }

        IReadOnlyList<PartitionStatsSnapshot> stats = GetAllPartitionStats();
        long totalLookups = 0;
        long maxLookups = long.MinValue;
        long minLookups = long.MaxValue;
        int hottestId = 0;
        int coldestId = 0;

        foreach (PartitionStatsSnapshot snap in stats)
        {
            totalLookups += snap.Lookups;
            if (snap.Lookups > maxLookups)
            {
                maxLookups = snap.Lookups;
                hottestId = snap.PartitionId;
            }
            if (snap.Lookups < minLookups)
            {
                minLookups = snap.Lookups;
                coldestId = snap.PartitionId;
            }
        }

        double mean = (double)totalLookups / _partitionCount;
        double skewRatio = mean <= 0.0 ? 1.0 : maxLookups / mean;
        bool rebalance = totalLookups >= _partitionCount * 4L && skewRatio >= skewThreshold;
        return new PartitionSkewReport(
            _partitionCount,
            totalLookups,
            mean,
            skewRatio,
            hottestId,
            coldestId,
            rebalance);
    }

    public RepartitionMigrationPlan PlanRepartition(int targetPartitionCount, IReadOnlyList<BufferPageKey> residentKeys)
    {
        ArgumentNullException.ThrowIfNull(residentKeys);
        if (targetPartitionCount < 1 || targetPartitionCount > _totalFrames)
        {
            throw new ArgumentOutOfRangeException(
                nameof(targetPartitionCount),
                $"Target partition count must be in [1..{_totalFrames}].");
        }

        int evaluated = 0;
        int migrated = 0;
        foreach (BufferPageKey key in residentKeys)
        {
            ValidatePageKey(key.PageId, key.SpaceId);
            evaluated += 1;
            int currentPid = ComputePartitionIndex(key.PageId, key.SpaceId, _partitionCount, _hashSeed);
            int targetPid = ComputePartitionIndex(key.PageId, key.SpaceId, targetPartitionCount, _hashSeed);
            if (currentPid != targetPid)
            {
                migrated += 1;
            }
        }

        double ratio = evaluated == 0 ? 0.0 : (double)migrated / evaluated;
        return new RepartitionMigrationPlan(_partitionCount, targetPartitionCount, evaluated, migrated, ratio);
    }

    private static int FindFreeOrEvictableSlot(PartitionShard shard)
    {
        int n = shard.FrameCount;
        if (shard.ResidentMap.Count < n)
        {
            for (int step = 0; step < n; step++)
            {
                int idx = (shard.ClockHand + step) % n;
                if (!shard.Occupied[idx])
                {
                    shard.ClockHand = (idx + 1) % n;
                    return idx;
                }
            }
        }

        for (int pass = 0; pass < n * 2; pass++)
        {
            int candidate = shard.ClockHand;
            shard.ClockHand = (candidate + 1) % n;

            if (!shard.Occupied[candidate])
            {
                return candidate;
            }
            if (shard.PinCounts[candidate] > 0)
            {
                continue;
            }
            if (shard.RefBits[candidate])
            {
                shard.RefBits[candidate] = false;
                continue;
            }
            return candidate;
        }

        return -1;
    }

    private static int ComputePartitionIndex(PageId pageId, int spaceId, int partitionCount, uint seed)
    {
        ulong combined = (unchecked((ulong)(uint)spaceId) << 32) | unchecked((uint)pageId.Value);
        combined ^= unchecked(seed * 0x9E3779B97F4A7C15UL);
        ulong mixed = Mix64(combined);

        if (BitOperations.IsPow2((uint)partitionCount))
        {
            return (int)(mixed & (ulong)(partitionCount - 1));
        }
        return (int)(mixed % (ulong)partitionCount);
    }

    private static ulong Mix64(ulong x)
    {
        unchecked
        {
            x ^= x >> 30;
            x *= 0xBF58476D1CE4E5B9UL;
            x ^= x >> 27;
            x *= 0x94D049BB133111EBUL;
            x ^= x >> 31;
            return x;
        }
    }

    private static void ValidatePageKey(PageId pageId, int spaceId)
    {
        if (!pageId.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), $"PageId must be valid (received {pageId}).");
        }
        if (spaceId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(spaceId), $"SpaceId cannot be negative (received {spaceId}).");
        }
    }

    private void ValidatePartitionId(int partitionId)
    {
        if (partitionId < 0 || partitionId >= _partitionCount)
        {
            throw new ArgumentOutOfRangeException(
                nameof(partitionId),
                $"Partition id {partitionId} out of bounds [0..{_partitionCount - 1}].");
        }
    }
}
