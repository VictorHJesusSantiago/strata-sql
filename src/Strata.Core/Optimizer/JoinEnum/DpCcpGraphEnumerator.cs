using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text;

namespace Strata.Core.Optimizer.JoinEnum
{
    public sealed record RelationInfo(
        int Index,
        string Name,
        double Cardinality,
        double RowWidthBytes = 64.0);

    public sealed record JoinPlanNode(
        ulong Mask,
        double Cardinality,
        double SelfCost,
        double CumulativeCost,
        string JoinMethod,
        JoinPlanNode? Left,
        JoinPlanNode? Right,
        QueryGraphHyperEdge? Edge,
        string? RelationName);

    public sealed record DpCcpResult(
        JoinPlanNode BestPlan,
        int SubgraphsEvaluated,
        int CsgCmpPairsEvaluated,
        int ValidPlansConsidered,
        IReadOnlyDictionary<ulong, JoinPlanNode> MemoTable);

    public sealed class DpCcpGraphEnumerator
    {
        private readonly RelationInfo[] _relations;
        private readonly Dictionary<int, RelationInfo> _relationByIndex;
        private readonly QueryGraphHyperEdge[] _hyperEdges;
        private readonly Func<JoinPlanNode, JoinPlanNode, QueryGraphHyperEdge, double>? _customCostModel;
        private readonly int _maxPairs;
        private readonly ulong _fullMask;

        public DpCcpGraphEnumerator(
            IReadOnlyList<RelationInfo> relations,
            IReadOnlyList<QueryGraphHyperEdge> hyperEdges,
            Func<JoinPlanNode, JoinPlanNode, QueryGraphHyperEdge, double>? customCostModel = null,
            int maxPairs = 200_000)
        {
            if (relations is null || relations.Count == 0)
            {
                throw new ArgumentException("At least one relation is required.", nameof(relations));
            }
            if (relations.Count > 62)
            {
                throw new ArgumentOutOfRangeException(nameof(relations), "Maximum of 62 relations is supported.");
            }
            if (hyperEdges is null)
            {
                throw new ArgumentNullException(nameof(hyperEdges));
            }
            if (maxPairs <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxPairs), "Maximum pair limit must be positive.");
            }

            _relations = new RelationInfo[relations.Count];
            _relationByIndex = new Dictionary<int, RelationInfo>(relations.Count);
            ulong fullMask = 0UL;

            for (int i = 0; i < relations.Count; i++)
            {
                RelationInfo rel = relations[i]
                    ?? throw new ArgumentException($"Relation at index {i} is null.", nameof(relations));
                if (rel.Index < 0 || rel.Index >= 62)
                {
                    throw new ArgumentOutOfRangeException(nameof(relations), $"Relation index {rel.Index} is out of range [0, 61].");
                }
                if (string.IsNullOrWhiteSpace(rel.Name))
                {
                    throw new ArgumentException($"Relation at index {i} must have a non-empty name.", nameof(relations));
                }
                if (double.IsNaN(rel.Cardinality) || double.IsInfinity(rel.Cardinality) || rel.Cardinality < 0.0)
                {
                    throw new ArgumentOutOfRangeException(nameof(relations), $"Relation '{rel.Name}' has invalid cardinality.");
                }
                if (double.IsNaN(rel.RowWidthBytes) || double.IsInfinity(rel.RowWidthBytes) || rel.RowWidthBytes <= 0.0)
                {
                    throw new ArgumentOutOfRangeException(nameof(relations), $"Relation '{rel.Name}' has invalid row width.");
                }
                if (!_relationByIndex.TryAdd(rel.Index, rel))
                {
                    throw new ArgumentException($"Duplicate relation index {rel.Index}.", nameof(relations));
                }

                _relations[i] = rel;
                fullMask |= 1UL << rel.Index;
            }

            _fullMask = fullMask;
            _hyperEdges = new QueryGraphHyperEdge[hyperEdges.Count];
            for (int i = 0; i < hyperEdges.Count; i++)
            {
                QueryGraphHyperEdge edge = hyperEdges[i]
                    ?? throw new ArgumentException($"Hyperedge at index {i} is null.", nameof(hyperEdges));
                if ((edge.CombinedMask & ~_fullMask) != 0UL)
                {
                    throw new ArgumentException(
                        $"Hyperedge '{edge.PredicateId}' references an unknown relation index.",
                        nameof(hyperEdges));
                }
                _hyperEdges[i] = edge;
            }

            _customCostModel = customCostModel;
            _maxPairs = maxPairs;
        }

        public DpCcpResult EnumerateBestPlan()
        {
            var dpTable = new Dictionary<ulong, JoinPlanNode>();
            for (int i = 0; i < _relations.Length; i++)
            {
                RelationInfo rel = _relations[i];
                ulong mask = 1UL << rel.Index;
                double scanCost = rel.Cardinality * 0.01;
                dpTable[mask] = new JoinPlanNode(mask, rel.Cardinality, scanCost, scanCost, "Scan", null, null, null, rel.Name);
            }

            if (_relations.Length == 1)
            {
                return new DpCcpResult(dpTable[_fullMask], 1, 0, 1, dpTable);
            }

            int maxIndex = 0;
            for (int i = 0; i < _relations.Length; i++)
            {
                if (_relations[i].Index > maxIndex)
                {
                    maxIndex = _relations[i].Index;
                }
            }

            var iterator = new ConnectedSubgraphIterator(maxIndex + 1, _hyperEdges);
            int subgraphsEvaluated = _relations.Length;
            int pairsEvaluated = 0;
            int validPlans = 0;
            var seenSubgraphs = new HashSet<ulong>();

            foreach ((ulong leftMask, ulong rightMask) in iterator.EnumerateConnectedComplementPairs())
            {
                pairsEvaluated++;
                if (pairsEvaluated > _maxPairs)
                {
                    throw new InvalidOperationException($"DPccp exceeded maximum pair budget of {_maxPairs}.");
                }

                if (!dpTable.TryGetValue(leftMask, out JoinPlanNode? leftPlan) ||
                    !dpTable.TryGetValue(rightMask, out JoinPlanNode? rightPlan))
                {
                    continue;
                }

                ulong unionMask = leftMask | rightMask;
                if (seenSubgraphs.Add(unionMask))
                {
                    subgraphsEvaluated++;
                }

                List<QueryGraphHyperEdge> forwardEdges = CollectSatisfiedEdges(leftMask, rightMask);
                if (forwardEdges.Count > 0)
                {
                    ConsiderCandidate(dpTable, unionMask, leftPlan, rightPlan, forwardEdges, ref validPlans);
                }

                List<QueryGraphHyperEdge> reverseEdges = CollectSatisfiedEdges(rightMask, leftMask);
                if (reverseEdges.Count > 0)
                {
                    ConsiderCandidate(dpTable, unionMask, rightPlan, leftPlan, reverseEdges, ref validPlans);
                }
            }

            if (!dpTable.TryGetValue(_fullMask, out JoinPlanNode? bestPlan))
            {
                throw new InvalidOperationException(
                    "Query graph is disconnected or constrained by non-reorderable hyperedges; no valid full join plan exists.");
            }

            return new DpCcpResult(bestPlan, subgraphsEvaluated, pairsEvaluated, validPlans, dpTable);
        }

        public static double EstimateJoinCardinality(
            double leftCard,
            double rightCard,
            IReadOnlyList<QueryGraphHyperEdge> connectingEdges)
        {
            if (leftCard <= 0.0 || rightCard <= 0.0)
            {
                return 0.0;
            }

            double selectivity = 1.0;
            for (int i = 0; i < connectingEdges.Count; i++)
            {
                selectivity *= connectingEdges[i].Selectivity;
            }

            return Math.Max(1.0, leftCard * rightCard * selectivity);
        }

        public static string FormatPlanTree(JoinPlanNode root)
        {
            if (root is null)
            {
                throw new ArgumentNullException(nameof(root));
            }

            var sb = new StringBuilder();
            AppendPlanNode(sb, root, 0);
            return sb.ToString();
        }

        private List<QueryGraphHyperEdge> CollectSatisfiedEdges(ulong leftMask, ulong rightMask)
        {
            var matched = new List<QueryGraphHyperEdge>();
            for (int i = 0; i < _hyperEdges.Length; i++)
            {
                QueryGraphHyperEdge edge = _hyperEdges[i];
                if (edge.IsSatisfiedBy(leftMask, rightMask))
                {
                    matched.Add(edge);
                }
            }
            return matched;
        }

        private void ConsiderCandidate(
            Dictionary<ulong, JoinPlanNode> dpTable,
            ulong unionMask,
            JoinPlanNode leftPlan,
            JoinPlanNode rightPlan,
            List<QueryGraphHyperEdge> edges,
            ref int validPlans)
        {
            validPlans++;
            QueryGraphHyperEdge primaryEdge = edges[0];
            double outputCard = EstimateJoinCardinality(leftPlan.Cardinality, rightPlan.Cardinality, edges);
            (double selfCost, string method) = EvaluateJoinCost(leftPlan, rightPlan, primaryEdge);
            double totalCost = leftPlan.CumulativeCost + rightPlan.CumulativeCost + selfCost;

            var candidate = new JoinPlanNode(
                unionMask,
                outputCard,
                selfCost,
                totalCost,
                method,
                leftPlan,
                rightPlan,
                primaryEdge,
                null);

            if (!dpTable.TryGetValue(unionMask, out JoinPlanNode? existing) ||
                candidate.CumulativeCost < existing.CumulativeCost ||
                (Math.Abs(candidate.CumulativeCost - existing.CumulativeCost) < 1e-12 &&
                 candidate.Left!.Mask < existing.Left!.Mask))
            {
                dpTable[unionMask] = candidate;
            }
        }

        private (double Cost, string Method) EvaluateJoinCost(
            JoinPlanNode leftPlan,
            JoinPlanNode rightPlan,
            QueryGraphHyperEdge edge)
        {
            if (_customCostModel is not null)
            {
                return (_customCostModel(leftPlan, rightPlan, edge), "CustomJoin");
            }

            double minCard = Math.Min(leftPlan.Cardinality, rightPlan.Cardinality);
            double maxCard = Math.Max(leftPlan.Cardinality, rightPlan.Cardinality);
            double hashCost = minCard * 1.6 + maxCard * 1.0 + 0.05 * (minCard + maxCard);
            double nlCost = leftPlan.Cardinality * Math.Max(1.0, Math.Log2(rightPlan.Cardinality + 1.0)) * 0.8 + rightPlan.Cardinality * 0.2;
            double mergeCost =
                (leftPlan.Cardinality * Math.Log2(leftPlan.Cardinality + 2.0) +
                 rightPlan.Cardinality * Math.Log2(rightPlan.Cardinality + 2.0)) * 0.25 +
                (leftPlan.Cardinality + rightPlan.Cardinality) * 0.5;

            if (nlCost <= hashCost && nlCost <= mergeCost && rightPlan.Cardinality <= 5_000.0)
            {
                return (nlCost, "NestedLoopJoin");
            }
            if (mergeCost < hashCost)
            {
                return (mergeCost, "MergeJoin");
            }
            return (hashCost, "HashJoin");
        }

        private static void AppendPlanNode(StringBuilder sb, JoinPlanNode node, int depth)
        {
            sb.Append(' ', depth * 2);
            if (node.RelationName is not null)
            {
                sb.AppendLine($"Scan({node.RelationName}) [rows={node.Cardinality:F1}, cost={node.CumulativeCost:F2}]");
                return;
            }

            string pred = node.Edge?.PredicateId ?? "cross";
            sb.AppendLine($"{node.JoinMethod}({pred}) [rows={node.Cardinality:F1}, self={node.SelfCost:F2}, total={node.CumulativeCost:F2}, bits={BitOperations.PopCount(node.Mask)}]");
            if (node.Left is not null)
            {
                AppendPlanNode(sb, node.Left, depth + 1);
            }
            if (node.Right is not null)
            {
                AppendPlanNode(sb, node.Right, depth + 1);
            }
        }
    }
}
