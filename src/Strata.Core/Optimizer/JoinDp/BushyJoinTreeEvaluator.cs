using System;
using System.Collections.Generic;

namespace Strata.Core.Optimizer.JoinDp;

public sealed record JoinCostWeights(
    double CpuRowCost,
    double IoPageCost,
    double MemoryByteCost,
    double NetworkShuffleCost,
    double PageSizeBytes = 8192.0,
    double AvgRowBytes = 128.0);

public sealed record TreeEvaluationReport(
    double TotalCost,
    double TotalCpuCost,
    double TotalIoCost,
    double TotalMemoryCost,
    double PeakMemoryBytes,
    int TreeDepth,
    int InternalJoinCount,
    double BalanceRatio,
    bool IsBushy,
    IReadOnlyList<string> OperatorBreakdown);

public sealed class BushyJoinTreeEvaluator
{
    private readonly JoinCostWeights _weights;

    public BushyJoinTreeEvaluator(JoinCostWeights? weights = null)
    {
        _weights = weights ?? new JoinCostWeights(
            CpuRowCost: 0.01,
            IoPageCost: 1.0,
            MemoryByteCost: 0.0001,
            NetworkShuffleCost: 0.005,
            PageSizeBytes: 8192.0,
            AvgRowBytes: 128.0);

        if (_weights.CpuRowCost <= 0.0 ||
            _weights.IoPageCost <= 0.0 ||
            _weights.MemoryByteCost < 0.0 ||
            _weights.NetworkShuffleCost < 0.0 ||
            _weights.PageSizeBytes <= 0.0 ||
            _weights.AvgRowBytes <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(weights), "Cost weights must be positive (memory/shuffle >= 0).");
        }
    }

    public TreeEvaluationReport Evaluate(JoinOrderNode root)
    {
        ArgumentNullException.ThrowIfNull(root);

        double cpu = 0.0;
        double io = 0.0;
        double memory = 0.0;
        double peakMemory = 0.0;
        int internalJoins = 0;
        bool isBushy = false;
        var operators = new List<string>();

        Accumulate(root, ref cpu, ref io, ref memory, ref peakMemory, ref internalJoins, ref isBushy, operators);

        int maxDepth = ComputeMaxDepth(root);
        int minDepth = ComputeMinDepth(root);
        double balanceRatio = maxDepth > 0 ? (double)minDepth / maxDepth : 1.0;
        double totalCost = cpu + io + memory;

        return new TreeEvaluationReport(
            TotalCost: totalCost,
            TotalCpuCost: cpu,
            TotalIoCost: io,
            TotalMemoryCost: memory,
            PeakMemoryBytes: peakMemory,
            TreeDepth: maxDepth,
            InternalJoinCount: internalJoins,
            BalanceRatio: balanceRatio,
            IsBushy: isBushy,
            OperatorBreakdown: operators);
    }

    public double EstimateNodeCost(JoinOrderNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        (double cpu, double io, double mem, _) = ComputeNodeComponents(node);
        return cpu + io + mem;
    }

    public JoinOrderNode SelectCheaperTree(JoinOrderNode candidateA, JoinOrderNode candidateB)
    {
        ArgumentNullException.ThrowIfNull(candidateA);
        ArgumentNullException.ThrowIfNull(candidateB);

        TreeEvaluationReport reportA = Evaluate(candidateA);
        TreeEvaluationReport reportB = Evaluate(candidateB);

        const double epsilon = 1e-9;
        if (Math.Abs(reportA.TotalCost - reportB.TotalCost) > epsilon)
        {
            return reportA.TotalCost < reportB.TotalCost ? candidateA : candidateB;
        }

        if (Math.Abs(reportA.PeakMemoryBytes - reportB.PeakMemoryBytes) > epsilon)
        {
            return reportA.PeakMemoryBytes < reportB.PeakMemoryBytes ? candidateA : candidateB;
        }

        return reportA.TreeDepth <= reportB.TreeDepth ? candidateA : candidateB;
    }

    public double ComputeSpeedupRatio(JoinOrderNode baseline, JoinOrderNode candidate)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(candidate);

        double baseCost = Evaluate(baseline).TotalCost;
        double candCost = Evaluate(candidate).TotalCost;
        if (candCost <= 0.0)
        {
            throw new InvalidOperationException("Candidate tree cost must be positive to compute speedup.");
        }

        return baseCost / candCost;
    }

    public int ComputeLeafCount(JoinOrderNode root)
    {
        ArgumentNullException.ThrowIfNull(root);
        if (IsLeaf(root))
        {
            return 1;
        }

        int left = root.Left is not null ? ComputeLeafCount(root.Left) : 0;
        int right = root.Right is not null ? ComputeLeafCount(root.Right) : 0;
        return left + right;
    }

    public int ComputeMaxDepth(JoinOrderNode root)
    {
        ArgumentNullException.ThrowIfNull(root);
        if (IsLeaf(root))
        {
            return 1;
        }

        int left = root.Left is not null ? ComputeMaxDepth(root.Left) : 0;
        int right = root.Right is not null ? ComputeMaxDepth(root.Right) : 0;
        return 1 + Math.Max(left, right);
    }

    public int ComputeMinDepth(JoinOrderNode root)
    {
        ArgumentNullException.ThrowIfNull(root);
        if (IsLeaf(root))
        {
            return 1;
        }

        int left = root.Left is not null ? ComputeMinDepth(root.Left) : int.MaxValue;
        int right = root.Right is not null ? ComputeMinDepth(root.Right) : int.MaxValue;
        return 1 + Math.Min(left, right);
    }

    public IReadOnlyList<JoinOrderNode> CollectIntermediateNodes(JoinOrderNode root)
    {
        ArgumentNullException.ThrowIfNull(root);
        var result = new List<JoinOrderNode>();
        CollectIntermediates(root, result);
        return result;
    }

    private void Accumulate(
        JoinOrderNode node,
        ref double cpu,
        ref double io,
        ref double memory,
        ref double peakMemory,
        ref int internalJoins,
        ref bool isBushy,
        List<string> operators)
    {
        if (node.Left is not null)
        {
            Accumulate(node.Left, ref cpu, ref io, ref memory, ref peakMemory, ref internalJoins, ref isBushy, operators);
        }

        if (node.Right is not null)
        {
            Accumulate(node.Right, ref cpu, ref io, ref memory, ref peakMemory, ref internalJoins, ref isBushy, operators);
        }

        if (!IsLeaf(node))
        {
            internalJoins++;
            if (node.Left is not null && node.Right is not null && !IsLeaf(node.Left) && !IsLeaf(node.Right))
            {
                isBushy = true;
            }
        }

        (double nodeCpu, double nodeIo, double nodeMem, double nodePeakBytes) = ComputeNodeComponents(node);
        cpu += nodeCpu;
        io += nodeIo;
        memory += nodeMem;
        peakMemory = Math.Max(peakMemory, nodePeakBytes);
        operators.Add(node.OperatorName);
    }

    private (double Cpu, double Io, double Memory, double PeakBytes) ComputeNodeComponents(JoinOrderNode node)
    {
        double rows = Math.Max(1.0, node.EstimatedRows);
        if (IsLeaf(node))
        {
            double pages = Math.Max(1.0, Math.Ceiling((rows * _weights.AvgRowBytes) / _weights.PageSizeBytes));
            return (rows * _weights.CpuRowCost, pages * _weights.IoPageCost, 0.0, 0.0);
        }

        double leftRows = node.Left is not null ? Math.Max(1.0, node.Left.EstimatedRows) : 1.0;
        double rightRows = node.Right is not null ? Math.Max(1.0, node.Right.EstimatedRows) : 1.0;
        double buildBytes = Math.Min(leftRows, rightRows) * _weights.AvgRowBytes;
        double shuffleCost = (leftRows + rightRows) * _weights.NetworkShuffleCost * 0.1;

        return node.OperatorName switch
        {
            "HashJoin" => (
                (leftRows + rightRows + rows) * _weights.CpuRowCost * 1.2,
                shuffleCost,
                buildBytes * _weights.MemoryByteCost,
                buildBytes),
            "MergeJoin" => (
                ((leftRows * Math.Log2(Math.Max(2.0, leftRows))) + (rightRows * Math.Log2(Math.Max(2.0, rightRows)))) * _weights.CpuRowCost * 0.15 + (rows * _weights.CpuRowCost),
                shuffleCost * 0.5,
                (leftRows + rightRows) * _weights.AvgRowBytes * 0.25 * _weights.MemoryByteCost,
                (leftRows + rightRows) * _weights.AvgRowBytes * 0.25),
            "NestedLoop" => (
                leftRows * rightRows * _weights.CpuRowCost * 0.4,
                0.0,
                0.0,
                0.0),
            "CrossJoin" => (
                leftRows * rightRows * _weights.CpuRowCost,
                shuffleCost,
                0.0,
                0.0),
            _ => (
                (leftRows + rightRows) * _weights.CpuRowCost,
                shuffleCost,
                buildBytes * _weights.MemoryByteCost * 0.5,
                buildBytes * 0.5)
        };
    }

    private static void CollectIntermediates(JoinOrderNode node, List<JoinOrderNode> result)
    {
        if (IsLeaf(node))
        {
            return;
        }

        if (node.Left is not null)
        {
            CollectIntermediates(node.Left, result);
        }

        if (node.Right is not null)
        {
            CollectIntermediates(node.Right, result);
        }

        result.Add(node);
    }

    private static bool IsLeaf(JoinOrderNode node) => node.Left is null && node.Right is null;
}
