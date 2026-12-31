using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Optimizer.JoinDp;

public sealed record RelationStats(
    string Name,
    double RowCount,
    double AvgRowBytes,
    double DistinctKeyCount = 0.0);

public sealed record JoinPredicate(
    int LeftIndex,
    int RightIndex,
    double Selectivity,
    bool IsEquiJoin = true);

public sealed record JoinOrderNode(
    ulong RelationMask,
    double EstimatedRows,
    double EstimatedCost,
    JoinOrderNode? Left,
    JoinOrderNode? Right,
    int? RelationIndex,
    string OperatorName);

public sealed class DynamicProgrammingJoinOrder
{
    private readonly int _maxRelations;
    private readonly double _ioPageCost;
    private readonly double _cpuRowCost;
    private readonly double _pageSizeBytes;

    public DynamicProgrammingJoinOrder(
        int maxRelations = 16,
        double ioPageCost = 1.0,
        double cpuRowCost = 0.01,
        double pageSizeBytes = 8192.0)
    {
        if (maxRelations is < 1 or > 30)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRelations), "Max relations must be between 1 and 30.");
        }

        if (ioPageCost <= 0.0 || cpuRowCost <= 0.0 || pageSizeBytes <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(ioPageCost), "Cost parameters and page size must be positive.");
        }

        _maxRelations = maxRelations;
        _ioPageCost = ioPageCost;
        _cpuRowCost = cpuRowCost;
        _pageSizeBytes = pageSizeBytes;
    }

    public JoinOrderNode Optimize(
        IReadOnlyList<RelationStats> relations,
        IReadOnlyList<JoinPredicate> predicates,
        bool allowBushy = true,
        bool allowCartesian = false)
    {
        ArgumentNullException.ThrowIfNull(relations);
        ArgumentNullException.ThrowIfNull(predicates);
        ValidateInputs(relations, predicates);

        int count = relations.Count;
        double[,] selectivityMatrix = BuildSelectivityMatrix(count, predicates);
        bool[,] equiMatrix = BuildEquiMatrix(count, predicates);
        var memo = new Dictionary<ulong, JoinOrderNode>();

        for (int i = 0; i < count; i++)
        {
            ulong mask = 1UL << i;
            RelationStats rel = relations[i];
            double scanCost = ComputeScanCost(rel);
            double rows = Math.Max(1.0, rel.RowCount);
            memo[mask] = new JoinOrderNode(mask, rows, scanCost, null, null, i, "Scan");
        }

        for (int size = 2; size <= count; size++)
        {
            foreach (ulong subset in EnumerateSubsetsOfSize(count, size))
            {
                JoinOrderNode? best = FindBestPlanForSubset(
                    subset,
                    memo,
                    selectivityMatrix,
                    equiMatrix,
                    allowBushy,
                    allowCartesian);

                if (best is not null)
                {
                    memo[subset] = best;
                }
            }
        }

        ulong fullMask = (1UL << count) - 1UL;
        if (!memo.TryGetValue(fullMask, out JoinOrderNode? finalPlan))
        {
            throw new InvalidOperationException(
                "No connected join order exists for the given predicates. Enable allowCartesian to permit cross joins.");
        }

        return finalPlan;
    }

    public IReadOnlyList<int> ExtractJoinOrder(JoinOrderNode root)
    {
        ArgumentNullException.ThrowIfNull(root);
        var order = new List<int>();
        CollectLeafIndices(root, order);
        return order;
    }

    public string FormatPlanTree(JoinOrderNode root, IReadOnlyList<RelationStats> relations)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(relations);
        return FormatNode(root, relations, 0);
    }

    private JoinOrderNode? FindBestPlanForSubset(
        ulong subset,
        Dictionary<ulong, JoinOrderNode> memo,
        double[,] selectivityMatrix,
        bool[,] equiMatrix,
        bool allowBushy,
        bool allowCartesian)
    {
        JoinOrderNode? best = null;
        for (ulong left = (subset - 1UL) & subset; left > 0UL; left = (left - 1UL) & subset)
        {
            ulong right = subset ^ left;
            if (right == 0UL)
            {
                continue;
            }

            if (!allowBushy && ulong.PopCount(right) != 1)
            {
                continue;
            }

            if (!memo.TryGetValue(left, out JoinOrderNode? leftNode) ||
                !memo.TryGetValue(right, out JoinOrderNode? rightNode))
            {
                continue;
            }

            bool connected = AreConnected(left, right, selectivityMatrix, equiMatrix, out double crossSelectivity, out bool hasEqui);
            if (!connected && !allowCartesian)
            {
                continue;
            }

            double outputRows = Math.Max(1.0, leftNode.EstimatedRows * rightNode.EstimatedRows * crossSelectivity);
            (string opName, double joinCost) = SelectBestJoinOperator(
                leftNode.EstimatedRows,
                rightNode.EstimatedRows,
                outputRows,
                hasEqui && connected,
                connected);

            double totalCost = leftNode.EstimatedCost + rightNode.EstimatedCost + joinCost;
            if (best is null || totalCost < best.EstimatedCost)
            {
                best = new JoinOrderNode(subset, outputRows, totalCost, leftNode, rightNode, null, opName);
            }
        }

        return best;
    }

    private double ComputeScanCost(RelationStats rel)
    {
        double rows = Math.Max(0.0, rel.RowCount);
        double pages = Math.Max(1.0, Math.Ceiling((rows * Math.Max(1.0, rel.AvgRowBytes)) / _pageSizeBytes));
        return (pages * _ioPageCost) + (rows * _cpuRowCost);
    }

    private (string OperatorName, double Cost) SelectBestJoinOperator(
        double leftRows,
        double rightRows,
        double outputRows,
        bool hasEquiJoin,
        bool connected)
    {
        if (!connected)
        {
            double crossCost = (leftRows * rightRows * _cpuRowCost) + (outputRows * _cpuRowCost * 0.25);
            return ("CrossJoin", crossCost);
        }

        double nlCost = (leftRows * rightRows * _cpuRowCost * 0.5) + (outputRows * _cpuRowCost * 0.1);
        if (!hasEquiJoin)
        {
            return ("NestedLoop", nlCost);
        }

        double hashCost = ((leftRows + rightRows) * _cpuRowCost * 1.6) + (Math.Min(leftRows, rightRows) * _cpuRowCost * 0.8) + (outputRows * _cpuRowCost * 0.15);
        double sortLeft = leftRows * Math.Log2(Math.Max(2.0, leftRows)) * _cpuRowCost * 0.12;
        double sortRight = rightRows * Math.Log2(Math.Max(2.0, rightRows)) * _cpuRowCost * 0.12;
        double mergeCost = sortLeft + sortRight + ((leftRows + rightRows + outputRows) * _cpuRowCost * 0.2);

        if (nlCost <= hashCost && nlCost <= mergeCost)
        {
            return ("NestedLoop", nlCost);
        }

        return hashCost <= mergeCost ? ("HashJoin", hashCost) : ("MergeJoin", mergeCost);
    }

    private static bool AreConnected(
        ulong leftMask,
        ulong rightMask,
        double[,] selectivityMatrix,
        bool[,] equiMatrix,
        out double combinedSelectivity,
        out bool hasEqui)
    {
        int n = selectivityMatrix.GetLength(0);
        bool connected = false;
        combinedSelectivity = 1.0;
        hasEqui = false;

        for (int i = 0; i < n; i++)
        {
            if ((leftMask & (1UL << i)) == 0UL)
            {
                continue;
            }

            for (int j = 0; j < n; j++)
            {
                if ((rightMask & (1UL << j)) == 0UL)
                {
                    continue;
                }

                double sel = selectivityMatrix[i, j];
                if (sel > 0.0)
                {
                    connected = true;
                    combinedSelectivity *= sel;
                    if (equiMatrix[i, j])
                    {
                        hasEqui = true;
                    }
                }
            }
        }

        return connected;
    }

    private static double[,] BuildSelectivityMatrix(int count, IReadOnlyList<JoinPredicate> predicates)
    {
        var matrix = new double[count, count];
        foreach (JoinPredicate pred in predicates)
        {
            double current = matrix[pred.LeftIndex, pred.RightIndex];
            double next = current <= 0.0 ? pred.Selectivity : current * pred.Selectivity;
            matrix[pred.LeftIndex, pred.RightIndex] = next;
            matrix[pred.RightIndex, pred.LeftIndex] = next;
        }

        return matrix;
    }

    private static bool[,] BuildEquiMatrix(int count, IReadOnlyList<JoinPredicate> predicates)
    {
        var matrix = new bool[count, count];
        foreach (JoinPredicate pred in predicates)
        {
            if (pred.IsEquiJoin)
            {
                matrix[pred.LeftIndex, pred.RightIndex] = true;
                matrix[pred.RightIndex, pred.LeftIndex] = true;
            }
        }

        return matrix;
    }

    private static IEnumerable<ulong> EnumerateSubsetsOfSize(int n, int k)
    {
        ulong limit = 1UL << n;
        ulong subset = (1UL << k) - 1UL;
        while (subset < limit)
        {
            yield return subset;
            ulong smallest = subset & (~subset + 1UL);
            ulong ripple = subset + smallest;
            ulong ones = ((subset ^ ripple) >> 2) / smallest;
            subset = ripple | ones;
        }
    }

    private void ValidateInputs(IReadOnlyList<RelationStats> relations, IReadOnlyList<JoinPredicate> predicates)
    {
        if (relations.Count == 0)
        {
            throw new ArgumentException("At least one relation is required.", nameof(relations));
        }

        if (relations.Count > _maxRelations)
        {
            throw new ArgumentOutOfRangeException(
                nameof(relations),
                $"Relation count {relations.Count} exceeds configured limit {_maxRelations}.");
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (RelationStats rel in relations)
        {
            if (rel is null || string.IsNullOrWhiteSpace(rel.Name))
            {
                throw new ArgumentException("Relation names must be non-empty.", nameof(relations));
            }

            if (!names.Add(rel.Name))
            {
                throw new ArgumentException($"Duplicate relation name '{rel.Name}'.", nameof(relations));
            }

            if (rel.RowCount < 0.0 || rel.AvgRowBytes <= 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(relations), "RowCount must be >= 0 and AvgRowBytes must be > 0.");
            }
        }

        foreach (JoinPredicate pred in predicates)
        {
            if (pred.LeftIndex < 0 || pred.LeftIndex >= relations.Count ||
                pred.RightIndex < 0 || pred.RightIndex >= relations.Count ||
                pred.LeftIndex == pred.RightIndex)
            {
                throw new ArgumentOutOfRangeException(nameof(predicates), "Predicate relation indices must be distinct and within bounds.");
            }

            if (pred.Selectivity is <= 0.0 or > 1.0)
            {
                throw new ArgumentOutOfRangeException(nameof(predicates), "Predicate selectivity must be in (0, 1].");
            }
        }
    }

    private static void CollectLeafIndices(JoinOrderNode node, List<int> order)
    {
        if (node.RelationIndex.HasValue)
        {
            order.Add(node.RelationIndex.Value);
            return;
        }

        if (node.Left is not null)
        {
            CollectLeafIndices(node.Left, order);
        }

        if (node.Right is not null)
        {
            CollectLeafIndices(node.Right, order);
        }
    }

    private static string FormatNode(JoinOrderNode node, IReadOnlyList<RelationStats> relations, int indent)
    {
        string pad = new(' ', indent * 2);
        if (node.RelationIndex.HasValue)
        {
            string name = relations[node.RelationIndex.Value].Name;
            return $"{pad}{node.OperatorName}({name}) [rows={node.EstimatedRows:F1}, cost={node.EstimatedCost:F2}]";
        }

        string left = node.Left is not null ? FormatNode(node.Left, relations, indent + 1) : string.Empty;
        string right = node.Right is not null ? FormatNode(node.Right, relations, indent + 1) : string.Empty;
        return $"{pad}{node.OperatorName} [rows={node.EstimatedRows:F1}, cost={node.EstimatedCost:F2}]\n{left}\n{right}";
    }
}
