using System;
using System.Collections.Generic;
using System.Text;

namespace Strata.Core.Optimizer;

public sealed record PlanDiffReport(
    string BaselineRootOperator,
    string CandidateRootOperator,
    double CostDelta,
    double CostReductionPercent,
    long RowsDelta,
    bool SameTopology,
    IReadOnlyList<string> Differences);

/// <summary>
/// Comparador estrutural e de custos entre dois planos físicos (baseline vs otimizado/atualizado).
/// </summary>
public static class QueryPlanDiffTool
{
    public static PlanDiffReport Compare(PhysicalPlanNode baseline, PhysicalPlanNode candidate)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(candidate);

        List<string> diffs = new();
        CompareRecursive(baseline, candidate, "raiz", diffs);

        double costDelta = candidate.EstimatedCost - baseline.EstimatedCost;
        double reductionPct = baseline.EstimatedCost <= 0.0
            ? 0.0
            : ((baseline.EstimatedCost - candidate.EstimatedCost) * 100.0) / baseline.EstimatedCost;
        long rowsDelta = candidate.EstimatedRows - baseline.EstimatedRows;

        return new PlanDiffReport(
            baseline.OperatorName,
            candidate.OperatorName,
            costDelta,
            reductionPct,
            rowsDelta,
            diffs.Count == 0,
            diffs);
    }

    public static string FormatDiffReport(PlanDiffReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        StringBuilder sb = new();
        sb.AppendLine("=== Comparativo de Planos Físicos ===");
        sb.AppendLine($"Baseline       : {report.BaselineRootOperator}");
        sb.AppendLine($"Candidato      : {report.CandidateRootOperator}");
        sb.AppendLine($"Delta de Custo : {report.CostDelta:+0.00;-0.00;0.00} ({report.CostReductionPercent:F1}% economia)");
        sb.AppendLine($"Delta de Linhas: {report.RowsDelta:+0;-0;0}");
        if (report.Differences.Count == 0)
        {
            sb.AppendLine("Topologia      : Idêntica");
        }
        else
        {
            sb.AppendLine("Divergências:");
            foreach (string d in report.Differences)
            {
                sb.AppendLine($"  - {d}");
            }
        }
        return sb.ToString().TrimEnd();
    }

    private static void CompareRecursive(
        PhysicalPlanNode left,
        PhysicalPlanNode right,
        string path,
        List<string> diffs)
    {
        if (!string.Equals(left.OperatorName, right.OperatorName, StringComparison.Ordinal))
        {
            diffs.Add($"{path}: operador '{left.OperatorName}' alterado para '{right.OperatorName}'.");
        }
        if (Math.Abs(left.EstimatedCost - right.EstimatedCost) > 0.05)
        {
            diffs.Add($"{path}: custo {left.EstimatedCost:F1} -> {right.EstimatedCost:F1}.");
        }

        int shared = Math.Min(left.Children.Count, right.Children.Count);
        for (int i = 0; i < shared; i++)
        {
            CompareRecursive(left.Children[i], right.Children[i], $"{path}/filho[{i}]", diffs);
        }
        if (left.Children.Count != right.Children.Count)
        {
            diffs.Add($"{path}: aridade {left.Children.Count} -> {right.Children.Count}.");
        }
    }

    public static bool ContainsOperator(PhysicalPlanNode root, string operatorPrefix)
    {
        if (root.OperatorName.StartsWith(operatorPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        foreach (PhysicalPlanNode child in root.Children)
        {
            if (ContainsOperator(child, operatorPrefix))
            {
                return true;
            }
        }
        return false;
    }

    public static bool HasIndexSeekUpgrade(PhysicalPlanNode baseline, PhysicalPlanNode candidate)
    {
        return ContainsOperator(baseline, "SeqScan") && !ContainsOperator(baseline, "IndexSeek")
            && ContainsOperator(candidate, "IndexSeek");
    }
}
