using System;
using System.Collections.Generic;
using System.Text;

namespace Strata.Core.Optimizer;

public sealed record JoinTableRelation(string TableName, long EstimatedRows);

public sealed record JoinOrderPlan(
    IReadOnlyList<string> OrderedTables,
    double EstimatedTotalCost,
    long EstimatedOutputRows);

/// <summary>
/// Estimador de ordem de junção (Join Ordering) baseado em cardinalidade das tabelas
/// usando seleção gulosa pelo menor produto intermediário de linhas.
/// </summary>
public static class JoinOrderCostEstimator
{
    public static JoinOrderPlan ChooseGreedyLeftDeepOrder(
        IReadOnlyList<JoinTableRelation> relations,
        double defaultJoinSelectivity = 0.2)
    {
        ArgumentNullException.ThrowIfNull(relations);
        if (relations.Count == 0)
        {
            return new JoinOrderPlan(Array.Empty<string>(), 0.0, 0);
        }

        double sel = Math.Clamp(defaultJoinSelectivity, 0.001, 1.0);
        List<JoinTableRelation> remaining = new(relations);
        remaining.Sort((a, b) =>
        {
            int cmp = a.EstimatedRows.CompareTo(b.EstimatedRows);
            return cmp != 0 ? cmp : string.Compare(a.TableName, b.TableName, StringComparison.OrdinalIgnoreCase);
        });

        List<string> order = new(relations.Count) { remaining[0].TableName };
        long currentRows = Math.Max(1, remaining[0].EstimatedRows);
        double totalCost = currentRows * 1.0;
        remaining.RemoveAt(0);

        while (remaining.Count > 0)
        {
            int bestIdx = 0;
            double bestStepCost = double.MaxValue;
            long bestOutRows = currentRows;

            for (int i = 0; i < remaining.Count; i++)
            {
                long rightRows = Math.Max(1, remaining[i].EstimatedRows);
                long nextOut = Math.Max(1, (long)Math.Round(currentRows * rightRows * sel));
                double stepCost = rightRows + currentRows * 0.5 + nextOut * 0.25;
                if (stepCost < bestStepCost)
                {
                    bestStepCost = stepCost;
                    bestIdx = i;
                    bestOutRows = nextOut;
                }
            }

            order.Add(remaining[bestIdx].TableName);
            totalCost += bestStepCost;
            currentRows = bestOutRows;
            remaining.RemoveAt(bestIdx);
        }

        return new JoinOrderPlan(order, totalCost, currentRows);
    }

    public static string FormatJoinPlan(JoinOrderPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        StringBuilder sb = new();
        sb.AppendLine("=== Ordem Estimada de Junção ===");
        sb.AppendLine($"Sequência      : {string.Join(" -> ", plan.OrderedTables)}");
        sb.AppendLine($"Custo Total    : {plan.EstimatedTotalCost:F2}");
        sb.AppendLine($"Linhas Saída   : {plan.EstimatedOutputRows}");
        return sb.ToString().TrimEnd();
    }

    public static double CompareNaiveVsOptimizedRatio(
        IReadOnlyList<JoinTableRelation> relations,
        double defaultJoinSelectivity = 0.2)
    {
        ArgumentNullException.ThrowIfNull(relations);
        if (relations.Count <= 1)
        {
            return 1.0;
        }
        double sel = Math.Clamp(defaultJoinSelectivity, 0.001, 1.0);
        long naiveRows = Math.Max(1, relations[0].EstimatedRows);
        double naiveCost = naiveRows;
        for (int i = 1; i < relations.Count; i++)
        {
            long rightRows = Math.Max(1, relations[i].EstimatedRows);
            long outRows = Math.Max(1, (long)Math.Round(naiveRows * rightRows * sel));
            naiveCost += rightRows + naiveRows * 0.5 + outRows * 0.25;
            naiveRows = outRows;
        }

        JoinOrderPlan best = ChooseGreedyLeftDeepOrder(relations, sel);
        return best.EstimatedTotalCost <= 0.0 ? 1.0 : naiveCost / best.EstimatedTotalCost;
    }

    public static double EstimateHashJoinStepCost(long buildRows, long probeRows, double selectivity)
    {
        long left = Math.Max(1, buildRows);
        long right = Math.Max(1, probeRows);
        double sel = Math.Clamp(selectivity, 0.001, 1.0);
        long outRows = Math.Max(1, (long)Math.Round(left * right * sel));
        return left * 1.2 + right + outRows * 0.25;
    }

    public static bool IsStrictlyIncreasingCardinality(IReadOnlyList<JoinTableRelation> ordered)
    {
        for (int i = 1; i < ordered.Count; i++)
        {
            if (ordered[i].EstimatedRows < ordered[i - 1].EstimatedRows)
            {
                return false;
            }
        }
        return true;
    }
}
