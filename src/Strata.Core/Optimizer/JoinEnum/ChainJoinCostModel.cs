using System;
using System.Collections.Generic;

namespace Strata.Core.Optimizer.JoinEnum
{
    public enum PhysicalJoinOperator
    {
        NestedLoop,
        HashJoin,
        SortMergeJoin
    }

    public sealed record ChainCostConfig(
        double CpuTupleCost,
        double CpuHashCost,
        double IoPageCost,
        double MemoryBudgetBytes,
        double SpillPenaltyFactor,
        double SortFactor)
    {
        public static ChainCostConfig Default { get; } = new(
            CpuTupleCost: 0.01,
            CpuHashCost: 0.025,
            IoPageCost: 1.0,
            MemoryBudgetBytes: 64.0 * 1024.0 * 1024.0,
            SpillPenaltyFactor: 3.2,
            SortFactor: 0.04);
    }

    public sealed record ChainJoinPlanNode(
        int StartIndex,
        int EndIndex,
        int SplitIndex,
        PhysicalJoinOperator Operator,
        double Cardinality,
        double OperatorCost,
        double TotalCost,
        double MemoryBytes,
        bool SpillsToDisk,
        ChainJoinPlanNode? Left,
        ChainJoinPlanNode? Right);

    public sealed class ChainJoinCostModel
    {
        private const double PageSizeBytes = 8192.0;
        private const double HashOverheadFactor = 1.4;

        public ChainCostConfig Config { get; }

        public ChainJoinCostModel(ChainCostConfig? config = null)
        {
            ChainCostConfig resolved = config ?? ChainCostConfig.Default;
            if (resolved.CpuTupleCost < 0.0 || resolved.CpuHashCost < 0.0 || resolved.IoPageCost < 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(config), "Cost weights must be non-negative.");
            }
            if (resolved.MemoryBudgetBytes <= 0.0 || double.IsNaN(resolved.MemoryBudgetBytes) || double.IsInfinity(resolved.MemoryBudgetBytes))
            {
                throw new ArgumentOutOfRangeException(nameof(config), "Memory budget must be finite and positive.");
            }
            if (resolved.SpillPenaltyFactor < 1.0 || double.IsNaN(resolved.SpillPenaltyFactor))
            {
                throw new ArgumentOutOfRangeException(nameof(config), "Spill penalty factor must be >= 1.0.");
            }
            if (resolved.SortFactor < 0.0 || double.IsNaN(resolved.SortFactor))
            {
                throw new ArgumentOutOfRangeException(nameof(config), "Sort factor must be non-negative.");
            }

            Config = resolved;
        }

        public double EstimateOperatorCost(
            PhysicalJoinOperator op,
            double leftRows,
            double leftWidth,
            double rightRows,
            double rightWidth,
            out double memoryBytes,
            out bool spills)
        {
            if (leftRows < 0.0 || rightRows < 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(leftRows), "Row counts must be non-negative.");
            }
            if (leftWidth <= 0.0 || rightWidth <= 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(leftWidth), "Row widths must be positive.");
            }

            switch (op)
            {
                case PhysicalJoinOperator.NestedLoop:
                    memoryBytes = Math.Min(leftWidth, rightWidth) * 16.0;
                    spills = false;
                    double innerPages = Math.Ceiling((rightRows * rightWidth) / PageSizeBytes);
                    return leftRows * rightRows * Config.CpuTupleCost + innerPages * Config.IoPageCost;

                case PhysicalJoinOperator.HashJoin:
                    double buildBytes = Math.Min(leftRows * leftWidth, rightRows * rightWidth);
                    memoryBytes = buildBytes * HashOverheadFactor;
                    spills = memoryBytes > Config.MemoryBudgetBytes;
                    double baseHash = (leftRows + rightRows) * Config.CpuHashCost +
                        Math.Min(leftRows, rightRows) * Config.CpuTupleCost;
                    if (!spills)
                    {
                        return baseHash;
                    }

                    double totalPages = Math.Ceiling((leftRows * leftWidth + rightRows * rightWidth) / PageSizeBytes);
                    return baseHash * Config.SpillPenaltyFactor + totalPages * Config.IoPageCost * 2.0;

                case PhysicalJoinOperator.SortMergeJoin:
                    double leftBytes = leftRows * leftWidth;
                    double rightBytes = rightRows * rightWidth;
                    memoryBytes = Math.Max(leftBytes, rightBytes);
                    spills = memoryBytes > Config.MemoryBudgetBytes;
                    double sortLeft = leftRows * Math.Log2(leftRows + 2.0) * Config.SortFactor;
                    double sortRight = rightRows * Math.Log2(rightRows + 2.0) * Config.SortFactor;
                    double merge = (leftRows + rightRows) * Config.CpuTupleCost;
                    double cost = sortLeft + sortRight + merge;
                    if (spills)
                    {
                        double spillPages = Math.Ceiling((leftBytes + rightBytes) / PageSizeBytes);
                        cost += spillPages * Config.IoPageCost * 1.5;
                    }
                    return cost;

                default:
                    throw new ArgumentOutOfRangeException(nameof(op), $"Unsupported operator '{op}'.");
            }
        }

        public PhysicalJoinOperator ChooseBestOperator(
            double leftRows,
            double leftWidth,
            double rightRows,
            double rightWidth,
            out double bestCost,
            out double memoryBytes,
            out bool spills)
        {
            PhysicalJoinOperator bestOp = PhysicalJoinOperator.HashJoin;
            bestCost = EstimateOperatorCost(bestOp, leftRows, leftWidth, rightRows, rightWidth, out memoryBytes, out spills);

            PhysicalJoinOperator[] candidates =
            {
                PhysicalJoinOperator.NestedLoop,
                PhysicalJoinOperator.SortMergeJoin
            };

            for (int i = 0; i < candidates.Length; i++)
            {
                double cost = EstimateOperatorCost(candidates[i], leftRows, leftWidth, rightRows, rightWidth, out double mem, out bool sp);
                if (cost < bestCost)
                {
                    bestCost = cost;
                    bestOp = candidates[i];
                    memoryBytes = mem;
                    spills = sp;
                }
            }

            return bestOp;
        }

        public ChainJoinPlanNode OptimizeChain(
            IReadOnlyList<RelationInfo> relations,
            IReadOnlyList<double> adjacentSelectivities)
        {
            ValidateChainInputs(relations, adjacentSelectivities);

            int n = relations.Count;
            var dp = new ChainJoinPlanNode[n, n];
            var avgWidth = new double[n, n];

            for (int i = 0; i < n; i++)
            {
                RelationInfo rel = relations[i];
                double scanCost = Math.Ceiling((rel.Cardinality * rel.RowWidthBytes) / PageSizeBytes) * Config.IoPageCost;
                dp[i, i] = new ChainJoinPlanNode(i, i, -1, PhysicalJoinOperator.HashJoin, rel.Cardinality, scanCost, scanCost, 0.0, false, null, null);
                avgWidth[i, i] = rel.RowWidthBytes;
            }

            for (int length = 2; length <= n; length++)
            {
                for (int i = 0; i <= n - length; i++)
                {
                    int j = i + length - 1;
                    ChainJoinPlanNode? best = null;
                    double combinedWidth = 0.0;

                    for (int k = i; k < j; k++)
                    {
                        ChainJoinPlanNode left = dp[i, k];
                        ChainJoinPlanNode right = dp[k + 1, j];
                        double sel = adjacentSelectivities[k];
                        double outCard = left.Cardinality <= 0.0 || right.Cardinality <= 0.0
                            ? 0.0
                            : Math.Max(1.0, left.Cardinality * right.Cardinality * sel);
                        double leftW = avgWidth[i, k];
                        double rightW = avgWidth[k + 1, j];

                        PhysicalJoinOperator op = ChooseBestOperator(
                            left.Cardinality,
                            leftW,
                            right.Cardinality,
                            rightW,
                            out double opCost,
                            out double memBytes,
                            out bool spills);

                        double totalCost = left.TotalCost + right.TotalCost + opCost;
                        if (best is null || totalCost < best.TotalCost)
                        {
                            best = new ChainJoinPlanNode(
                                i,
                                j,
                                k,
                                op,
                                outCard,
                                opCost,
                                totalCost,
                                memBytes,
                                spills,
                                left,
                                right);
                            combinedWidth = leftW + rightW;
                        }
                    }

                    dp[i, j] = best!;
                    avgWidth[i, j] = combinedWidth;
                }
            }

            return dp[0, n - 1];
        }

        public double EstimateLeftDeepChainCost(
            IReadOnlyList<RelationInfo> relations,
            IReadOnlyList<double> adjacentSelectivities)
        {
            ValidateChainInputs(relations, adjacentSelectivities);

            double currentRows = relations[0].Cardinality;
            double currentWidth = relations[0].RowWidthBytes;
            double totalCost = Math.Ceiling((currentRows * currentWidth) / PageSizeBytes) * Config.IoPageCost;

            for (int i = 1; i < relations.Count; i++)
            {
                RelationInfo right = relations[i];
                double rightScan = Math.Ceiling((right.Cardinality * right.RowWidthBytes) / PageSizeBytes) * Config.IoPageCost;
                ChooseBestOperator(currentRows, currentWidth, right.Cardinality, right.RowWidthBytes, out double opCost, out _, out _);
                totalCost += rightScan + opCost;
                currentRows = currentRows <= 0.0 || right.Cardinality <= 0.0
                    ? 0.0
                    : Math.Max(1.0, currentRows * right.Cardinality * adjacentSelectivities[i - 1]);
                currentWidth += right.RowWidthBytes;
            }

            return totalCost;
        }

        public double ComputeSpeedupRatio(
            IReadOnlyList<RelationInfo> relations,
            IReadOnlyList<double> adjacentSelectivities)
        {
            double leftDeepCost = EstimateLeftDeepChainCost(relations, adjacentSelectivities);
            ChainJoinPlanNode optimal = OptimizeChain(relations, adjacentSelectivities);
            return optimal.TotalCost <= 0.0 ? 1.0 : leftDeepCost / optimal.TotalCost;
        }

        private static void ValidateChainInputs(
            IReadOnlyList<RelationInfo> relations,
            IReadOnlyList<double> adjacentSelectivities)
        {
            if (relations is null || relations.Count == 0)
            {
                throw new ArgumentException("At least one relation is required for chain join modeling.", nameof(relations));
            }
            if (adjacentSelectivities is null)
            {
                throw new ArgumentNullException(nameof(adjacentSelectivities));
            }
            if (adjacentSelectivities.Count != relations.Count - 1)
            {
                throw new ArgumentException(
                    $"Expected {relations.Count - 1} adjacent selectivities for {relations.Count} relations, got {adjacentSelectivities.Count}.",
                    nameof(adjacentSelectivities));
            }

            for (int i = 0; i < relations.Count; i++)
            {
                RelationInfo rel = relations[i]
                    ?? throw new ArgumentException($"Relation at index {i} is null.", nameof(relations));
                if (rel.Cardinality < 0.0 || double.IsNaN(rel.Cardinality) || double.IsInfinity(rel.Cardinality))
                {
                    throw new ArgumentOutOfRangeException(nameof(relations), $"Relation '{rel.Name}' has invalid cardinality.");
                }
                if (rel.RowWidthBytes <= 0.0 || double.IsNaN(rel.RowWidthBytes) || double.IsInfinity(rel.RowWidthBytes))
                {
                    throw new ArgumentOutOfRangeException(nameof(relations), $"Relation '{rel.Name}' has invalid row width.");
                }
            }

            for (int i = 0; i < adjacentSelectivities.Count; i++)
            {
                double sel = adjacentSelectivities[i];
                if (double.IsNaN(sel) || double.IsInfinity(sel) || sel < 0.0 || sel > 1.0)
                {
                    throw new ArgumentOutOfRangeException(nameof(adjacentSelectivities), $"Selectivity at index {i} must be in [0.0, 1.0].");
                }
            }
        }
    }
}
