using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Distributed.Hashing;

public sealed record PartitionMove(
    ulong RangeStartExclusive,
    ulong RangeEndInclusive,
    string SourceNodeId,
    string TargetNodeId,
    double EstimatedFraction,
    long EstimatedBytes);

public sealed record NodeTransferSummary(
    string NodeId,
    long OutgoingBytes,
    long IncomingBytes,
    int OutgoingRangeCount,
    int IncomingRangeCount);

public sealed record RebalanceConstraints(
    long TotalDatasetBytes = 0L,
    long MaxBytesPerMove = long.MaxValue,
    int MaxConcurrentMovesPerNode = 4,
    bool ExcludeZeroByteMoves = false);

public sealed record RebalancePlan(
    IReadOnlyList<PartitionMove> Moves,
    IReadOnlyList<NodeTransferSummary> NodeSummaries,
    double TotalMovedFraction,
    long TotalMovedBytes,
    int SourceNodeCount,
    int TargetNodeCount,
    bool RequiresMigration);

public sealed class PartitionRebalancePlanner
{
    private const double RingSpace = 18446744073709551616.0;

    public RebalancePlan CreatePlan(
        ConsistentHashRing currentRing,
        ConsistentHashRing targetRing,
        RebalanceConstraints? constraints = null)
    {
        ArgumentNullException.ThrowIfNull(currentRing);
        ArgumentNullException.ThrowIfNull(targetRing);

        RebalanceConstraints effective = constraints ?? new RebalanceConstraints();
        ValidateConstraints(effective);

        if (currentRing.NodeCount == 0 && targetRing.NodeCount == 0)
        {
            return EmptyPlan(0, 0);
        }

        if (currentRing.NodeCount == 0 || targetRing.NodeCount == 0)
        {
            throw new InvalidOperationException(
                "Both source and target hash rings must contain at least one node to plan a migration.");
        }

        ulong[] boundaries = BuildSortedBoundaryUnion(currentRing, targetRing);
        List<PartitionMove> rawMoves = new();

        for (int i = 0; i < boundaries.Length; i++)
        {
            ulong start = i == 0 ? boundaries[^1] : boundaries[i - 1];
            ulong end = boundaries[i];
            string sourceOwner = currentRing.GetNodeForToken(end);
            string targetOwner = targetRing.GetNodeForToken(end);

            if (StringComparer.Ordinal.Equals(sourceOwner, targetOwner))
            {
                continue;
            }

            ulong arcLength = boundaries.Length == 1 ? ulong.MaxValue : unchecked(end - start);
            double fraction = boundaries.Length == 1 ? 1.0 : arcLength / RingSpace;
            long estimatedBytes = effective.TotalDatasetBytes > 0L
                ? (long)Math.Round(effective.TotalDatasetBytes * fraction, MidpointRounding.AwayFromZero)
                : 0L;

            if (effective.ExcludeZeroByteMoves && estimatedBytes == 0L)
            {
                continue;
            }

            AppendOrCoalesceMove(rawMoves, start, end, sourceOwner, targetOwner, fraction, estimatedBytes);
        }

        List<PartitionMove> finalMoves = SplitOversizedMoves(rawMoves, effective.MaxBytesPerMove);
        IReadOnlyList<NodeTransferSummary> summaries = BuildSummaries(finalMoves);
        double totalFraction = finalMoves.Sum(static m => m.EstimatedFraction);
        long totalBytes = finalMoves.Sum(static m => m.EstimatedBytes);

        return new RebalancePlan(
            finalMoves,
            summaries,
            totalFraction,
            totalBytes,
            currentRing.NodeCount,
            targetRing.NodeCount,
            finalMoves.Count > 0);
    }

    public IReadOnlyList<IReadOnlyList<PartitionMove>> CreateBatches(
        RebalancePlan plan,
        int maxConcurrentMovesPerNode)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxConcurrentMovesPerNode);

        if (plan.Moves.Count == 0)
        {
            return Array.Empty<IReadOnlyList<PartitionMove>>();
        }

        List<PartitionMove> remaining = plan.Moves
            .OrderByDescending(static m => m.EstimatedBytes)
            .ThenByDescending(static m => m.EstimatedFraction)
            .ToList();

        List<IReadOnlyList<PartitionMove>> batches = new();
        while (remaining.Count > 0)
        {
            List<PartitionMove> currentBatch = new();
            Dictionary<string, int> activeCount = new(StringComparer.Ordinal);
            List<PartitionMove> deferred = new();

            foreach (PartitionMove move in remaining)
            {
                int srcActive = activeCount.GetValueOrDefault(move.SourceNodeId);
                int dstActive = activeCount.GetValueOrDefault(move.TargetNodeId);

                if (srcActive < maxConcurrentMovesPerNode && dstActive < maxConcurrentMovesPerNode)
                {
                    currentBatch.Add(move);
                    activeCount[move.SourceNodeId] = srcActive + 1;
                    activeCount[move.TargetNodeId] = dstActive + 1;
                }
                else
                {
                    deferred.Add(move);
                }
            }

            batches.Add(currentBatch);
            remaining = deferred;
        }

        return batches;
    }

    public IReadOnlyList<PartitionMove> FilterByNode(RebalancePlan plan, string nodeId)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);

        return plan.Moves
            .Where(m =>
                StringComparer.Ordinal.Equals(m.SourceNodeId, nodeId) ||
                StringComparer.Ordinal.Equals(m.TargetNodeId, nodeId))
            .ToArray();
    }

    public double EstimateCompletionSeconds(
        RebalancePlan plan,
        long bytesPerSecondPerNode,
        int maxConcurrentMovesPerNode)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytesPerSecondPerNode);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxConcurrentMovesPerNode);

        if (!plan.RequiresMigration || plan.TotalMovedBytes == 0L)
        {
            return 0.0;
        }

        IReadOnlyList<IReadOnlyList<PartitionMove>> batches = CreateBatches(plan, maxConcurrentMovesPerNode);
        double totalSeconds = 0.0;

        foreach (IReadOnlyList<PartitionMove> batch in batches)
        {
            Dictionary<string, long> perNodeBytes = new(StringComparer.Ordinal);
            foreach (PartitionMove move in batch)
            {
                perNodeBytes[move.SourceNodeId] = perNodeBytes.GetValueOrDefault(move.SourceNodeId) + move.EstimatedBytes;
                perNodeBytes[move.TargetNodeId] = perNodeBytes.GetValueOrDefault(move.TargetNodeId) + move.EstimatedBytes;
            }

            long bottleneck = perNodeBytes.Values.Max();
            totalSeconds += bottleneck / (double)bytesPerSecondPerNode;
        }

        return totalSeconds;
    }

    private static ulong[] BuildSortedBoundaryUnion(ConsistentHashRing currentRing, ConsistentHashRing targetRing)
    {
        HashSet<ulong> set = new();
        foreach (VirtualNodeEntry entry in currentRing.GetTokens())
        {
            set.Add(entry.Token);
        }

        foreach (VirtualNodeEntry entry in targetRing.GetTokens())
        {
            set.Add(entry.Token);
        }

        ulong[] sorted = set.ToArray();
        Array.Sort(sorted);
        return sorted;
    }

    private static void AppendOrCoalesceMove(
        List<PartitionMove> moves,
        ulong start,
        ulong end,
        string sourceOwner,
        string targetOwner,
        double fraction,
        long bytes)
    {
        if (moves.Count > 0)
        {
            PartitionMove previous = moves[^1];
            if (previous.RangeEndInclusive == start &&
                StringComparer.Ordinal.Equals(previous.SourceNodeId, sourceOwner) &&
                StringComparer.Ordinal.Equals(previous.TargetNodeId, targetOwner))
            {
                moves[^1] = previous with
                {
                    RangeEndInclusive = end,
                    EstimatedFraction = previous.EstimatedFraction + fraction,
                    EstimatedBytes = previous.EstimatedBytes + bytes
                };
                return;
            }
        }

        moves.Add(new PartitionMove(start, end, sourceOwner, targetOwner, fraction, bytes));
    }

    private static List<PartitionMove> SplitOversizedMoves(List<PartitionMove> moves, long maxBytesPerMove)
    {
        if (maxBytesPerMove == long.MaxValue)
        {
            return moves;
        }

        List<PartitionMove> result = new(moves.Count);
        foreach (PartitionMove move in moves)
        {
            if (move.EstimatedBytes <= maxBytesPerMove)
            {
                result.Add(move);
                continue;
            }

            int chunks = (int)Math.Ceiling(move.EstimatedBytes / (double)maxBytesPerMove);
            ulong totalArc = unchecked(move.RangeEndInclusive - move.RangeStartExclusive);
            ulong chunkArc = totalArc / (ulong)chunks;
            long remainingBytes = move.EstimatedBytes;
            double remainingFraction = move.EstimatedFraction;
            ulong cursor = move.RangeStartExclusive;

            for (int i = 0; i < chunks; i++)
            {
                bool isLast = i == chunks - 1;
                ulong nextEnd = isLast ? move.RangeEndInclusive : unchecked(cursor + chunkArc);
                long chunkBytes = isLast ? remainingBytes : Math.Min(maxBytesPerMove, remainingBytes);
                double chunkFraction = isLast ? remainingFraction : move.EstimatedFraction * (chunkBytes / (double)move.EstimatedBytes);

                result.Add(new PartitionMove(cursor, nextEnd, move.SourceNodeId, move.TargetNodeId, chunkFraction, chunkBytes));
                cursor = nextEnd;
                remainingBytes -= chunkBytes;
                remainingFraction -= chunkFraction;
            }
        }

        return result;
    }

    private static IReadOnlyList<NodeTransferSummary> BuildSummaries(IReadOnlyList<PartitionMove> moves)
    {
        Dictionary<string, (long OutBytes, long InBytes, int OutCount, int InCount)> map = new(StringComparer.Ordinal);
        foreach (PartitionMove move in moves)
        {
            var src = map.GetValueOrDefault(move.SourceNodeId);
            map[move.SourceNodeId] = (src.OutBytes + move.EstimatedBytes, src.InBytes, src.OutCount + 1, src.InCount);

            var dst = map.GetValueOrDefault(move.TargetNodeId);
            map[move.TargetNodeId] = (dst.OutBytes, dst.InBytes + move.EstimatedBytes, dst.OutCount, dst.InCount + 1);
        }

        return map
            .OrderBy(static kv => kv.Key, StringComparer.Ordinal)
            .Select(static kv => new NodeTransferSummary(
                kv.Key,
                kv.Value.OutBytes,
                kv.Value.InBytes,
                kv.Value.OutCount,
                kv.Value.InCount))
            .ToArray();
    }

    private static void ValidateConstraints(RebalanceConstraints constraints)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(constraints.TotalDatasetBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(constraints.MaxBytesPerMove);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(constraints.MaxConcurrentMovesPerNode);
    }

    private static RebalancePlan EmptyPlan(int sourceNodeCount, int targetNodeCount)
    {
        return new RebalancePlan(
            Array.Empty<PartitionMove>(),
            Array.Empty<NodeTransferSummary>(),
            0.0,
            0L,
            sourceNodeCount,
            targetNodeCount,
            false);
    }
}
