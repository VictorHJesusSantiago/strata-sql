using System;
using System.Collections.Generic;
using Strata.Core.Optimizer.Algebraic;
using Xunit;

namespace Strata.Core.Tests.Optimizer.Algebraic;

public class AlgebraicRulesTests
{
    [Fact]
    public void SubqueryDecorrelation_CorrelatedExists_RewritesToSemiJoin()
    {
        var pass = new SubqueryDecorrelationPass();
        var node = new SubqueryNode(
            "sq1",
            SubqueryKind.Exists,
            "orders",
            new[] { "c.id" },
            new[] { "o.customer_id", "o.status" },
            new[]
            {
                new SubqueryPredicate("o.customer_id", "=", "c.id", true),
                new SubqueryPredicate("o.status", "=", "'PAID'", false)
            });

        DecorrelationPlan plan = pass.Decorrelate(node);

        Assert.True(plan.WasDecorrelated);
        Assert.Equal("SEMI_JOIN", plan.JoinStrategy);
        Assert.Single(plan.JoinPredicates);
        Assert.Single(plan.InnerFilterPredicates);
        Assert.Empty(plan.ResidualPredicates);
        Assert.False(plan.RequiresNullAwareJoin);
    }

    [Fact]
    public void SubqueryDecorrelation_NullableNotIn_UsesNullAwareAntiJoin()
    {
        var pass = new SubqueryDecorrelationPass();
        var node = new SubqueryNode(
            "sq2",
            SubqueryKind.NotIn,
            "blocked_users",
            new[] { "u.id" },
            new[] { "b.user_id" },
            new[]
            {
                new SubqueryPredicate("u.id", "=", "b.user_id", true)
            },
            ProjectedColumn: "user_id",
            IsJoinKeyNullable: true);

        DecorrelationPlan plan = pass.Decorrelate(node);

        Assert.True(plan.WasDecorrelated);
        Assert.Equal("ANTI_JOIN", plan.JoinStrategy);
        Assert.True(plan.RequiresNullAwareJoin);
    }

    [Fact]
    public void SubqueryDecorrelation_ScalarCount_RewritesWithCoalesceZero()
    {
        var pass = new SubqueryDecorrelationPass();
        var node = new SubqueryNode(
            "sq3",
            SubqueryKind.Scalar,
            "items",
            new[] { "o.id" },
            new[] { "i.order_id" },
            new[]
            {
                new SubqueryPredicate("i.order_id", "=", "o.id", true)
            },
            ProjectedColumn: "cnt",
            AggregateFunction: "COUNT");

        DecorrelationPlan plan = pass.Decorrelate(node);

        Assert.True(plan.WasDecorrelated);
        Assert.Equal("LEFT_OUTER_JOIN_AGG", plan.JoinStrategy);
        Assert.True(plan.RequiresAggregateCoalesceToZero);
        Assert.Equal("COALESCE(sq3.cnt, 0)", plan.ReplacementExpression);
    }

    [Fact]
    public void SubqueryDecorrelation_SkipsVolatileOrCorrelatedLimit_AndValidates()
    {
        var pass = new SubqueryDecorrelationPass();
        var volatileNode = new SubqueryNode(
            "sq4",
            SubqueryKind.Exists,
            "t",
            new[] { "a.id" },
            new[] { "t.id" },
            new[] { new SubqueryPredicate("t.id", "=", "a.id", true) },
            HasVolatileExpression: true);

        DecorrelationPlan skipped = pass.Decorrelate(volatileNode);
        Assert.False(skipped.WasDecorrelated);
        Assert.Equal("CORRELATED_APPLY", skipped.JoinStrategy);

        var limitNode = volatileNode with { SubqueryId = "sq5", HasVolatileExpression = false, HasLimit = true };
        Assert.False(pass.Decorrelate(limitNode).WasDecorrelated);

        var invalid = volatileNode with { InnerTable = " " };
        Assert.Throws<ArgumentException>(() => pass.Decorrelate(invalid));
        Assert.Throws<ArgumentNullException>(() => pass.Decorrelate(null!));
    }

    [Fact]
    public void SubqueryDecorrelation_BatchDecorrelate_CountsResults()
    {
        var pass = new SubqueryDecorrelationPass();
        var n1 = new SubqueryNode(
            "b1",
            SubqueryKind.NotExists,
            "returns",
            new[] { "o.id" },
            new[] { "r.order_id" },
            new[] { new SubqueryPredicate("r.order_id", "=", "o.id", true) });
        var n2 = new SubqueryNode(
            "b2",
            SubqueryKind.Exists,
            "notes",
            new[] { "o.id" },
            new[] { "n.order_id" },
            new[] { new SubqueryPredicate("n.order_id", "=", "o.id", true) },
            HasDisjunctiveCorrelation: true);

        DecorrelationBatchResult batch = pass.DecorrelateAll(new[] { n1, n2 });
        Assert.Equal(2, batch.Plans.Count);
        Assert.Equal(1, batch.DecorrelatedCount);
        Assert.Equal(1, batch.SkippedCount);
    }

    [Fact]
    public void JoinPredicatePushdown_LeftOuterWithNullRejectingWhere_ConvertsToInner()
    {
        var rule = new JoinPredicatePushdownRule();
        var spec = new JoinNodeSpec(
            PushdownJoinType.LeftOuter,
            new[] { "c.id", "c.region" },
            new[] { "o.customer_id", "o.status" },
            new[] { new PredicateClause("c.id = o.customer_id", new[] { "c.id", "o.customer_id" }) },
            new[]
            {
                new PredicateClause("c.region = 'US'", new[] { "c.region" }),
                new PredicateClause("o.status = 'SHIPPED'", new[] { "o.status" }, IsNullRejecting: true)
            });

        JoinPushdownResult result = rule.Pushdown(spec);

        Assert.True(result.JoinTypeSimplified);
        Assert.Equal(PushdownJoinType.Inner, result.EffectiveJoinType);
        Assert.Single(result.PushedToLeft);
        Assert.Single(result.PushedToRight);
        Assert.Single(result.RemainingOnPredicates);
        Assert.Empty(result.RemainingWherePredicates);
    }

    [Fact]
    public void JoinPredicatePushdown_LeftOuterPreservesNonNullRejectingWhereAndLeftOn()
    {
        var rule = new JoinPredicatePushdownRule();
        var spec = new JoinNodeSpec(
            PushdownJoinType.LeftOuter,
            new[] { "c.id", "c.active" },
            new[] { "o.customer_id", "o.note" },
            new[]
            {
                new PredicateClause("c.id = o.customer_id", new[] { "c.id", "o.customer_id" }),
                new PredicateClause("c.active = true", new[] { "c.active" }),
                new PredicateClause("o.note IS NOT NULL", new[] { "o.note" })
            },
            new[]
            {
                new PredicateClause("o.note IS NULL", new[] { "o.note" }, IsNullRejecting: false)
            });

        JoinPushdownResult result = rule.Pushdown(spec);

        Assert.False(result.JoinTypeSimplified);
        Assert.Equal(PushdownJoinType.LeftOuter, result.EffectiveJoinType);
        Assert.Empty(result.PushedToLeft);
        Assert.Single(result.PushedToRight);
        Assert.Equal(2, result.RemainingOnPredicates.Count);
        Assert.Single(result.RemainingWherePredicates);
    }

    [Fact]
    public void JoinPredicatePushdown_SplitConjunctsAndValidation()
    {
        IReadOnlyList<PredicateClause> clauses = JoinPredicatePushdownRule.SplitConjuncts(
            "a.id = 1 AND b.note IS NULL",
            expr => expr.Contains("a.id", StringComparison.Ordinal) ? new[] { "a.id" } : new[] { "b.note" });

        Assert.Equal(2, clauses.Count);
        Assert.True(clauses[0].IsNullRejecting);
        Assert.False(clauses[1].IsNullRejecting);

        var rule = new JoinPredicatePushdownRule();
        var emptyLeft = new JoinNodeSpec(
            PushdownJoinType.Inner,
            Array.Empty<string>(),
            new[] { "b.id" },
            Array.Empty<PredicateClause>(),
            Array.Empty<PredicateClause>());
        Assert.Throws<ArgumentException>(() => rule.Pushdown(emptyLeft));
    }

    [Fact]
    public void ProjectionColumnPruner_RemovesUnusedScanColumnsThroughJoin()
    {
        var pruner = new ProjectionColumnPruner();
        var leftScan = new PrunableOperator(
            "scan_c",
            LogicalPlanOpKind.Scan,
            new[] { "c.id", "c.name", "c.unused_bio" },
            Array.Empty<string>(),
            Array.Empty<PrunableOperator>());
        var rightScan = new PrunableOperator(
            "scan_o",
            LogicalPlanOpKind.Scan,
            new[] { "o.customer_id", "o.total", "o.unused_raw" },
            Array.Empty<string>(),
            Array.Empty<PrunableOperator>());
        var join = new PrunableOperator(
            "join_co",
            LogicalPlanOpKind.Join,
            new[] { "c.id", "c.name", "c.unused_bio", "o.customer_id", "o.total", "o.unused_raw" },
            new[] { "c.id", "o.customer_id" },
            new[] { leftScan, rightScan });

        PrunedPlanResult result = pruner.Prune(join, new[] { "c.name", "o.total" });
        IReadOnlyList<string> unused = pruner.FindUnusedScanColumns(join, new[] { "c.name", "o.total" });

        Assert.Equal(2, result.Root.OutputColumns.Count);
        Assert.Contains("c.unused_bio", unused);
        Assert.Contains("o.unused_raw", unused);
        Assert.True(result.TotalColumnsEliminated > 0);
        Assert.True(result.EliminationRatio > 0.0);
    }

    [Fact]
    public void ProjectionColumnPruner_RejectsDuplicateColumnsAndInvalidJoin()
    {
        var pruner = new ProjectionColumnPruner();
        var dupScan = new PrunableOperator(
            "s1",
            LogicalPlanOpKind.Scan,
            new[] { "id", "id" },
            Array.Empty<string>(),
            Array.Empty<PrunableOperator>());
        Assert.Throws<ArgumentException>(() => pruner.Prune(dupScan, new[] { "id" }));

        var badJoin = new PrunableOperator(
            "j1",
            LogicalPlanOpKind.Join,
            new[] { "id" },
            Array.Empty<string>(),
            new[] { new PrunableOperator("s2", LogicalPlanOpKind.Scan, new[] { "id" }, Array.Empty<string>(), Array.Empty<PrunableOperator>()) });
        Assert.Throws<InvalidOperationException>(() => pruner.Prune(badJoin, new[] { "id" }));
    }

    [Fact]
    public void LimitPushdownThroughJoin_PushesLeftOnUniqueLeftOuterAndShortCircuitsZero()
    {
        var rule = new LimitPushdownThroughJoin();
        var info = new JoinCardinalityInfo(
            LimitJoinKind.LeftOuter,
            LeftRowEstimate: 1000,
            RightRowEstimate: 500,
            IsLeftKeyUnique: false,
            IsRightKeyUnique: true,
            HasPostJoinFilter: false,
            HasSortOrder: true,
            SortMatchesLeftOnly: true,
            SortMatchesRightOnly: false,
            HasNonNullGuaranteedMatch: false);

        LimitPushdownDecision decision = rule.Evaluate(new LimitSpec(20, 5), info);
        Assert.True(decision.CanPushLeft);
        Assert.False(decision.CanPushRight);
        Assert.Equal(25, decision.LeftPushedLimit);
        Assert.True(decision.KeepRootLimit);
        Assert.Equal("PUSH_LEFT_UNIQUE_OUTER", decision.Strategy);

        LimitPushdownDecision zero = rule.Evaluate(new LimitSpec(0, 0), info);
        Assert.True(zero.CanShortCircuitEmpty);
        Assert.Equal("SHORT_CIRCUIT_ZERO_LIMIT", zero.Strategy);
    }

    [Fact]
    public void LimitPushdownThroughJoin_HandlesCrossAndBlocksPostJoinFilterAndInvalidArgs()
    {
        var rule = new LimitPushdownThroughJoin();
        var crossInfo = new JoinCardinalityInfo(
            LimitJoinKind.Cross,
            LeftRowEstimate: 100,
            RightRowEstimate: 50,
            IsLeftKeyUnique: false,
            IsRightKeyUnique: false,
            HasPostJoinFilter: false,
            HasSortOrder: false,
            SortMatchesLeftOnly: false,
            SortMatchesRightOnly: false,
            HasNonNullGuaranteedMatch: false);

        LimitPushdownDecision cross = rule.Evaluate(new LimitSpec(10, 0), crossInfo);
        Assert.True(cross.CanPushLeft);
        Assert.True(cross.CanPushRight);
        Assert.Equal(10, cross.LeftPushedLimit);
        Assert.Equal(10, cross.RightPushedLimit);

        var filtered = crossInfo with { HasPostJoinFilter = true };
        Assert.False(rule.Evaluate(new LimitSpec(10, 0), filtered).CanPushLeft);

        Assert.Throws<ArgumentOutOfRangeException>(() => rule.Evaluate(new LimitSpec(-1, 0), crossInfo));
        Assert.Throws<ArgumentOutOfRangeException>(() => rule.Evaluate(new LimitSpec(5, 0), crossInfo with { LeftRowEstimate = -2 }));
    }

    [Fact]
    public void RedundantSortEliminator_EliminatesSatisfiedPrefixWithConstantsAndFds()
    {
        var eliminator = new RedundantSortEliminator();
        var inputOrder = new[]
        {
            new SortKeySpec("tenant_id", SortDirection.Ascending),
            new SortKeySpec("order_id", SortDirection.Ascending)
        };
        var requiredOrder = new[]
        {
            new SortKeySpec("tenant_id", SortDirection.Ascending),
            new SortKeySpec("order_id", SortDirection.Ascending),
            new SortKeySpec("order_date", SortDirection.Descending)
        };
        var fds = new[]
        {
            new FunctionalDependency(new[] { "order_id" }, new[] { "order_date" })
        };

        SortEliminationResult result = eliminator.Evaluate(
            inputOrder,
            requiredOrder,
            functionalDependencies: fds);

        Assert.True(result.IsEliminated);
        Assert.Empty(result.MinimizedRequiredKeys);
        Assert.Equal(3, result.EliminatedKeys.Count);
    }

    [Fact]
    public void RedundantSortEliminator_UsesEquivalenceClassesAndRejectsDirectionMismatch()
    {
        var eliminator = new RedundantSortEliminator();
        var inputOrder = new[] { new SortKeySpec("a.id", SortDirection.Ascending) };
        var requiredOrder = new[] { new SortKeySpec("b.id", SortDirection.Ascending) };
        var equivalences = new[] { ("a.id", "b.id") };

        Assert.True(eliminator.Evaluate(inputOrder, requiredOrder, equivalences: equivalences).IsEliminated);

        var reversed = new[] { new SortKeySpec("b.id", SortDirection.Descending) };
        Assert.False(eliminator.Evaluate(inputOrder, reversed, equivalences: equivalences).IsEliminated);

        IReadOnlyList<SortKeySpec> merged = eliminator.MergeConsecutiveSorts(inputOrder, requiredOrder);
        Assert.Equal(requiredOrder, merged);

        Assert.Throws<ArgumentException>(() => eliminator.Evaluate(new[] { new SortKeySpec(" ") }, requiredOrder));
    }
}
