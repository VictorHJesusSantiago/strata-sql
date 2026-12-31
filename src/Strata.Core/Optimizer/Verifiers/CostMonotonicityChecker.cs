using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Optimizer.Verifiers
{
    public sealed record CostedPlanNode(
        string NodeId,
        string OperatorKind,
        double EstimatedRows,
        double LocalCost,
        double CumulativeCost,
        IReadOnlyList<CostedPlanNode> Children,
        double ParallelismFactor = 1.0);

    public sealed record CostViolation(
        string NodeId,
        string Code,
        string Message,
        double ExpectedBound,
        double ActualValue);

    public sealed record CostSweepPoint(
        double ScaleFactor,
        double TotalCost,
        double EstimatedRows);

    public sealed record CostCheckResult(
        bool IsValid,
        int NodesChecked,
        double RootCumulativeCost,
        IReadOnlyList<CostViolation> Violations);

    public sealed class CostMonotonicityChecker
    {
        private readonly double _tolerance;

        public CostMonotonicityChecker(double tolerance = 1e-6)
        {
            if (!double.IsFinite(tolerance) || tolerance < 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(tolerance), "Tolerance must be finite and non-negative.");
            }
            _tolerance = tolerance;
        }

        public CostCheckResult CheckTree(CostedPlanNode root)
        {
            ArgumentNullException.ThrowIfNull(root);

            var violations = new List<CostViolation>();
            var visitedIds = new HashSet<string>(StringComparer.Ordinal);
            int nodesChecked = 0;

            VisitNode(root, visitedIds, violations, ref nodesChecked);

            return new CostCheckResult(
                violations.Count == 0,
                nodesChecked,
                root.CumulativeCost,
                violations);
        }

        public CostCheckResult CheckScaleMonotonicity(IReadOnlyList<CostSweepPoint> sweepPoints)
        {
            ArgumentNullException.ThrowIfNull(sweepPoints);

            var violations = new List<CostViolation>();
            if (sweepPoints.Count == 0)
            {
                return new CostCheckResult(true, 0, 0.0, violations);
            }

            foreach (CostSweepPoint pt in sweepPoints)
            {
                if (!double.IsFinite(pt.ScaleFactor) || pt.ScaleFactor <= 0.0)
                {
                    violations.Add(new CostViolation("sweep", "INVALID_SCALE",
                        $"Scale factor must be positive and finite; got {pt.ScaleFactor}.", 0.0, pt.ScaleFactor));
                }
                if (!double.IsFinite(pt.TotalCost) || pt.TotalCost < 0.0)
                {
                    violations.Add(new CostViolation($"scale={pt.ScaleFactor}", "INVALID_COST",
                        $"Total cost must be finite and non-negative; got {pt.TotalCost}.", 0.0, pt.TotalCost));
                }
                if (!double.IsFinite(pt.EstimatedRows) || pt.EstimatedRows < 0.0)
                {
                    violations.Add(new CostViolation($"scale={pt.ScaleFactor}", "INVALID_ROWS",
                        $"Estimated rows must be finite and non-negative; got {pt.EstimatedRows}.", 0.0, pt.EstimatedRows));
                }
            }

            if (violations.Count > 0)
            {
                return new CostCheckResult(false, sweepPoints.Count, sweepPoints[^1].TotalCost, violations);
            }

            var ordered = sweepPoints.OrderBy(p => p.ScaleFactor).ToList();
            for (int i = 1; i < ordered.Count; i++)
            {
                CostSweepPoint prev = ordered[i - 1];
                CostSweepPoint curr = ordered[i];
                double costSlack = _tolerance + Math.Abs(prev.TotalCost) * 1e-9;
                double rowSlack = _tolerance + Math.Abs(prev.EstimatedRows) * 1e-9;

                if (curr.TotalCost + costSlack < prev.TotalCost)
                {
                    violations.Add(new CostViolation(
                        $"scale={curr.ScaleFactor}",
                        "COST_NOT_MONOTONIC",
                        $"Total cost decreased from {prev.TotalCost} (scale {prev.ScaleFactor}) to {curr.TotalCost} (scale {curr.ScaleFactor}).",
                        prev.TotalCost,
                        curr.TotalCost));
                }

                if (curr.EstimatedRows + rowSlack < prev.EstimatedRows)
                {
                    violations.Add(new CostViolation(
                        $"scale={curr.ScaleFactor}",
                        "ROWS_NOT_MONOTONIC",
                        $"Estimated rows decreased from {prev.EstimatedRows} (scale {prev.ScaleFactor}) to {curr.EstimatedRows} (scale {curr.ScaleFactor}).",
                        prev.EstimatedRows,
                        curr.EstimatedRows));
                }
            }

            return new CostCheckResult(
                violations.Count == 0,
                ordered.Count,
                ordered[^1].TotalCost,
                violations);
        }

        public CostCheckResult CheckBoundedCost(
            CostedPlanNode root,
            Func<CostedPlanNode, double> expectedLocalCostEvaluator,
            double maxRelativeError = 0.25)
        {
            ArgumentNullException.ThrowIfNull(root);
            ArgumentNullException.ThrowIfNull(expectedLocalCostEvaluator);
            if (!double.IsFinite(maxRelativeError) || maxRelativeError < 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxRelativeError), "Must be finite and non-negative.");
            }

            CostCheckResult baseResult = CheckTree(root);
            var violations = new List<CostViolation>(baseResult.Violations);
            VerifyEvaluatorBounds(root, expectedLocalCostEvaluator, maxRelativeError, violations);

            return new CostCheckResult(
                violations.Count == 0,
                baseResult.NodesChecked,
                root.CumulativeCost,
                violations);
        }

        private void VisitNode(
            CostedPlanNode node,
            HashSet<string> visitedIds,
            List<CostViolation> violations,
            ref int nodesChecked)
        {
            nodesChecked++;

            if (!visitedIds.Add(node.NodeId))
            {
                violations.Add(new CostViolation(node.NodeId, "DUPLICATE_NODE_ID",
                    $"Duplicate node id '{node.NodeId}' detected in plan tree.", 0.0, 0.0));
            }

            if (!double.IsFinite(node.EstimatedRows) || node.EstimatedRows < 0.0)
            {
                violations.Add(new CostViolation(node.NodeId, "INVALID_ROWS",
                    $"Node '{node.NodeId}' has invalid estimated rows: {node.EstimatedRows}.", 0.0, node.EstimatedRows));
            }

            if (!double.IsFinite(node.LocalCost) || node.LocalCost < 0.0)
            {
                violations.Add(new CostViolation(node.NodeId, "INVALID_LOCAL_COST",
                    $"Node '{node.NodeId}' has invalid local cost: {node.LocalCost}.", 0.0, node.LocalCost));
            }

            if (!double.IsFinite(node.CumulativeCost) || node.CumulativeCost < 0.0)
            {
                violations.Add(new CostViolation(node.NodeId, "INVALID_CUMULATIVE_COST",
                    $"Node '{node.NodeId}' has invalid cumulative cost: {node.CumulativeCost}.", 0.0, node.CumulativeCost));
            }

            if (!double.IsFinite(node.ParallelismFactor) || node.ParallelismFactor <= 0.0)
            {
                violations.Add(new CostViolation(node.NodeId, "INVALID_PARALLELISM",
                    $"Node '{node.NodeId}' has invalid parallelism factor: {node.ParallelismFactor}.", 1.0, node.ParallelismFactor));
                return;
            }

            double childSum = 0.0;
            foreach (CostedPlanNode child in node.Children)
            {
                VisitNode(child, visitedIds, violations, ref nodesChecked);
                if (double.IsFinite(child.CumulativeCost))
                {
                    childSum += child.CumulativeCost;
                    if (double.IsFinite(node.CumulativeCost) && node.ParallelismFactor <= 1.0 &&
                        node.CumulativeCost + _tolerance < child.CumulativeCost)
                    {
                        violations.Add(new CostViolation(
                            node.NodeId,
                            "CHILD_COST_EXCEEDS_PARENT",
                            $"Parent '{node.NodeId}' cumulative cost ({node.CumulativeCost}) is less than child '{child.NodeId}' ({child.CumulativeCost}).",
                            child.CumulativeCost,
                            node.CumulativeCost));
                    }
                }
            }

            if (double.IsFinite(node.CumulativeCost) && double.IsFinite(node.LocalCost))
            {
                double expectedMin = (childSum + node.LocalCost) / node.ParallelismFactor;
                if (node.CumulativeCost + _tolerance < expectedMin)
                {
                    violations.Add(new CostViolation(
                        node.NodeId,
                        "CUMULATIVE_BELOW_LOWER_BOUND",
                        $"Node '{node.NodeId}' cumulative cost ({node.CumulativeCost}) is below lower bound ({expectedMin}).",
                        expectedMin,
                        node.CumulativeCost));
                }
            }
        }

        private void VerifyEvaluatorBounds(
            CostedPlanNode node,
            Func<CostedPlanNode, double> evaluator,
            double maxRelativeError,
            List<CostViolation> violations)
        {
            double expected = evaluator(node);
            if (!double.IsFinite(expected) || expected < 0.0)
            {
                violations.Add(new CostViolation(node.NodeId, "EVALUATOR_INVALID",
                    $"Expected cost evaluator returned invalid value {expected}.", 0.0, expected));
            }
            else if (double.IsFinite(node.LocalCost))
            {
                double allowedDiff = _tolerance + Math.Max(expected, node.LocalCost) * maxRelativeError;
                if (Math.Abs(node.LocalCost - expected) > allowedDiff)
                {
                    violations.Add(new CostViolation(
                        node.NodeId,
                        "LOCAL_COST_DRIFT",
                        $"Node '{node.NodeId}' local cost ({node.LocalCost}) deviates from expected ({expected}).",
                        expected,
                        node.LocalCost));
                }
            }

            foreach (CostedPlanNode child in node.Children)
            {
                VerifyEvaluatorBounds(child, evaluator, maxRelativeError, violations);
            }
        }
    }
}
