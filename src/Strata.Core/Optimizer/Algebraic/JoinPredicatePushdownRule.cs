using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Optimizer.Algebraic;

public enum PushdownJoinType
{
    Inner,
    LeftOuter,
    RightOuter,
    FullOuter,
    Semi,
    Anti
}

public sealed record PredicateClause(
    string Expression,
    IReadOnlyList<string> ReferencedColumns,
    bool IsNullRejecting = true,
    bool IsVolatile = false);

public sealed record JoinNodeSpec(
    PushdownJoinType JoinType,
    IReadOnlyList<string> LeftColumns,
    IReadOnlyList<string> RightColumns,
    IReadOnlyList<PredicateClause> OnPredicates,
    IReadOnlyList<PredicateClause> WherePredicates);

public sealed record JoinPushdownResult(
    PushdownJoinType EffectiveJoinType,
    IReadOnlyList<PredicateClause> PushedToLeft,
    IReadOnlyList<PredicateClause> PushedToRight,
    IReadOnlyList<PredicateClause> RemainingOnPredicates,
    IReadOnlyList<PredicateClause> RemainingWherePredicates,
    bool JoinTypeSimplified);

public sealed class JoinPredicatePushdownRule
{
    public JoinPushdownResult Pushdown(JoinNodeSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ValidateSpec(spec);

        var leftCols = new HashSet<string>(spec.LeftColumns, StringComparer.OrdinalIgnoreCase);
        var rightCols = new HashSet<string>(spec.RightColumns, StringComparer.OrdinalIgnoreCase);

        var pushedLeft = new List<PredicateClause>();
        var pushedRight = new List<PredicateClause>();
        var remainingOn = new List<PredicateClause>();
        var remainingWhere = new List<PredicateClause>();

        PushdownJoinType effectiveJoin = SimplifyOuterJoinFromWhere(
            spec.JoinType,
            spec.WherePredicates,
            leftCols,
            rightCols);

        foreach (PredicateClause clause in spec.OnPredicates)
        {
            RouteOnPredicate(
                effectiveJoin,
                clause,
                leftCols,
                rightCols,
                pushedLeft,
                pushedRight,
                remainingOn);
        }

        foreach (PredicateClause clause in spec.WherePredicates)
        {
            RouteWherePredicate(
                effectiveJoin,
                clause,
                leftCols,
                rightCols,
                pushedLeft,
                pushedRight,
                remainingOn,
                remainingWhere);
        }

        return new JoinPushdownResult(
            effectiveJoin,
            pushedLeft,
            pushedRight,
            remainingOn,
            remainingWhere,
            effectiveJoin != spec.JoinType);
    }

    public static IReadOnlyList<PredicateClause> SplitConjuncts(
        string predicateExpression,
        Func<string, IReadOnlyList<string>> columnExtractor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(predicateExpression);
        ArgumentNullException.ThrowIfNull(columnExtractor);

        string[] parts = predicateExpression.Split(" AND ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var clauses = new List<PredicateClause>(parts.Length);

        foreach (string part in parts)
        {
            string trimmed = part.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            IReadOnlyList<string> cols = columnExtractor(trimmed);
            bool isNullRejecting = !trimmed.Contains("IS NULL", StringComparison.OrdinalIgnoreCase)
                && !trimmed.Contains("COALESCE", StringComparison.OrdinalIgnoreCase);
            clauses.Add(new PredicateClause(trimmed, cols, isNullRejecting));
        }

        return clauses;
    }

    private static PushdownJoinType SimplifyOuterJoinFromWhere(
        PushdownJoinType originalType,
        IReadOnlyList<PredicateClause> wherePredicates,
        HashSet<string> leftCols,
        HashSet<string> rightCols)
    {
        bool rejectsLeftNulls = false;
        bool rejectsRightNulls = false;

        foreach (PredicateClause clause in wherePredicates)
        {
            if (clause.IsVolatile || !clause.IsNullRejecting)
            {
                continue;
            }

            ColumnSide side = ClassifySide(clause.ReferencedColumns, leftCols, rightCols);
            if (side == ColumnSide.LeftOnly)
            {
                rejectsLeftNulls = true;
            }
            else if (side == ColumnSide.RightOnly)
            {
                rejectsRightNulls = true;
            }
        }

        return originalType switch
        {
            PushdownJoinType.LeftOuter when rejectsRightNulls => PushdownJoinType.Inner,
            PushdownJoinType.RightOuter when rejectsLeftNulls => PushdownJoinType.Inner,
            PushdownJoinType.FullOuter when rejectsLeftNulls && rejectsRightNulls => PushdownJoinType.Inner,
            PushdownJoinType.FullOuter when rejectsLeftNulls => PushdownJoinType.LeftOuter,
            PushdownJoinType.FullOuter when rejectsRightNulls => PushdownJoinType.RightOuter,
            _ => originalType
        };
    }

    private static void RouteOnPredicate(
        PushdownJoinType joinType,
        PredicateClause clause,
        HashSet<string> leftCols,
        HashSet<string> rightCols,
        List<PredicateClause> pushedLeft,
        List<PredicateClause> pushedRight,
        List<PredicateClause> remainingOn)
    {
        if (clause.IsVolatile)
        {
            remainingOn.Add(clause);
            return;
        }

        ColumnSide side = ClassifySide(clause.ReferencedColumns, leftCols, rightCols);

        switch (joinType)
        {
            case PushdownJoinType.Inner:
                if (side == ColumnSide.LeftOnly)
                {
                    pushedLeft.Add(clause);
                }
                else if (side == ColumnSide.RightOnly)
                {
                    pushedRight.Add(clause);
                }
                else
                {
                    remainingOn.Add(clause);
                }
                break;

            case PushdownJoinType.LeftOuter:
            case PushdownJoinType.Semi:
            case PushdownJoinType.Anti:
                if (side == ColumnSide.RightOnly)
                {
                    pushedRight.Add(clause);
                }
                else
                {
                    remainingOn.Add(clause);
                }
                break;

            case PushdownJoinType.RightOuter:
                if (side == ColumnSide.LeftOnly)
                {
                    pushedLeft.Add(clause);
                }
                else
                {
                    remainingOn.Add(clause);
                }
                break;

            default:
                remainingOn.Add(clause);
                break;
        }
    }

    private static void RouteWherePredicate(
        PushdownJoinType joinType,
        PredicateClause clause,
        HashSet<string> leftCols,
        HashSet<string> rightCols,
        List<PredicateClause> pushedLeft,
        List<PredicateClause> pushedRight,
        List<PredicateClause> remainingOn,
        List<PredicateClause> remainingWhere)
    {
        if (clause.IsVolatile)
        {
            remainingWhere.Add(clause);
            return;
        }

        ColumnSide side = ClassifySide(clause.ReferencedColumns, leftCols, rightCols);

        switch (joinType)
        {
            case PushdownJoinType.Inner:
                if (side == ColumnSide.LeftOnly)
                {
                    pushedLeft.Add(clause);
                }
                else if (side == ColumnSide.RightOnly)
                {
                    pushedRight.Add(clause);
                }
                else if (side == ColumnSide.Both)
                {
                    remainingOn.Add(clause);
                }
                else
                {
                    remainingWhere.Add(clause);
                }
                break;

            case PushdownJoinType.LeftOuter:
            case PushdownJoinType.Semi:
            case PushdownJoinType.Anti:
                if (side == ColumnSide.LeftOnly)
                {
                    pushedLeft.Add(clause);
                }
                else
                {
                    remainingWhere.Add(clause);
                }
                break;

            case PushdownJoinType.RightOuter:
                if (side == ColumnSide.RightOnly)
                {
                    pushedRight.Add(clause);
                }
                else
                {
                    remainingWhere.Add(clause);
                }
                break;

            default:
                remainingWhere.Add(clause);
                break;
        }
    }

    private static ColumnSide ClassifySide(
        IReadOnlyList<string> referencedColumns,
        HashSet<string> leftCols,
        HashSet<string> rightCols)
    {
        bool usesLeft = false;
        bool usesRight = false;

        foreach (string col in referencedColumns)
        {
            if (leftCols.Contains(col))
            {
                usesLeft = true;
            }
            else if (rightCols.Contains(col))
            {
                usesRight = true;
            }
        }

        if (usesLeft && usesRight)
        {
            return ColumnSide.Both;
        }

        if (usesLeft)
        {
            return ColumnSide.LeftOnly;
        }

        if (usesRight)
        {
            return ColumnSide.RightOnly;
        }

        return ColumnSide.None;
    }

    private static void ValidateSpec(JoinNodeSpec spec)
    {
        if (spec.LeftColumns.Count == 0)
        {
            throw new ArgumentException("LeftColumns must contain at least one column.", nameof(spec));
        }

        if (spec.RightColumns.Count == 0)
        {
            throw new ArgumentException("RightColumns must contain at least one column.", nameof(spec));
        }
    }

    private enum ColumnSide
    {
        None,
        LeftOnly,
        RightOnly,
        Both
    }
}
