using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Maintenance.Rebuild;

public sealed record OverflowChunk(
    long ChunkId,
    int SizeBytes,
    long CreatedAtEpochSeconds,
    long? NextChunkId = null);

public sealed record MainTupleReference(long TupleId, long RootOverflowChunkId);

public sealed record OrphanScanReport(
    int TotalChunks,
    int ReachableChunks,
    int OrphanChunks,
    int EligibleForReclaim,
    int DeferredByGracePeriod,
    int BrokenLinkCount,
    int CycleCount,
    IReadOnlyList<long> ReclaimableChunkIds,
    IReadOnlyList<string> Anomalies);

public sealed record OrphanReclaimResult(
    int ReclaimedCount,
    long ReclaimedBytes,
    int RemainingChunks,
    IReadOnlyList<long> ReclaimedChunkIds,
    IReadOnlyList<string> Anomalies);

public sealed class OrphanOverflowCollector
{
    private readonly long _gracePeriodSeconds;

    public OrphanOverflowCollector(long gracePeriodSeconds = 60)
    {
        if (gracePeriodSeconds < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(gracePeriodSeconds), "Grace period must be non-negative.");
        }

        _gracePeriodSeconds = gracePeriodSeconds;
    }

    public long GracePeriodSeconds => _gracePeriodSeconds;

    public OrphanScanReport Scan(
        IReadOnlyCollection<OverflowChunk> chunks,
        IEnumerable<MainTupleReference> references,
        long currentEpochSeconds)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        ArgumentNullException.ThrowIfNull(references);

        Dictionary<long, OverflowChunk> chunkMap = BuildChunkMap(chunks);
        HashSet<long> reachable = [];
        List<string> anomalies = [];
        int brokenLinks = 0;
        int cycles = 0;

        foreach (MainTupleReference reference in references)
        {
            ArgumentNullException.ThrowIfNull(reference);
            TraceChain(
                reference.TupleId,
                reference.RootOverflowChunkId,
                chunkMap,
                reachable,
                anomalies,
                ref brokenLinks,
                ref cycles);
        }

        List<long> reclaimable = [];
        int orphanCount = 0;
        int deferredCount = 0;

        foreach (OverflowChunk chunk in chunks
                     .OrderBy(c => c.CreatedAtEpochSeconds)
                     .ThenBy(c => c.ChunkId))
        {
            if (reachable.Contains(chunk.ChunkId))
            {
                continue;
            }

            orphanCount++;
            long age = currentEpochSeconds - chunk.CreatedAtEpochSeconds;
            if (age >= _gracePeriodSeconds)
            {
                reclaimable.Add(chunk.ChunkId);
            }
            else
            {
                deferredCount++;
            }
        }

        return new OrphanScanReport(
            TotalChunks: chunks.Count,
            ReachableChunks: reachable.Count,
            OrphanChunks: orphanCount,
            EligibleForReclaim: reclaimable.Count,
            DeferredByGracePeriod: deferredCount,
            BrokenLinkCount: brokenLinks,
            CycleCount: cycles,
            ReclaimableChunkIds: reclaimable,
            Anomalies: anomalies);
    }

    public OrphanReclaimResult Collect(
        IReadOnlyCollection<OverflowChunk> chunks,
        IEnumerable<MainTupleReference> references,
        long currentEpochSeconds,
        int maxReclaimCount = int.MaxValue)
    {
        if (maxReclaimCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxReclaimCount), "maxReclaimCount must be positive.");
        }

        OrphanScanReport scan = Scan(chunks, references, currentEpochSeconds);
        Dictionary<long, OverflowChunk> chunkMap = BuildChunkMap(chunks);

        List<long> reclaimedIds = scan.ReclaimableChunkIds
            .Take(maxReclaimCount)
            .ToList();

        long reclaimedBytes = 0;
        foreach (long chunkId in reclaimedIds)
        {
            reclaimedBytes += chunkMap[chunkId].SizeBytes;
        }

        return new OrphanReclaimResult(
            ReclaimedCount: reclaimedIds.Count,
            ReclaimedBytes: reclaimedBytes,
            RemainingChunks: chunks.Count - reclaimedIds.Count,
            ReclaimedChunkIds: reclaimedIds,
            Anomalies: scan.Anomalies);
    }

    public IReadOnlyList<long> ValidateChainIntegrity(IReadOnlyCollection<OverflowChunk> chunks, long rootChunkId)
    {
        ArgumentNullException.ThrowIfNull(chunks);

        Dictionary<long, OverflowChunk> chunkMap = BuildChunkMap(chunks);
        List<long> chain = [];
        HashSet<long> visited = [];
        long? cursor = rootChunkId;

        while (cursor.HasValue)
        {
            long id = cursor.Value;
            if (!visited.Add(id))
            {
                throw new InvalidOperationException($"Cycle detected in overflow chain at chunk {id}.");
            }

            if (!chunkMap.TryGetValue(id, out OverflowChunk? chunk))
            {
                throw new InvalidOperationException($"Broken link in overflow chain: chunk {id} not found.");
            }

            chain.Add(id);
            cursor = chunk.NextChunkId;
        }

        return chain;
    }

    public double ComputeWasteRatio(
        IReadOnlyCollection<OverflowChunk> chunks,
        IEnumerable<MainTupleReference> references,
        long currentEpochSeconds)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        ArgumentNullException.ThrowIfNull(references);

        if (chunks.Count == 0)
        {
            return 0.0;
        }

        Dictionary<long, OverflowChunk> chunkMap = BuildChunkMap(chunks);
        OrphanScanReport report = Scan(chunks, references, currentEpochSeconds);

        long totalBytes = chunks.Sum(c => (long)c.SizeBytes);
        if (totalBytes == 0)
        {
            return 0.0;
        }

        long orphanBytes = report.ReclaimableChunkIds.Sum(id => (long)chunkMap[id].SizeBytes);
        return Math.Clamp((double)orphanBytes / totalBytes, 0.0, 1.0);
    }

    private static Dictionary<long, OverflowChunk> BuildChunkMap(IReadOnlyCollection<OverflowChunk> chunks)
    {
        Dictionary<long, OverflowChunk> map = new(chunks.Count);
        foreach (OverflowChunk chunk in chunks)
        {
            ArgumentNullException.ThrowIfNull(chunk);
            if (chunk.SizeBytes <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(chunks), $"Chunk {chunk.ChunkId} must have positive size.");
            }

            if (!map.TryAdd(chunk.ChunkId, chunk))
            {
                throw new InvalidOperationException($"Duplicate overflow chunk ID detected: {chunk.ChunkId}.");
            }
        }

        return map;
    }

    private static void TraceChain(
        long tupleId,
        long rootChunkId,
        IReadOnlyDictionary<long, OverflowChunk> chunkMap,
        HashSet<long> globalReachable,
        List<string> anomalies,
        ref int brokenLinks,
        ref int cycles)
    {
        HashSet<long> activePath = [];
        long? cursor = rootChunkId;

        while (cursor.HasValue)
        {
            long chunkId = cursor.Value;
            if (!activePath.Add(chunkId))
            {
                cycles++;
                anomalies.Add($"Tuple {tupleId} overflow chain contains cycle at chunk {chunkId}.");
                return;
            }

            if (!chunkMap.TryGetValue(chunkId, out OverflowChunk? chunk))
            {
                brokenLinks++;
                anomalies.Add($"Tuple {tupleId} overflow chain has broken link to missing chunk {chunkId}.");
                return;
            }

            globalReachable.Add(chunkId);
            cursor = chunk.NextChunkId;
        }
    }
}
