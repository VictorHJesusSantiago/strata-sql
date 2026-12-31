using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Optimizer.Algebraic;

public enum SubqueryKind
{
    Exists,
    NotExists,
    In,
    NotIn,
    Scalar
}

public sealed record SubqueryNode(
    string SubqueryId,
    SubqueryKind Kind,
    string InnerTable,
    IReadOnlyList<string> OuterColumns,
    IReadOnlyList<string> InnerColumns,
    IReadOnlyList<SubqueryPredicate> Predicates,
    string? ProjectedColumn = null,
    string? AggregateFunction = null,
    bool IsJoinKeyNullable = false,
    bool HasLimit = false,
    bool HasVolatileExpression = false,
    bool HasDisjunctiveCorrelation = false);

public sealed record SubqueryPredicate(
    string LeftColumn,
    string Operator,
    string RightColumnOrLiteral,
    bool ReferencesOuter);

public sealed record DecorrelationPlan(
    string SubqueryId,
    string JoinStrategy,
    string InnerTable,
    IReadOnlyList<SubqueryPredicate> JoinPredicates,
    IReadOnlyList<SubqueryPredicate> InnerFilterPredicates,
    IReadOnlyList<SubqueryPredicate> ResidualPredicates,
    string? ReplacementExpression,
    bool RequiresNullAwareJoin,
    bool RequiresAggregateCoalesceToZero,
    bool WasDecorrelated,
    string Reason);

public sealed record DecorrelationBatchResult(
    IReadOnlyList<DecorrelationPlan> Plans,
    int DecorrelatedCount,
    int SkippedCount);

public sealed class SubqueryDecorrelationPass
{
    private static readonly HashSet<string> SupportedEquiOperators =
        new(StringComparer.OrdinalIgnoreCase) { "=" };

    private static readonly HashSet<string> SupportedNonEquiOperators =
        new(StringComparer.OrdinalIgnoreCase) { "!=", "<>", "<", "<=", ">", ">=" };

    private static readonly HashSet<string> ZeroCoalesceAggregates =
        new(StringComparer.OrdinalIgnoreCase) { "COUNT", "COUNT_BIG" };

    public DecorrelationPlan Decorrelate(SubqueryNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        ValidateNode(node);

        var outerSet = new HashSet<string>(node.OuterColumns, StringComparer.OrdinalIgnoreCase);
        var correlatedPreds = new List<SubqueryPredicate>();
        var innerFilters = new List<SubqueryPredicate>();

        foreach (SubqueryPredicate pred in node.Predicates)
        {
            if (IsCorrelatedPredicate(pred, outerSet))
            {
                correlatedPreds.Add(pred);
            }
            else
            {
                innerFilters.Add(pred);
            }
        }

        if (node.HasVolatileExpression)
        {
            return BuildSkipped(node, innerFilters, correlatedPreds, "Subquery contains volatile expressions.");
        }

        if (node.HasLimit && correlatedPreds.Count > 0)
        {
            return BuildSkipped(node, innerFilters, correlatedPreds, "Correlated subquery with LIMIT cannot be decorrelated directly.");
        }

        if (node.HasDisjunctiveCorrelation && correlatedPreds.Count > 0)
        {
            return BuildSkipped(node, innerFilters, correlatedPreds, "Disjunctive correlation predicates are not supported for rewrite.");
        }

        if (node.Kind == SubqueryKind.Scalar)
        {
            return RewriteScalarSubquery(node, correlatedPreds, innerFilters);
        }

        return RewriteMembershipSubquery(node, correlatedPreds, innerFilters);
    }

    public DecorrelationBatchResult DecorrelateAll(IReadOnlyList<SubqueryNode> nodes)
    {
        ArgumentNullException.ThrowIfNull(nodes);

        var plans = new List<DecorrelationPlan>(nodes.Count);
        int decorrelated = 0;
        int skipped = 0;

        foreach (SubqueryNode node in nodes)
        {
            DecorrelationPlan plan = Decorrelate(node);
            plans.Add(plan);
            if (plan.WasDecorrelated)
            {
                decorrelated++;
            }
            else
            {
                skipped++;
            }
        }

        return new DecorrelationBatchResult(plans, decorrelated, skipped);
    }

    public bool IsCorrelated(SubqueryNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        var outerSet = new HashSet<string>(node.OuterColumns, StringComparer.OrdinalIgnoreCase);
        return node.Predicates.Any(p => IsCorrelatedPredicate(p, outerSet));
    }

    private static DecorrelationPlan RewriteMembershipSubquery(
        SubqueryNode node,
        List<SubqueryPredicate> correlatedPreds,
        List<SubqueryPredicate> innerFilters)
    {
        var equiJoinPreds = new List<SubqueryPredicate>();
        var residualPreds = new List<SubqueryPredicate>();

        foreach (SubqueryPredicate pred in correlatedPreds)
        {
            if (SupportedEquiOperators.Contains(pred.Operator))
            {
                equiJoinPreds.Add(pred);
            }
            else if (SupportedNonEquiOperators.Contains(pred.Operator))
            {
                residualPreds.Add(pred);
            }
            else
            {
                return BuildSkipped(node, innerFilters, correlatedPreds, $"Unsupported correlation operator '{pred.Operator}'.");
            }
        }

        bool isNegated = node.Kind is SubqueryKind.NotExists or SubqueryKind.NotIn;
        bool isInSubquery = node.Kind is SubqueryKind.In or SubqueryKind.NotIn;
        bool requiresNullAware = node.Kind == SubqueryKind.NotIn && node.IsJoinKeyNullable;

        if (equiJoinPreds.Count == 0 && residualPreds.Count == 0)
        {
            if (isInSubquery && !string.IsNullOrWhiteSpace(node.ProjectedColumn))
            {
                string joinStrategy = isNegated ? "ANTI_JOIN" : "SEMI_JOIN";
                string reason = requiresNullAware
                    ? "Uncorrelated NOT IN with nullable key rewritten to null-aware anti-join."
                    : $"Uncorrelated {node.Kind} rewritten to {joinStrategy}.";
                return new DecorrelationPlan(
                    node.SubqueryId,
                    joinStrategy,
                    node.InnerTable,
                    Array.Empty<SubqueryPredicate>(),
                    innerFilters,
                    Array.Empty<SubqueryPredicate>(),
                    node.ProjectedColumn,
                    requiresNullAware,
                    false,
                    true,
                    reason);
            }

            string strategy = isNegated ? "CROSS_ANTI_EXISTS" : "CROSS_SEMI_EXISTS";
            return new DecorrelationPlan(
                node.SubqueryId,
                strategy,
                node.InnerTable,
                Array.Empty<SubqueryPredicate>(),
                innerFilters,
                Array.Empty<SubqueryPredicate>(),
                null,
                false,
                false,
                true,
                $"Uncorrelated {node.Kind} evaluated once via {strategy}.");
        }

        string targetStrategy = isNegated ? "ANTI_JOIN" : "SEMI_JOIN";
        string detail = requiresNullAware
            ? $"Rewritten {node.Kind} to null-aware {targetStrategy} preserving SQL three-valued logic."
            : $"Rewritten {node.Kind} to {targetStrategy} with {equiJoinPreds.Count} equi-join predicate(s).";

        return new DecorrelationPlan(
            node.SubqueryId,
            targetStrategy,
            node.InnerTable,
            equiJoinPreds,
            innerFilters,
            residualPreds,
            null,
            requiresNullAware,
            false,
            true,
            detail);
    }

    private static DecorrelationPlan RewriteScalarSubquery(
        SubqueryNode node,
        List<SubqueryPredicate> correlatedPreds,
        List<SubqueryPredicate> innerFilters)
    {
        if (string.IsNullOrWhiteSpace(node.ProjectedColumn))
        {
            return BuildSkipped(node, innerFilters, correlatedPreds, "Scalar subquery requires a projected column.");
        }

        var joinPreds = correlatedPreds
            .Where(p => SupportedEquiOperators.Contains(p.Operator))
            .ToList();
        var residual = correlatedPreds
            .Where(p => !SupportedEquiOperators.Contains(p.Operator))
            .ToList();

        if (residual.Count > 0)
        {
            return BuildSkipped(node, innerFilters, correlatedPreds, "Scalar subquery with non-equi correlation requires nested evaluation.");
        }

        bool coalesceZero = !string.IsNullOrWhiteSpace(node.AggregateFunction)
            && ZeroCoalesceAggregates.Contains(node.AggregateFunction);

        string replacement = coalesceZero
            ? $"COALESCE({node.SubqueryId}.{node.ProjectedColumn}, 0)"
            : $"{node.SubqueryId}.{node.ProjectedColumn}";

        return new DecorrelationPlan(
            node.SubqueryId,
            "LEFT_OUTER_JOIN_AGG",
            node.InnerTable,
            joinPreds,
            innerFilters,
            Array.Empty<SubqueryPredicate>(),
            replacement,
            false,
            coalesceZero,
            true,
            coalesceZero
                ? "Scalar aggregate subquery rewritten to LEFT OUTER JOIN with COALESCE-to-zero."
                : "Scalar subquery rewritten to LEFT OUTER JOIN with grouped aggregate.");
    }

    private static bool IsCorrelatedPredicate(SubqueryPredicate pred, HashSet<string> outerColumns)
    {
        if (pred.ReferencesOuter)
        {
            return true;
        }

        return outerColumns.Contains(pred.LeftColumn) || outerColumns.Contains(pred.RightColumnOrLiteral);
    }

    private static DecorrelationPlan BuildSkipped(
        SubqueryNode node,
        IReadOnlyList<SubqueryPredicate> innerFilters,
        IReadOnlyList<SubqueryPredicate> residualPreds,
        string reason)
    {
        return new DecorrelationPlan(
            node.SubqueryId,
            "CORRELATED_APPLY",
            node.InnerTable,
            Array.Empty<SubqueryPredicate>(),
            innerFilters,
            residualPreds,
            null,
            false,
            false,
            false,
            reason);
    }

    private static void ValidateNode(SubqueryNode node)
    {
        if (string.IsNullOrWhiteSpace(node.SubqueryId))
        {
            throw new ArgumentException("SubqueryId cannot be null or whitespace.", nameof(node));
        }

        if (string.IsNullOrWhiteSpace(node.InnerTable))
        {
            throw new ArgumentException("InnerTable cannot be null or whitespace.", nameof(node));
        }

        if (node.OuterColumns is null || node.InnerColumns is null || node.Predicates is null)
        {
            throw new ArgumentException("Subquery column and predicate collections must not be null.", nameof(node));
        }
    }
}
