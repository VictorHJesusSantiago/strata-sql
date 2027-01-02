using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Strata.Core.Verification.OptimizerSuite;

public sealed record PlanNode(
    string OperatorType,
    string Label,
    double EstimatedCost,
    long EstimatedRows,
    IReadOnlyList<PlanNode> Children);

public sealed record PlanDiffEntry(
    string Path,
    string Kind,
    string? BaselineDetail,
    string? CandidateDetail,
    double CostDelta);

public sealed record RegressionThresholds(
    double MaxCostRegressionRatio = 1.25,
    double MaxRowEstimateDriftRatio = 2.0,
    bool DisallowNewFullScans = true);

public sealed record PlanRegressionReport(
    bool HasRegressions,
    double TotalCostRatio,
    IReadOnlyList<PlanDiffEntry> Diffs,
    IReadOnlyList<string> Violations);

public sealed class PlanDiffRegressionChecker
{
    private static readonly HashSet<string> FullScanOperators = new(StringComparer.OrdinalIgnoreCase)
    {
        "SeqScan",
        "FullScan",
        "TableScan"
    };

    public PlanRegressionReport ComparePlans(
        PlanNode baseline,
        PlanNode candidate,
        RegressionThresholds? thresholds = null)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(candidate);

        RegressionThresholds effective = thresholds ?? new RegressionThresholds();
        if (effective.MaxCostRegressionRatio <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(thresholds), "MaxCostRegressionRatio must be positive.");
        }

        if (effective.MaxRowEstimateDriftRatio <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(thresholds), "MaxRowEstimateDriftRatio must be positive.");
        }

        var diffs = new List<PlanDiffEntry>();
        var violations = new List<string>();
        DiffRecursive(baseline, candidate, "root", effective, diffs, violations);

        double baseCost = Math.Max(0.0001, baseline.EstimatedCost);
        double totalCostRatio = candidate.EstimatedCost / baseCost;
        if (totalCostRatio > effective.MaxCostRegressionRatio)
        {
            violations.Add(
                $"Total cost regressed from {baseline.EstimatedCost:F2} to {candidate.EstimatedCost:F2} ({totalCostRatio:F2}x).");
        }

        return new PlanRegressionReport(violations.Count > 0, totalCostRatio, diffs, violations);
    }

    public string ComputePlanFingerprint(PlanNode root)
    {
        ArgumentNullException.ThrowIfNull(root);
        if (root.Children.Count == 0)
        {
            return $"{root.OperatorType}({root.Label})";
        }

        string children = string.Join(",", root.Children.Select(ComputePlanFingerprint));
        return $"{root.OperatorType}({root.Label})[{children}]";
    }

    public IReadOnlyDictionary<string, PlanRegressionReport> EvaluateBatch(
        IReadOnlyDictionary<string, (PlanNode Baseline, PlanNode Candidate)> cases,
        RegressionThresholds? thresholds = null)
    {
        ArgumentNullException.ThrowIfNull(cases);
        var results = new Dictionary<string, PlanRegressionReport>(StringComparer.Ordinal);
        foreach (var pair in cases)
        {
            results[pair.Key] = ComparePlans(pair.Value.Baseline, pair.Value.Candidate, thresholds);
        }

        return results;
    }

    public string FormatDiffReport(PlanRegressionReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var sb = new StringBuilder();
        sb.AppendLine($"Status: {(report.HasRegressions ? "REGRESSION" : "OK")} | CostRatio: {report.TotalCostRatio:F2}x");
        foreach (var diff in report.Diffs)
        {
            sb.AppendLine($"  [{diff.Kind}] {diff.Path}: {diff.BaselineDetail ?? "-"} -> {diff.CandidateDetail ?? "-"} (Δcost={diff.CostDelta:+0.00;-0.00;0.00})");
        }

        foreach (var violation in report.Violations)
        {
            sb.AppendLine($"  VIOLATION: {violation}");
        }

        return sb.ToString();
    }

    private static void DiffRecursive(
        PlanNode baseline,
        PlanNode candidate,
        string path,
        RegressionThresholds thresholds,
        List<PlanDiffEntry> diffs,
        List<string> violations)
    {
        double costDelta = candidate.EstimatedCost - baseline.EstimatedCost;
        if (!string.Equals(baseline.OperatorType, candidate.OperatorType, StringComparison.Ordinal))
        {
            diffs.Add(new PlanDiffEntry(
                path,
                "OperatorChanged",
                $"{baseline.OperatorType}({baseline.Label})",
                $"{candidate.OperatorType}({candidate.Label})",
                costDelta));

            if (thresholds.DisallowNewFullScans &&
                FullScanOperators.Contains(candidate.OperatorType) &&
                !FullScanOperators.Contains(baseline.OperatorType))
            {
                violations.Add($"Introduced full scan '{candidate.OperatorType}' at {path}.");
            }
        }
        else if (!string.Equals(baseline.Label, candidate.Label, StringComparison.Ordinal))
        {
            diffs.Add(new PlanDiffEntry(path, "LabelChanged", baseline.Label, candidate.Label, costDelta));
        }

        double minRows = Math.Max(1.0, Math.Min(baseline.EstimatedRows, candidate.EstimatedRows));
        double maxRows = Math.Max(1.0, Math.Max(baseline.EstimatedRows, candidate.EstimatedRows));
        double rowDrift = maxRows / minRows;
        if (rowDrift > thresholds.MaxRowEstimateDriftRatio)
        {
            diffs.Add(new PlanDiffEntry(
                path,
                "RowEstimateDrift",
                baseline.EstimatedRows.ToString(),
                candidate.EstimatedRows.ToString(),
                costDelta));
            violations.Add($"Row estimate drifted {rowDrift:F2}x at {path} ({baseline.EstimatedRows} vs {candidate.EstimatedRows}).");
        }

        int shared = Math.Min(baseline.Children.Count, candidate.Children.Count);
        for (int i = 0; i < shared; i++)
        {
            DiffRecursive(baseline.Children[i], candidate.Children[i], $"{path}.{i}", thresholds, diffs, violations);
        }

        for (int i = shared; i < baseline.Children.Count; i++)
        {
            var removed = baseline.Children[i];
            diffs.Add(new PlanDiffEntry($"{path}.{i}", "NodeRemoved", $"{removed.OperatorType}({removed.Label})", null, -removed.EstimatedCost));
        }

        for (int i = shared; i < candidate.Children.Count; i++)
        {
            var added = candidate.Children[i];
            diffs.Add(new PlanDiffEntry($"{path}.{i}", "NodeAdded", null, $"{added.OperatorType}({added.Label})", added.EstimatedCost));
            if (thresholds.DisallowNewFullScans && FullScanOperators.Contains(added.OperatorType))
            {
                violations.Add($"Added full scan '{added.OperatorType}' at {path}.{i}.");
            }
        }
    }
}
