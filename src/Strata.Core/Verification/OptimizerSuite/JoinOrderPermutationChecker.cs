using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Verification.OptimizerSuite;

public sealed record RelationStat(string Name, long RowCount, double AvgRowBytes);

public sealed record JoinEdge(string Left, string Right, double Selectivity);

public sealed record JoinPlanNode(
    string Expression,
    long EstimatedRows,
    double EstimatedCost,
    bool IsLeftDeep,
    IReadOnlySet<string> Relations);

public sealed record JoinPermutationReport(
    int PermutationsEvaluated,
    JoinPlanNode OptimalPlan,
    JoinPlanNode WorstPlan,
    double CostSpreadRatio,
    bool HasCartesianRisk);

public sealed record AssociativityCheckResult(
    bool IsEquivalent,
    double LeftAssociateRows,
    double RightAssociateRows,
    double RelativeDifference);

public sealed class JoinOrderPermutationChecker
{
    public JoinPlanNode ComputeJoinNode(
        JoinPlanNode left,
        JoinPlanNode right,
        double selectivity)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        if (selectivity <= 0.0 || selectivity > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(selectivity), "Selectivity must be in (0, 1].");
        }

        double rawRows = Math.Max(1.0, (double)left.EstimatedRows * right.EstimatedRows * selectivity);
        long outputRows = (long)Math.Min(long.MaxValue / 4, Math.Round(rawRows));
        double buildSide = Math.Min(left.EstimatedRows, right.EstimatedRows);
        double probeSide = Math.Max(left.EstimatedRows, right.EstimatedRows);
        double hashJoinCost = buildSide * 1.6 + probeSide * 1.1 + outputRows * 0.1;
        double nestedLoopCost = left.EstimatedRows * right.EstimatedRows * 0.05 + outputRows * 0.1;
        double opCost = Math.Min(hashJoinCost, nestedLoopCost);

        var combined = new HashSet<string>(left.Relations, StringComparer.Ordinal);
        combined.UnionWith(right.Relations);
        bool isLeftDeep = left.IsLeftDeep && right.Relations.Count == 1;

        return new JoinPlanNode(
            $"({left.Expression} ⋈ {right.Expression})",
            outputRows,
            left.EstimatedCost + right.EstimatedCost + opCost,
            isLeftDeep,
            combined);
    }

    public IReadOnlyList<JoinPlanNode> EnumeratePermutations(
        IReadOnlyList<RelationStat> relations,
        IReadOnlyList<JoinEdge> edges,
        int maxPermutations = 256)
    {
        ArgumentNullException.ThrowIfNull(relations);
        ArgumentNullException.ThrowIfNull(edges);
        if (relations.Count == 0)
        {
            throw new ArgumentException("At least one relation is required.", nameof(relations));
        }

        if (maxPermutations <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxPermutations), "maxPermutations must be positive.");
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rel in relations)
        {
            if (string.IsNullOrWhiteSpace(rel.Name) || rel.RowCount <= 0)
            {
                throw new ArgumentException("Each relation must have a non-empty name and positive row count.", nameof(relations));
            }

            if (!names.Add(rel.Name))
            {
                throw new ArgumentException($"Duplicate relation name '{rel.Name}'.", nameof(relations));
            }
        }

        if (relations.Count == 1)
        {
            return new[] { CreateLeafNode(relations[0]) };
        }

        var plans = new List<JoinPlanNode>();
        var remaining = relations.ToList();
        for (int i = 0; i < remaining.Count && plans.Count < maxPermutations; i++)
        {
            var start = CreateLeafNode(remaining[i]);
            var rest = remaining.Where((_, idx) => idx != i).ToList();
            BuildLeftDeep(start, rest, edges, plans, maxPermutations);
        }

        return plans;
    }

    public JoinPermutationReport EvaluateAllOrders(
        IReadOnlyList<RelationStat> relations,
        IReadOnlyList<JoinEdge> edges,
        int maxPermutations = 256)
    {
        var plans = EnumeratePermutations(relations, edges, maxPermutations);
        var ordered = plans.OrderBy(p => p.EstimatedCost).ToList();
        var optimal = ordered[0];
        var worst = ordered[^1];
        double spread = optimal.EstimatedCost <= 0.0
            ? 1.0
            : worst.EstimatedCost / optimal.EstimatedCost;
        bool hasCartesian = edges.Count < relations.Count - 1;

        return new JoinPermutationReport(plans.Count, optimal, worst, spread, hasCartesian);
    }

    public AssociativityCheckResult VerifyAssociativity(
        RelationStat a,
        RelationStat b,
        RelationStat c,
        double selAB,
        double selBC,
        double toleranceRatio = 0.01)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        ArgumentNullException.ThrowIfNull(c);
        if (toleranceRatio < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(toleranceRatio), "Tolerance ratio cannot be negative.");
        }

        var nodeA = CreateLeafNode(a);
        var nodeB = CreateLeafNode(b);
        var nodeC = CreateLeafNode(c);

        var ab = ComputeJoinNode(nodeA, nodeB, selAB);
        var abThenC = ComputeJoinNode(ab, nodeC, selBC);

        var bc = ComputeJoinNode(nodeB, nodeC, selBC);
        var aThenBc = ComputeJoinNode(nodeA, bc, selAB);

        double denom = Math.Max(1.0, Math.Max(abThenC.EstimatedRows, aThenBc.EstimatedRows));
        double relDiff = Math.Abs((double)abThenC.EstimatedRows - aThenBc.EstimatedRows) / denom;

        return new AssociativityCheckResult(
            relDiff <= toleranceRatio,
            abThenC.EstimatedRows,
            aThenBc.EstimatedRows,
            relDiff);
    }

    public bool HasConnectingEdge(
        IReadOnlySet<string> leftRelations,
        string rightRelation,
        IReadOnlyList<JoinEdge> edges)
    {
        foreach (var edge in edges)
        {
            bool matchForward = leftRelations.Contains(edge.Left) &&
                string.Equals(edge.Right, rightRelation, StringComparison.Ordinal);
            bool matchReverse = leftRelations.Contains(edge.Right) &&
                string.Equals(edge.Left, rightRelation, StringComparison.Ordinal);
            if (matchForward || matchReverse)
            {
                return true;
            }
        }

        return false;
    }

    private void BuildLeftDeep(
        JoinPlanNode current,
        List<RelationStat> remaining,
        IReadOnlyList<JoinEdge> edges,
        List<JoinPlanNode> results,
        int maxPermutations)
    {
        if (results.Count >= maxPermutations)
        {
            return;
        }

        if (remaining.Count == 0)
        {
            results.Add(current);
            return;
        }

        for (int i = 0; i < remaining.Count && results.Count < maxPermutations; i++)
        {
            var nextRel = remaining[i];
            double selectivity = ResolveSelectivity(current.Relations, nextRel.Name, edges);
            var nextNode = ComputeJoinNode(current, CreateLeafNode(nextRel), selectivity);
            var nextRemaining = remaining.Where((_, idx) => idx != i).ToList();
            BuildLeftDeep(nextNode, nextRemaining, edges, results, maxPermutations);
        }
    }

    private static double ResolveSelectivity(
        IReadOnlySet<string> leftRelations,
        string rightRelation,
        IReadOnlyList<JoinEdge> edges)
    {
        double combined = 1.0;
        foreach (var edge in edges)
        {
            bool connects = (leftRelations.Contains(edge.Left) &&
                    string.Equals(edge.Right, rightRelation, StringComparison.Ordinal)) ||
                (leftRelations.Contains(edge.Right) &&
                    string.Equals(edge.Left, rightRelation, StringComparison.Ordinal));
            if (connects)
            {
                combined *= Math.Clamp(edge.Selectivity, 1e-6, 1.0);
            }
        }

        return combined;
    }

    private static JoinPlanNode CreateLeafNode(RelationStat relation)
    {
        return new JoinPlanNode(
            relation.Name,
            relation.RowCount,
            relation.RowCount * Math.Max(1.0, relation.AvgRowBytes) * 0.01,
            true,
            new HashSet<string>(StringComparer.Ordinal) { relation.Name });
    }
}
