using System;

namespace Strata.Core.Optimizer.Algebraic;

public enum LimitJoinKind
{
    Inner,
    LeftOuter,
    RightOuter,
    FullOuter,
    Cross,
    Semi,
    Anti
}

public sealed record LimitSpec(long Limit, long Offset = 0)
{
    public long TotalFetchCount()
    {
        if (Limit < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(Limit), "LIMIT cannot be negative.");
        }

        if (Offset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(Offset), "OFFSET cannot be negative.");
        }

        if (Limit > long.MaxValue - Offset)
        {
            return long.MaxValue;
        }

        return Limit + Offset;
    }
}

public sealed record JoinCardinalityInfo(
    LimitJoinKind JoinKind,
    long LeftRowEstimate,
    long RightRowEstimate,
    bool IsLeftKeyUnique,
    bool IsRightKeyUnique,
    bool HasPostJoinFilter,
    bool HasSortOrder,
    bool SortMatchesLeftOnly,
    bool SortMatchesRightOnly,
    bool HasNonNullGuaranteedMatch);

public sealed record LimitPushdownDecision(
    bool CanPushLeft,
    bool CanPushRight,
    long? LeftPushedLimit,
    long? RightPushedLimit,
    bool KeepRootLimit,
    bool CanShortCircuitEmpty,
    string Strategy,
    string Reason);

public sealed class LimitPushdownThroughJoin
{
    public LimitPushdownDecision Evaluate(LimitSpec limitSpec, JoinCardinalityInfo info)
    {
        ArgumentNullException.ThrowIfNull(limitSpec);
        ArgumentNullException.ThrowIfNull(info);

        long totalFetch = limitSpec.TotalFetchCount();
        ValidateCardinality(info);

        if (limitSpec.Limit == 0)
        {
            return new LimitPushdownDecision(
                false,
                false,
                0,
                0,
                false,
                true,
                "SHORT_CIRCUIT_ZERO_LIMIT",
                "LIMIT 0 always produces an empty result without executing the join.");
        }

        if (info.JoinKind == LimitJoinKind.Cross && (info.LeftRowEstimate == 0 || info.RightRowEstimate == 0))
        {
            return new LimitPushdownDecision(
                false,
                false,
                0,
                0,
                false,
                true,
                "SHORT_CIRCUIT_EMPTY_CROSS",
                "Cross join with an empty input produces zero rows.");
        }

        if (info.HasPostJoinFilter)
        {
            return BuildNoPush("Post-join filter may discard matched rows before LIMIT is applied.");
        }

        if (info.HasSortOrder && !info.SortMatchesLeftOnly && !info.SortMatchesRightOnly)
        {
            return BuildNoPush("Sort order spans both sides of the join; LIMIT must execute after sorting.");
        }

        return info.JoinKind switch
        {
            LimitJoinKind.Cross => EvaluateCrossJoin(totalFetch, info),
            LimitJoinKind.LeftOuter => EvaluateLeftOuterJoin(totalFetch, limitSpec.Offset, info),
            LimitJoinKind.RightOuter => EvaluateRightOuterJoin(totalFetch, limitSpec.Offset, info),
            LimitJoinKind.Inner => EvaluateInnerJoin(totalFetch, limitSpec.Offset, info),
            LimitJoinKind.Semi or LimitJoinKind.Anti => BuildNoPush("Semi/Anti join may filter left rows depending on existence checks."),
            LimitJoinKind.FullOuter => BuildNoPush("Full outer join can emit unmatched rows from both sides."),
            _ => BuildNoPush($"Unsupported join kind '{info.JoinKind}'.")
        };
    }

    private static LimitPushdownDecision EvaluateCrossJoin(long totalFetch, JoinCardinalityInfo info)
    {
        if (info.HasSortOrder)
        {
            return BuildNoPush("Ordered cross join cannot truncate inputs safely without order-preserving plan.");
        }

        long leftBound = Math.Min(totalFetch, Math.Max(1, info.LeftRowEstimate));
        long rightBound = Math.Min(totalFetch, Math.Max(1, info.RightRowEstimate));

        return new LimitPushdownDecision(
            true,
            true,
            leftBound,
            rightBound,
            true,
            false,
            "PUSH_CROSS_BOTH_SIDES",
            "Unsorted cross join can safely cap both inputs to LIMIT+OFFSET while keeping root LIMIT.");
    }

    private static LimitPushdownDecision EvaluateLeftOuterJoin(long totalFetch, long offset, JoinCardinalityInfo info)
    {
        bool orderCompatible = !info.HasSortOrder || info.SortMatchesLeftOnly;
        if (info.IsRightKeyUnique && orderCompatible)
        {
            return new LimitPushdownDecision(
                true,
                false,
                totalFetch,
                null,
                offset > 0,
                false,
                "PUSH_LEFT_UNIQUE_OUTER",
                "Right key is unique so each left row emits exactly one output row; safe to push LIMIT+OFFSET left.");
        }

        return BuildNoPush("Left outer join requires unique right key and left-compatible ordering to push LIMIT.");
    }

    private static LimitPushdownDecision EvaluateRightOuterJoin(long totalFetch, long offset, JoinCardinalityInfo info)
    {
        bool orderCompatible = !info.HasSortOrder || info.SortMatchesRightOnly;
        if (info.IsLeftKeyUnique && orderCompatible)
        {
            return new LimitPushdownDecision(
                false,
                true,
                null,
                totalFetch,
                offset > 0,
                false,
                "PUSH_RIGHT_UNIQUE_OUTER",
                "Left key is unique so each right row emits exactly one output row; safe to push LIMIT+OFFSET right.");
        }

        return BuildNoPush("Right outer join requires unique left key and right-compatible ordering to push LIMIT.");
    }

    private static LimitPushdownDecision EvaluateInnerJoin(long totalFetch, long offset, JoinCardinalityInfo info)
    {
        bool leftOrderOk = !info.HasSortOrder || info.SortMatchesLeftOnly;
        if (info.IsRightKeyUnique && info.HasNonNullGuaranteedMatch && leftOrderOk)
        {
            return new LimitPushdownDecision(
                true,
                false,
                totalFetch,
                null,
                offset > 0,
                false,
                "PUSH_LEFT_TOTAL_FK_INNER",
                "Right key is unique and match is guaranteed (total FK); safe to push LIMIT+OFFSET left.");
        }

        bool rightOrderOk = !info.HasSortOrder || info.SortMatchesRightOnly;
        if (info.IsLeftKeyUnique && info.HasNonNullGuaranteedMatch && rightOrderOk)
        {
            return new LimitPushdownDecision(
                false,
                true,
                null,
                totalFetch,
                offset > 0,
                false,
                "PUSH_RIGHT_TOTAL_FK_INNER",
                "Left key is unique and match is guaranteed (total FK); safe to push LIMIT+OFFSET right.");
        }

        return BuildNoPush("Inner join without guaranteed 1:1 matching cannot safely drop unmatched rows before joining.");
    }

    private static LimitPushdownDecision BuildNoPush(string reason)
    {
        return new LimitPushdownDecision(
            false,
            false,
            null,
            null,
            true,
            false,
            "KEEP_ROOT_LIMIT",
            reason);
    }

    private static void ValidateCardinality(JoinCardinalityInfo info)
    {
        if (info.LeftRowEstimate < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(info), "LeftRowEstimate cannot be negative.");
        }

        if (info.RightRowEstimate < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(info), "RightRowEstimate cannot be negative.");
        }
    }
}
