using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Strata.Core.Programmability.Tvf;

public sealed record PlanNodeInput(
    string NodeId,
    string OperatorName,
    string? RelationName,
    string? ParentNodeId,
    long EstimatedRows,
    long ActualRows,
    double EstimatedCost,
    double ActualTimeMs,
    long BuffersHit,
    long BuffersRead,
    long SpillBytes = 0,
    string? Predicate = null);

public sealed record ExplainStatRow(
    string NodeId,
    int Depth,
    string Path,
    string OperatorName,
    string? RelationName,
    long EstimatedRows,
    long ActualRows,
    double RowEstimateErrorFactor,
    double EstimatedCost,
    double SelfCost,
    double InclusiveTimeMs,
    double SelfTimeMs,
    double PercentOfTotalTime,
    double BufferHitRatio,
    long SpillBytes,
    bool IsBottleneck,
    bool HasMisestimate);

public sealed record ExplainStatsOptions(
    double BottleneckTimeShareThreshold = 0.25,
    double MisestimateFactorThreshold = 10.0);

public sealed record ExplainSummary(
    int NodeCount,
    int MaxDepth,
    double TotalTimeMs,
    double TotalCost,
    double OverallBufferHitRatio,
    long TotalSpillBytes,
    int BottleneckCount,
    int MisestimateCount,
    string? SlowestNodeId);

public sealed class ExplainStatsTableFunction
{
    public IReadOnlyList<ExplainStatRow> Analyze(
        IReadOnlyList<PlanNodeInput> nodes,
        ExplainStatsOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        if (nodes.Count == 0)
        {
            return Array.Empty<ExplainStatRow>();
        }

        ExplainStatsOptions effective = options ?? new ExplainStatsOptions();
        if (effective.BottleneckTimeShareThreshold <= 0 || effective.BottleneckTimeShareThreshold > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "BottleneckTimeShareThreshold must be in (0, 1].");
        }

        if (effective.MisestimateFactorThreshold < 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MisestimateFactorThreshold must be >= 1.0.");
        }

        Dictionary<string, PlanNodeInput> byId = new(StringComparer.Ordinal);
        Dictionary<string, List<PlanNodeInput>> childrenMap = new(StringComparer.Ordinal);

        foreach (PlanNodeInput node in nodes)
        {
            if (string.IsNullOrWhiteSpace(node.NodeId))
            {
                throw new ArgumentException("NodeId cannot be null or whitespace.", nameof(nodes));
            }

            if (!byId.TryAdd(node.NodeId, node))
            {
                throw new ArgumentException($"Duplicate plan NodeId '{node.NodeId}'.", nameof(nodes));
            }

            childrenMap[node.NodeId] = new List<PlanNodeInput>();
        }

        List<PlanNodeInput> roots = new();
        foreach (PlanNodeInput node in nodes)
        {
            if (string.IsNullOrEmpty(node.ParentNodeId))
            {
                roots.Add(node);
            }
            else if (byId.ContainsKey(node.ParentNodeId))
            {
                childrenMap[node.ParentNodeId].Add(node);
            }
            else
            {
                throw new InvalidOperationException(
                    $"Plan node '{node.NodeId}' references missing parent '{node.ParentNodeId}'.");
            }
        }

        if (roots.Count == 0)
        {
            throw new InvalidOperationException("Execution plan contains a cycle and has no root node.");
        }

        double totalRootTime = roots.Sum(r => Math.Max(0.0, r.ActualTimeMs));
        HashSet<string> visiting = new(StringComparer.Ordinal);
        HashSet<string> visited = new(StringComparer.Ordinal);
        List<ExplainStatRow> results = new(nodes.Count);

        foreach (PlanNodeInput root in roots)
        {
            Traverse(root, 0, root.NodeId, childrenMap, totalRootTime, effective, visiting, visited, results);
        }

        if (visited.Count != nodes.Count)
        {
            throw new InvalidOperationException("Execution plan contains a disconnected cycle.");
        }

        return results;
    }

    public ExplainSummary Summarize(IReadOnlyList<ExplainStatRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (rows.Count == 0)
        {
            return new ExplainSummary(0, 0, 0.0, 0.0, 1.0, 0, 0, 0, null);
        }

        double totalTime = rows.Where(r => r.Depth == 0).Sum(r => r.InclusiveTimeMs);
        double totalCost = rows.Where(r => r.Depth == 0).Sum(r => r.EstimatedCost);
        double avgHitRatio = rows.Average(r => r.BufferHitRatio);
        ExplainStatRow slowest = rows.OrderByDescending(r => r.SelfTimeMs).First();

        return new ExplainSummary(
            rows.Count,
            rows.Max(r => r.Depth),
            totalTime,
            totalCost,
            avgHitRatio,
            rows.Sum(r => r.SpillBytes),
            rows.Count(r => r.IsBottleneck),
            rows.Count(r => r.HasMisestimate),
            slowest.NodeId);
    }

    public IReadOnlyList<ExplainStatRow> FindBottlenecks(
        IReadOnlyList<PlanNodeInput> nodes,
        ExplainStatsOptions? options = null)
    {
        return Analyze(nodes, options)
            .Where(r => r.IsBottleneck)
            .OrderByDescending(r => r.SelfTimeMs)
            .ToList();
    }

    public IReadOnlyList<ExplainStatRow> FindMisestimates(
        IReadOnlyList<PlanNodeInput> nodes,
        double factorThreshold = 10.0)
    {
        return Analyze(nodes, new ExplainStatsOptions(MisestimateFactorThreshold: factorThreshold))
            .Where(r => r.HasMisestimate)
            .OrderByDescending(r => r.RowEstimateErrorFactor)
            .ToList();
    }

    public string FormatAsciiTable(IReadOnlyList<ExplainStatRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        StringBuilder sb = new();
        sb.AppendLine("NodeId | Depth | Operator | SelfMs | PctTime | EstErr | HitRatio | Flags");
        sb.AppendLine("-------+-------+----------+--------+---------+--------+----------+------");
        foreach (ExplainStatRow r in rows)
        {
            string flags = (r.IsBottleneck, r.HasMisestimate) switch
            {
                (true, true) => "BOTTLENECK,MISEST",
                (true, false) => "BOTTLENECK",
                (false, true) => "MISEST",
                _ => "-",
            };
            sb.AppendLine($"{r.NodeId} | {r.Depth} | {r.OperatorName} | {r.SelfTimeMs:F2} | {r.PercentOfTotalTime:P1} | {r.RowEstimateErrorFactor:F2}x | {r.BufferHitRatio:P1} | {flags}");
        }

        return sb.ToString();
    }

    private static void Traverse(
        PlanNodeInput node,
        int depth,
        string path,
        Dictionary<string, List<PlanNodeInput>> childrenMap,
        double totalRootTime,
        ExplainStatsOptions options,
        HashSet<string> visiting,
        HashSet<string> visited,
        List<ExplainStatRow> results)
    {
        if (!visiting.Add(node.NodeId))
        {
            throw new InvalidOperationException($"Cycle detected at plan node '{node.NodeId}'.");
        }

        List<PlanNodeInput> children = childrenMap[node.NodeId];
        double childTime = children.Sum(c => Math.Max(0.0, c.ActualTimeMs));
        double childCost = children.Sum(c => Math.Max(0.0, c.EstimatedCost));
        double selfTime = Math.Max(0.0, node.ActualTimeMs - childTime);
        double selfCost = Math.Max(0.0, node.EstimatedCost - childCost);
        double share = totalRootTime > 0.0 ? selfTime / totalRootTime : 0.0;
        double errorFactor = ComputeErrorFactor(node.EstimatedRows, node.ActualRows);
        long totalBuffers = node.BuffersHit + node.BuffersRead;
        double hitRatio = totalBuffers > 0 ? (double)node.BuffersHit / totalBuffers : 1.0;

        results.Add(new ExplainStatRow(
            node.NodeId,
            depth,
            path,
            node.OperatorName,
            node.RelationName,
            node.EstimatedRows,
            node.ActualRows,
            errorFactor,
            node.EstimatedCost,
            selfCost,
            node.ActualTimeMs,
            selfTime,
            share,
            hitRatio,
            node.SpillBytes,
            share >= options.BottleneckTimeShareThreshold,
            errorFactor >= options.MisestimateFactorThreshold));

        foreach (PlanNodeInput child in children)
        {
            Traverse(child, depth + 1, $"{path}/{child.NodeId}", childrenMap, totalRootTime, options, visiting, visited, results);
        }

        visiting.Remove(node.NodeId);
        visited.Add(node.NodeId);
    }

    private static double ComputeErrorFactor(long estimated, long actual)
    {
        long safeEst = Math.Max(0, estimated);
        long safeAct = Math.Max(0, actual);
        if (safeEst == safeAct)
        {
            return 1.0;
        }

        double high = Math.Max(safeEst, safeAct);
        double low = Math.Max(1.0, Math.Min(safeEst, safeAct));
        return high / low;
    }
}
