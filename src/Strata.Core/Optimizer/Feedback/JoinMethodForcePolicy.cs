using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Optimizer.Feedback;

public enum PhysicalJoinMethod
{
    NestedLoops,
    HashJoin,
    MergeJoin
}

public sealed record JoinOperatorContext(
    string JoinId,
    double LeftRows,
    double RightRows,
    double LeftRowWidthBytes,
    double RightRowWidthBytes,
    bool IsEquiJoin,
    bool LeftSortedOnKey,
    bool RightSortedOnKey,
    bool HasInnerIndex,
    double MemoryBudgetMb,
    PhysicalJoinMethod? HintOverride = null);

public sealed record JoinPolicyRule(
    string RuleName,
    double? MaxLeftRowsForNestedLoops = null,
    double? MinRowsForHashJoin = null,
    double? MaxMemoryMbForHashJoin = null,
    bool RequireEquiJoinForHash = true,
    bool RequireSortedForMerge = false,
    bool AllowHintOverride = true,
    int Priority = 0);

public sealed record JoinPolicyDecision(
    string JoinId,
    PhysicalJoinMethod SelectedMethod,
    PhysicalJoinMethod? RejectedHint,
    bool UsedHintOverride,
    bool FellBackToSafeMethod,
    string MatchedRule,
    string Reason);

public sealed class JoinMethodForcePolicy
{
    private const double HashOverheadFactor = 1.65;
    private readonly List<JoinPolicyRule> _rules = new();

    public JoinMethodForcePolicy()
    {
    }

    public JoinMethodForcePolicy(IEnumerable<JoinPolicyRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        foreach (var rule in rules)
        {
            AddRule(rule);
        }
    }

    public void AddRule(JoinPolicyRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        if (string.IsNullOrWhiteSpace(rule.RuleName))
        {
            throw new ArgumentException("Rule name cannot be empty.", nameof(rule));
        }

        _rules.Add(rule);
    }

    public static double EstimateHashBuildMemoryMb(JoinOperatorContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var leftBytes = Math.Max(0.0, context.LeftRows) * Math.Max(1.0, context.LeftRowWidthBytes);
        var rightBytes = Math.Max(0.0, context.RightRows) * Math.Max(1.0, context.RightRowWidthBytes);
        var buildBytes = Math.Min(leftBytes, rightBytes) * HashOverheadFactor;
        return buildBytes / (1024.0 * 1024.0);
    }

    public bool IsMethodFeasible(
        PhysicalJoinMethod method,
        JoinOperatorContext context,
        out string reason)
    {
        ArgumentNullException.ThrowIfNull(context);
        switch (method)
        {
            case PhysicalJoinMethod.NestedLoops:
                reason = "Nested loops is structurally feasible for any predicate.";
                return true;

            case PhysicalJoinMethod.HashJoin:
                if (!context.IsEquiJoin)
                {
                    reason = "Hash join requires an equi-join predicate.";
                    return false;
                }

                var requiredMb = EstimateHashBuildMemoryMb(context);
                if (context.MemoryBudgetMb > 0.0 && requiredMb > context.MemoryBudgetMb)
                {
                    reason = $"Hash build requires {requiredMb:F2} MB, exceeding budget {context.MemoryBudgetMb:F2} MB.";
                    return false;
                }

                reason = "Hash join is feasible within memory budget.";
                return true;

            case PhysicalJoinMethod.MergeJoin:
                if (!context.IsEquiJoin)
                {
                    reason = "Merge join requires an equi-join predicate.";
                    return false;
                }

                reason = context.LeftSortedOnKey && context.RightSortedOnKey
                    ? "Merge join is feasible with pre-sorted inputs."
                    : "Merge join is feasible with explicit sort operators.";
                return true;

            default:
                reason = "Unknown join method.";
                return false;
        }
    }

    public JoinPolicyDecision Evaluate(JoinOperatorContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (string.IsNullOrWhiteSpace(context.JoinId))
        {
            throw new ArgumentException("Join id cannot be empty.", nameof(context));
        }

        if (context.LeftRows < 0.0 || context.RightRows < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(context), "Row counts must be non-negative.");
        }

        var activeRule = _rules
            .OrderByDescending(r => r.Priority)
            .ThenBy(r => r.RuleName, StringComparer.Ordinal)
            .FirstOrDefault()
            ?? new JoinPolicyRule("DefaultEnterprisePolicy", MaxLeftRowsForNestedLoops: 1_000, MinRowsForHashJoin: 500);

        if (context.HintOverride.HasValue)
        {
            var requested = context.HintOverride.Value;
            if (!activeRule.AllowHintOverride)
            {
                var policyFallback = SelectBestByPolicy(context, activeRule);
                return new JoinPolicyDecision(
                    context.JoinId,
                    policyFallback.Method,
                    requested,
                    UsedHintOverride: false,
                    FellBackToSafeMethod: true,
                    activeRule.RuleName,
                    $"Policy '{activeRule.RuleName}' forbids hint overrides; {policyFallback.Reason}");
            }

            if (IsMethodFeasible(requested, context, out var feasibilityReason))
            {
                return new JoinPolicyDecision(
                    context.JoinId,
                    requested,
                    RejectedHint: null,
                    UsedHintOverride: true,
                    FellBackToSafeMethod: false,
                    activeRule.RuleName,
                    $"Applied hint {requested}: {feasibilityReason}");
            }

            var fallback = SelectBestByPolicy(context, activeRule);
            return new JoinPolicyDecision(
                context.JoinId,
                fallback.Method,
                requested,
                UsedHintOverride: false,
                FellBackToSafeMethod: true,
                activeRule.RuleName,
                $"Rejected hint {requested} ({feasibilityReason}). Fallback: {fallback.Reason}");
        }

        var selected = SelectBestByPolicy(context, activeRule);
        return new JoinPolicyDecision(
            context.JoinId,
            selected.Method,
            RejectedHint: null,
            UsedHintOverride: false,
            FellBackToSafeMethod: false,
            activeRule.RuleName,
            selected.Reason);
    }

    public IReadOnlyList<JoinPolicyDecision> EvaluatePlan(IEnumerable<JoinOperatorContext> joins)
    {
        ArgumentNullException.ThrowIfNull(joins);
        return joins.Select(Evaluate).ToList();
    }

    private (PhysicalJoinMethod Method, string Reason) SelectBestByPolicy(
        JoinOperatorContext context,
        JoinPolicyRule rule)
    {
        if (!context.IsEquiJoin)
        {
            return (PhysicalJoinMethod.NestedLoops, "Non-equi join requires nested loops.");
        }

        if (context.LeftSortedOnKey && context.RightSortedOnKey)
        {
            return (PhysicalJoinMethod.MergeJoin, "Both inputs are pre-sorted on join key.");
        }

        var nlThreshold = rule.MaxLeftRowsForNestedLoops ?? 1_000.0;
        if (context.LeftRows <= nlThreshold && (context.HasInnerIndex || context.RightRows <= 10_000.0))
        {
            return (PhysicalJoinMethod.NestedLoops, "Small outer input favors nested loops.");
        }

        var hashMinRows = rule.MinRowsForHashJoin ?? 500.0;
        var hashMemMb = EstimateHashBuildMemoryMb(context);
        var hashMemAllowed = rule.MaxMemoryMbForHashJoin.HasValue
            ? hashMemMb <= rule.MaxMemoryMbForHashJoin.Value
            : (context.MemoryBudgetMb <= 0.0 || hashMemMb <= context.MemoryBudgetMb);

        if (Math.Max(context.LeftRows, context.RightRows) >= hashMinRows
            && (!rule.RequireEquiJoinForHash || context.IsEquiJoin)
            && hashMemAllowed)
        {
            return (PhysicalJoinMethod.HashJoin, $"Hash join fits build memory ({hashMemMb:F2} MB).");
        }

        if (!rule.RequireSortedForMerge)
        {
            return (PhysicalJoinMethod.MergeJoin, "Selected merge join to avoid hash memory pressure.");
        }

        return (PhysicalJoinMethod.NestedLoops, "Fallback to nested loops under current policy constraints.");
    }
}
