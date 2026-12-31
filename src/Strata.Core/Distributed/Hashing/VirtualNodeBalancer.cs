using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Distributed.Hashing;

public sealed record NodeLoadStats(
    string NodeId,
    int Weight,
    int VirtualNodeCount,
    double OwnedArcFraction,
    double ExpectedArcFraction,
    double SkewRatio,
    long AssignedKeyCount);

public sealed record BalanceReport(
    IReadOnlyList<NodeLoadStats> Nodes,
    double MaxSkewRatio,
    double MinSkewRatio,
    double CoefficientOfVariation,
    double JainFairnessIndex,
    bool IsBalanced,
    double Tolerance);

public sealed record VirtualNodeAdjustment(
    string NodeId,
    int CurrentVirtualNodes,
    int RecommendedVirtualNodes,
    int Delta,
    string Reason);

public sealed class VirtualNodeBalancer
{
    private const double RingSpace = 18446744073709551616.0;

    public BalanceReport EvaluateRing(ConsistentHashRing ring, double tolerance = 0.15)
    {
        ArgumentNullException.ThrowIfNull(ring);
        ValidateTolerance(tolerance);

        IReadOnlyList<RingNodeInfo> nodes = ring.GetNodes();
        if (nodes.Count == 0)
        {
            return new BalanceReport(Array.Empty<NodeLoadStats>(), 0.0, 0.0, 0.0, 1.0, true, tolerance);
        }

        IReadOnlyList<VirtualNodeEntry> tokens = ring.GetTokens();
        Dictionary<string, double> ownedArcs = new(StringComparer.Ordinal);
        foreach (RingNodeInfo node in nodes)
        {
            ownedArcs[node.NodeId] = 0.0;
        }

        for (int i = 0; i < tokens.Count; i++)
        {
            ulong start = i == 0 ? tokens[^1].Token : tokens[i - 1].Token;
            ulong end = tokens[i].Token;
            ulong distance = tokens.Count == 1 ? ulong.MaxValue : unchecked(end - start);
            double fraction = tokens.Count == 1 ? 1.0 : distance / RingSpace;
            ownedArcs[tokens[i].NodeId] += fraction;
        }

        double totalWeight = nodes.Sum(static n => (double)n.Weight);
        List<NodeLoadStats> stats = new(nodes.Count);

        foreach (RingNodeInfo node in nodes)
        {
            double expected = node.Weight / totalWeight;
            double owned = ownedArcs[node.NodeId];
            double skew = expected > 0.0 ? owned / expected : 0.0;
            stats.Add(new NodeLoadStats(
                node.NodeId,
                node.Weight,
                node.VirtualNodeCount,
                owned,
                expected,
                skew,
                0L));
        }

        return BuildReport(stats, tolerance);
    }

    public BalanceReport EvaluateKeyDistribution(
        ConsistentHashRing ring,
        IEnumerable<string> keys,
        double tolerance = 0.15)
    {
        ArgumentNullException.ThrowIfNull(ring);
        ArgumentNullException.ThrowIfNull(keys);
        ValidateTolerance(tolerance);

        IReadOnlyList<RingNodeInfo> nodes = ring.GetNodes();
        if (nodes.Count == 0)
        {
            return new BalanceReport(Array.Empty<NodeLoadStats>(), 0.0, 0.0, 0.0, 1.0, true, tolerance);
        }

        Dictionary<string, long> keyCounts = new(StringComparer.Ordinal);
        foreach (RingNodeInfo node in nodes)
        {
            keyCounts[node.NodeId] = 0L;
        }

        long totalKeys = 0L;
        foreach (string key in keys)
        {
            if (key is null)
            {
                throw new ArgumentException("Key sequence must not contain null entries.", nameof(keys));
            }

            string owner = ring.GetNode(key);
            keyCounts[owner]++;
            totalKeys++;
        }

        double totalWeight = nodes.Sum(static n => (double)n.Weight);
        List<NodeLoadStats> stats = new(nodes.Count);

        foreach (RingNodeInfo node in nodes)
        {
            double expected = node.Weight / totalWeight;
            long count = keyCounts[node.NodeId];
            double owned = totalKeys > 0 ? count / (double)totalKeys : 0.0;
            double skew = totalKeys > 0 && expected > 0.0 ? owned / expected : 1.0;
            stats.Add(new NodeLoadStats(
                node.NodeId,
                node.Weight,
                node.VirtualNodeCount,
                owned,
                expected,
                skew,
                count));
        }

        return BuildReport(stats, tolerance);
    }

    public IReadOnlyList<VirtualNodeAdjustment> RecommendAdjustments(
        ConsistentHashRing ring,
        BalanceReport report,
        int minVirtualNodes = 8,
        int maxVirtualNodes = 2048)
    {
        ArgumentNullException.ThrowIfNull(ring);
        ArgumentNullException.ThrowIfNull(report);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(minVirtualNodes);
        if (maxVirtualNodes < minVirtualNodes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxVirtualNodes),
                "Maximum virtual nodes must be greater than or equal to minimum virtual nodes.");
        }

        List<VirtualNodeAdjustment> adjustments = new();
        foreach (NodeLoadStats node in report.Nodes)
        {
            if (node.SkewRatio <= 0.0)
            {
                int boosted = Math.Min(maxVirtualNodes, Math.Max(minVirtualNodes, node.VirtualNodeCount * 2));
                if (boosted != node.VirtualNodeCount)
                {
                    adjustments.Add(new VirtualNodeAdjustment(
                        node.NodeId,
                        node.VirtualNodeCount,
                        boosted,
                        boosted - node.VirtualNodeCount,
                        "Node owns no ring share; doubling virtual nodes to acquire tokens."));
                }

                continue;
            }

            double deviation = node.SkewRatio - 1.0;
            if (Math.Abs(deviation) <= report.Tolerance)
            {
                continue;
            }

            double scaleFactor = Math.Clamp(1.0 / node.SkewRatio, 0.5, 2.0);
            int rawTarget = (int)Math.Round(node.VirtualNodeCount * scaleFactor, MidpointRounding.AwayFromZero);
            int recommended = Math.Clamp(rawTarget, minVirtualNodes, maxVirtualNodes);
            int delta = recommended - node.VirtualNodeCount;

            if (delta == 0)
            {
                continue;
            }

            string reason = delta < 0
                ? $"Overloaded ({node.SkewRatio:F3}x expected share); reducing virtual nodes."
                : $"Underloaded ({node.SkewRatio:F3}x expected share); increasing virtual nodes.";

            adjustments.Add(new VirtualNodeAdjustment(
                node.NodeId,
                node.VirtualNodeCount,
                recommended,
                delta,
                reason));
        }

        return adjustments;
    }

    public int ApplyAdjustments(ConsistentHashRing ring, IReadOnlyList<VirtualNodeAdjustment> adjustments)
    {
        ArgumentNullException.ThrowIfNull(ring);
        ArgumentNullException.ThrowIfNull(adjustments);

        int applied = 0;
        foreach (VirtualNodeAdjustment adjustment in adjustments)
        {
            if (adjustment.Delta == 0)
            {
                continue;
            }

            if (!ring.ContainsNode(adjustment.NodeId))
            {
                throw new KeyNotFoundException(
                    $"Cannot apply adjustment; node '{adjustment.NodeId}' is not present in the ring.");
            }

            ring.UpdateVirtualNodeCount(adjustment.NodeId, adjustment.RecommendedVirtualNodes);
            applied++;
        }

        return applied;
    }

    public double ComputeEstimatedMigrationFraction(
        ConsistentHashRing before,
        ConsistentHashRing after,
        IEnumerable<string> sampleKeys)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        ArgumentNullException.ThrowIfNull(sampleKeys);

        long total = 0L;
        long moved = 0L;
        foreach (string key in sampleKeys)
        {
            if (key is null)
            {
                throw new ArgumentException("Sample keys must not contain null entries.", nameof(sampleKeys));
            }

            string oldOwner = before.GetNode(key);
            string newOwner = after.GetNode(key);
            total++;
            if (!StringComparer.Ordinal.Equals(oldOwner, newOwner))
            {
                moved++;
            }
        }

        return total == 0L ? 0.0 : moved / (double)total;
    }

    private static BalanceReport BuildReport(IReadOnlyList<NodeLoadStats> stats, double tolerance)
    {
        double minSkew = stats.Min(static s => s.SkewRatio);
        double maxSkew = stats.Max(static s => s.SkewRatio);
        double meanSkew = stats.Average(static s => s.SkewRatio);

        double variance = stats.Sum(s =>
        {
            double diff = s.SkewRatio - meanSkew;
            return diff * diff;
        }) / stats.Count;

        double stdDev = Math.Sqrt(variance);
        double cv = meanSkew > 0.0 ? stdDev / meanSkew : 0.0;

        double sum = stats.Sum(static s => s.SkewRatio);
        double sumSquares = stats.Sum(static s => s.SkewRatio * s.SkewRatio);
        double jain = sumSquares > 0.0 ? (sum * sum) / (stats.Count * sumSquares) : 1.0;

        bool isBalanced = stats.All(s => Math.Abs(s.SkewRatio - 1.0) <= tolerance);
        return new BalanceReport(stats, maxSkew, minSkew, cv, jain, isBalanced, tolerance);
    }

    private static void ValidateTolerance(double tolerance)
    {
        if (double.IsNaN(tolerance) || double.IsInfinity(tolerance) || tolerance < 0.0 || tolerance > 1.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(tolerance),
                tolerance,
                "Balance tolerance must be a finite number between 0.0 and 1.0.");
        }
    }
}
