using System;
using System.Collections.Generic;
using Strata.Core.Optimizer.Cascades;
using Xunit;

namespace Strata.Core.Tests.Optimizer.Cascades;

public sealed class CascadesMemoTests
{
    [Fact]
    public void MemoContainer_DeduplicatesIdenticalExpressions_AndMergesGroups()
    {
        var memo = new PlanMemoGroupContainer();
        var g0 = memo.CreateGroup(100);
        var g1 = memo.CreateGroup(200);
        var gJoinA = memo.CreateGroup(50);
        var gJoinB = memo.CreateGroup(80);

        var e1 = memo.InsertExpression(gJoinA, "InnerJoin", "a.id=b.id", new[] { g0, g1 });
        var e2 = memo.InsertExpression(gJoinA, "InnerJoin", "a.id=b.id", new[] { g0, g1 });
        Assert.Equal(e1.ExpressionId, e2.ExpressionId);

        memo.InsertExpression(gJoinB, "InnerJoin", "a.id=b.id", new[] { g0, g1 });
        var physical = memo.InsertExpression(gJoinA, "HashJoin", "a.id=b.id", new[] { g0, g1 }, isPhysical: true);
        memo.RecordWinner(gJoinA, "any", physical.ExpressionId, 12.5, 50);

        var merged = memo.MergeGroups(gJoinA, gJoinB);
        Assert.Equal(gJoinB, merged);
        Assert.Equal(gJoinB, memo.ResolveCanonicalGroupId(gJoinA));
        Assert.True(memo.TryGetWinner(gJoinA, "any", out var winner));
        Assert.NotNull(winner);
        Assert.Equal(12.5, winner!.TotalCost);

        var stats = memo.ComputeMemoStats();
        Assert.Equal(3, stats.ActiveGroupCount);
        Assert.Equal(1, stats.MergedGroupCount);
        Assert.True(stats.DeduplicatedInsertCount >= 2);
        Assert.False(memo.ContainsCycle());
    }

    [Fact]
    public void MemoContainer_DetectsCycles_AndRejectsInvalidOperations()
    {
        var memo = new PlanMemoGroupContainer();
        var g0 = memo.CreateGroup(10);
        var g1 = memo.CreateGroup(10);
        memo.InsertExpression(g0, "Filter", "x>1", new[] { g1 });
        memo.InsertExpression(g1, "Filter", "y>2", new[] { g0 });

        Assert.True(memo.ContainsCycle());
        Assert.Throws<KeyNotFoundException>(() => memo.ResolveCanonicalGroupId(99));
        Assert.Throws<ArgumentException>(() => memo.InsertExpression(g0, " ", "sig"));
        Assert.Throws<ArgumentOutOfRangeException>(() => memo.CreateGroup(-5));
    }

    [Fact]
    public void PropertyEnforcer_InjectsMinimalEnforcers_AndPicksCheapestPlan()
    {
        var enforcer = new PhysicalPropertyEnforcer();
        var required = new PhysicalPropertySpec(
            SortOrder: new[] { new SortColumnSpec("order_date", Descending: true) },
            Distribution: DistributionKind.HashPartitioned,
            PartitionKeys: new[] { "customer_id" },
            RequireUnique: true);

        var alreadyCompliant = new CandidatePhysicalPlan(
            "index-plan",
            BaseCost: 40.0,
            EstimatedRows: 1000,
            TupleWidthBytes: 64,
            DeliveredProperties: required);

        var unsortedPlan = new CandidatePhysicalPlan(
            "seq-plan",
            BaseCost: 15.0,
            EstimatedRows: 1000,
            TupleWidthBytes: 64,
            DeliveredProperties: PhysicalPropertySpec.Empty);

        var result = enforcer.Enforce(PhysicalPropertySpec.Empty, required, 1000, 64);
        Assert.False(result.AlreadySatisfied);
        Assert.Equal(3, result.Enforcers.Count);
        Assert.True(enforcer.Satisfies(result.ResultingProperties, required));

        var best = enforcer.SelectCheapestCompliantPlan(new[] { alreadyCompliant, unsortedPlan }, required);
        Assert.Equal("index-plan", best.Plan.PlanId);
        Assert.True(best.Enforcement.AlreadySatisfied);
    }

    [Fact]
    public void PropertyEnforcer_HandlesInvalidInputs()
    {
        var enforcer = new PhysicalPropertyEnforcer();
        Assert.Throws<ArgumentOutOfRangeException>(() => enforcer.Enforce(PhysicalPropertySpec.Empty, PhysicalPropertySpec.Empty, -1, 16));
        Assert.Throws<ArgumentOutOfRangeException>(() => enforcer.Enforce(PhysicalPropertySpec.Empty, PhysicalPropertySpec.Empty, 10, 0));
        Assert.Throws<ArgumentException>(() => enforcer.SelectCheapestCompliantPlan(Array.Empty<CandidatePhysicalPlan>(), PhysicalPropertySpec.Empty));
    }

    [Fact]
    public void SortOrderTracker_PropagatesEquivalenceAwareOrders_AndPrunesSubsumed()
    {
        var tracker = new RequiredSortOrderTracker();
        tracker.RegisterEquivalence("orders.customer_id", "customers.id");
        Assert.True(tracker.AreEquivalent("orders.customer_id", "customers.id"));

        var reqLong = new SortOrderRequirement(new[]
        {
            new OrderColumn("orders.customer_id", SortDirection.Ascending),
            new OrderColumn("orders.created_at", SortDirection.Descending)
        });
        var reqShort = new SortOrderRequirement(new[]
        {
            new OrderColumn("customers.id", SortDirection.Ascending)
        });

        tracker.TrackRequirement(1, reqLong, OrderSourceKind.OrderBy, priority: 20);
        tracker.TrackRequirement(1, reqShort, OrderSourceKind.MergeJoin, priority: 15);

        Assert.True(tracker.IsPrefixSatisfied(reqLong, reqShort));
        var pruned = tracker.PruneSubsumedOrders(1);
        Assert.Equal(1, pruned);

        var childCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "customers.id", "orders.created_at" };
        var propagated = tracker.PropagateToChild(1, 2, childCols);
        Assert.Equal(1, propagated);
        Assert.Single(tracker.GetInterestingOrders(2));
    }

    [Fact]
    public void AdaptiveFeedback_AdjustsEstimates_AndRecommendsActions()
    {
        var feedback = new AdaptiveExecutionFeedback(maxEntries: 2, emaAlpha: 0.5);
        var rec1 = feedback.RecordSample(new ExecutionFeedbackSample("join-1", 10, 200, 120.0, 512, 1024));
        Assert.Equal(AdaptiveAction.SwitchToHashJoin, rec1.Action);
        Assert.Equal(20.0, AdaptiveExecutionFeedback.ComputeQError(10, 200));

        var recMem = feedback.RecordSample(new ExecutionFeedbackSample("hash-agg", 100, 110, 50.0, 2048, 1024));
        Assert.Equal(AdaptiveAction.IncreaseMemoryGrant, recMem.Action);

        var adjusted = feedback.AdjustEstimate("join-1", 10.0);
        Assert.True(adjusted > 10.0);

        feedback.RecordSample(new ExecutionFeedbackSample("scan-3", 50, 50, 5.0, 128, 512));
        Assert.Equal(2, feedback.TrackedOperatorCount);
        Assert.False(feedback.TryGetState("join-1", out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => AdaptiveExecutionFeedback.ComputeQError(-1, 5));
    }

    [Fact]
    public void PlanPinRegistry_EnforcesPins_DetectsRegression_AndHandlesExpirationAndSchemaMismatch()
    {
        var registry = new PlanStabilityPinRegistry(regressionThresholdRatio: 0.25);
        var now = new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);

        registry.PinPlan("q-sales", "plan-v1", 100.0, schemaVersion: 3, "Avoid regression", "dba", now, now.AddHours(2));
        var eval = registry.EvaluateCandidate("q-sales", "plan-v2", 160.0, currentSchemaVersion: 3, now.AddMinutes(10));
        Assert.True(eval.UsePinnedPlan);
        Assert.True(eval.CostRegressionDetected);
        Assert.Equal("plan-v1", eval.SelectedPlanHandle);

        Assert.True(registry.SetEnabled("q-sales", false, now.AddMinutes(15)));
        var disabledEval = registry.EvaluateCandidate("q-sales", "plan-v2", 160.0, currentSchemaVersion: 3, now.AddMinutes(16));
        Assert.False(disabledEval.UsePinnedPlan);

        Assert.True(registry.SetEnabled("q-sales", true, now.AddMinutes(20)));
        Assert.False(registry.TryGetActivePin("q-sales", currentSchemaVersion: 4, now.AddMinutes(21), out _));
        Assert.Single(registry.ListPins(PinStatus.InvalidatedSchemaMismatch));

        Assert.Throws<ArgumentException>(() => registry.PinPlan("q-exp", "p1", 10, 1, "bad", "dba", now, now.AddMinutes(-1)));
    }
}
