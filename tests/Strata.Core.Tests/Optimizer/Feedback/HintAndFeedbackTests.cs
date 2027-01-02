using System;
using System.Collections.Generic;
using Strata.Core.Optimizer.Feedback;
using Xunit;

namespace Strata.Core.Tests.Optimizer.Feedback;

public sealed class HintAndFeedbackTests
{
    [Fact]
    public void QueryHintOverrideApplier_ResolvesConflictsByPriority()
    {
        var applier = new QueryHintOverrideApplier();
        var hints = new List<OptimizerHint>
        {
            new(OptimizerHintKind.LoopJoin, "join_1", Priority: 1),
            new(OptimizerHintKind.HashJoin, "join_1", Priority: 10),
            new(OptimizerHintKind.MaxDop, null, "4", Priority: 5),
            new(OptimizerHintKind.ForceOrder, null, null, Priority: 1)
        };

        var result = applier.ApplyHints("join_1", hints);

        Assert.Equal("HashJoin", result.Settings.JoinAlgorithm);
        Assert.Equal(4, result.Settings.MaxDop);
        Assert.True(result.Settings.ForceOrder);
        Assert.Single(result.Conflicts);
        Assert.Equal("JOIN_METHOD_CONFLICT", result.Conflicts[0].Code);
        Assert.Single(result.IgnoredHints);
    }

    [Fact]
    public void QueryHintOverrideApplier_StrictModeThrowsOnInvalidOrConflict()
    {
        var applier = new QueryHintOverrideApplier(strictMode: true);
        var invalidHints = new List<OptimizerHint>
        {
            new(OptimizerHintKind.MaxDop, "op1", "-2")
        };

        Assert.Throws<InvalidOperationException>(() => applier.ApplyHints("op1", invalidHints));

        var conflictingHints = new List<OptimizerHint>
        {
            new(OptimizerHintKind.UseIndex, "scan1", "idx_orders_date"),
            new(OptimizerHintKind.IgnoreIndex, "scan1", "idx_orders_date")
        };

        Assert.Throws<InvalidOperationException>(() => applier.ApplyHints("scan1", conflictingHints));
    }

    [Fact]
    public void QueryHintOverrideApplier_MergesDefaultsAndFormatsDiagnostics()
    {
        var applier = new QueryHintOverrideApplier();
        var defaults = new List<OptimizerHint>
        {
            new(OptimizerHintKind.Recompile, null, null),
            new(OptimizerHintKind.MemoryGrantCapMb, null, "256")
        };
        var overrides = new List<OptimizerHint>
        {
            new(OptimizerHintKind.OptimizeForUnknown, null, null),
            new(OptimizerHintKind.MemoryGrantCapMb, null, "512")
        };

        var merged = applier.MergeHintSets(defaults, overrides);
        var result = applier.ApplyHints("root", merged);
        var text = applier.FormatDiagnostics(result);

        Assert.True(result.Settings.OptimizeForUnknown);
        Assert.False(result.Settings.Recompile);
        Assert.Equal(512.0, result.Settings.MemoryGrantCapMb);
        Assert.Contains("Operator: root", text);
        Assert.Contains("Conflicts: 2", text);
    }

    [Fact]
    public void RuntimeRowCountFeedback_AdjustsUnderestimateAndComputesQError()
    {
        var feedback = new RuntimeRowCountFeedback(smoothingAlpha: 0.5, minErrorRatioToAdjust: 1.5, minObservations: 2);
        var now = DateTimeOffset.UtcNow;

        Assert.Equal(10.0, RuntimeRowCountFeedback.ComputeQError(100.0, 1000.0));
        Assert.Equal(10.0, RuntimeRowCountFeedback.ComputeQError(1000.0, 100.0));

        var first = feedback.Observe(new RowCountObservation("p1", "scan1", 100.0, 1000.0, now));
        Assert.Equal(FeedbackAction.KeepEstimate, first.Action);

        var second = feedback.Observe(new RowCountObservation("p1", "scan1", 100.0, 1000.0, now.AddSeconds(5)));
        Assert.Equal(FeedbackAction.AdjustUp, second.Action);
        Assert.True(second.AdjustedEstimate > 500.0);

        var applied = feedback.ApplyEstimate("p1", "scan1", 50.0);
        Assert.True(applied > 250.0);
    }

    [Fact]
    public void RuntimeRowCountFeedback_DisablesOscillatingOperatorAndEvictsStale()
    {
        var feedback = new RuntimeRowCountFeedback(maxDirectionFlips: 2, minObservations: 1);
        var start = DateTimeOffset.UtcNow.AddMinutes(-30);

        feedback.Observe(new RowCountObservation("p1", "op1", 100.0, 1000.0, start));
        feedback.Observe(new RowCountObservation("p1", "op1", 1000.0, 100.0, start.AddSeconds(1)));
        var disabled = feedback.Observe(new RowCountObservation("p1", "op1", 100.0, 1000.0, start.AddSeconds(2)));

        Assert.Equal(FeedbackAction.DisabledDueToOscillation, disabled.Action);
        Assert.Equal(100.0, feedback.ApplyEstimate("p1", "op1", 100.0));

        var evicted = feedback.EvictStale(TimeSpan.FromMinutes(10), DateTimeOffset.UtcNow);
        Assert.Equal(1, evicted);
        Assert.Null(feedback.GetCorrection("p1", "op1"));
    }

    [Fact]
    public void MemoryGrantFeedbackLoop_GrowsOnSpillAndShrinksOnWaste()
    {
        var loop = new MemoryGrantFeedbackLoop(minGrantMb: 8.0, maxGrantMb: 2048.0, wasteUtilizationThreshold: 0.5);
        var now = DateTimeOffset.UtcNow;

        var spillDecision = loop.RecordExecution(new MemoryExecutionSample("q_spill", 64.0, 64.0, 32.0, now));
        Assert.Equal(MemoryGrantState.UnderGranted, spillDecision.State);
        Assert.True(spillDecision.RecommendedGrantMb > 64.0);
        Assert.Equal(spillDecision.RecommendedGrantMb, loop.RecommendGrantMb("q_spill", 64.0));

        var wasteDecision = loop.RecordExecution(new MemoryExecutionSample("q_waste", 500.0, 50.0, 0.0, now));
        Assert.Equal(MemoryGrantState.OverGranted, wasteDecision.State);
        Assert.True(wasteDecision.RecommendedGrantMb < 500.0);
    }

    [Fact]
    public void MemoryGrantFeedbackLoop_DisablesOnOscillation()
    {
        var loop = new MemoryGrantFeedbackLoop(maxOscillations: 2);
        var now = DateTimeOffset.UtcNow;

        loop.RecordExecution(new MemoryExecutionSample("q_osc", 100.0, 100.0, 40.0, now));
        loop.RecordExecution(new MemoryExecutionSample("q_osc", 200.0, 20.0, 0.0, now.AddSeconds(1)));
        var third = loop.RecordExecution(new MemoryExecutionSample("q_osc", 100.0, 100.0, 35.0, now.AddSeconds(2)));

        Assert.True(third.FeedbackDisabled);
        Assert.Equal(MemoryGrantState.DisabledOscillating, third.State);
        Assert.True(loop.Reset("q_osc"));
    }

    [Fact]
    public void JoinMethodForcePolicy_HandlesHintOverridesAndFallbacks()
    {
        var policy = new JoinMethodForcePolicy();

        var nonEquiContext = new JoinOperatorContext(
            "j1", 500, 500, 64, 64,
            IsEquiJoin: false, LeftSortedOnKey: false, RightSortedOnKey: false,
            HasInnerIndex: false, MemoryBudgetMb: 64, HintOverride: PhysicalJoinMethod.HashJoin);

        var nonEquiDecision = policy.Evaluate(nonEquiContext);
        Assert.Equal(PhysicalJoinMethod.NestedLoops, nonEquiDecision.SelectedMethod);
        Assert.Equal(PhysicalJoinMethod.HashJoin, nonEquiDecision.RejectedHint);
        Assert.True(nonEquiDecision.FellBackToSafeMethod);

        var sortedContext = new JoinOperatorContext(
            "j2", 50_000, 50_000, 64, 64,
            IsEquiJoin: true, LeftSortedOnKey: true, RightSortedOnKey: true,
            HasInnerIndex: false, MemoryBudgetMb: 128);

        var sortedDecision = policy.Evaluate(sortedContext);
        Assert.Equal(PhysicalJoinMethod.MergeJoin, sortedDecision.SelectedMethod);
        Assert.False(sortedDecision.FellBackToSafeMethod);
    }

    [Fact]
    public void JoinMethodForcePolicy_RespectsNoOverridePolicyAndMemoryBudget()
    {
        var policy = new JoinMethodForcePolicy(new[]
        {
            new JoinPolicyRule("StrictPolicy", AllowHintOverride: false, MaxMemoryMbForHashJoin: 1.0, Priority: 10)
        });

        var bigHashContext = new JoinOperatorContext(
            "j3", 100_000, 100_000, 128, 128,
            IsEquiJoin: true, LeftSortedOnKey: false, RightSortedOnKey: false,
            HasInnerIndex: false, MemoryBudgetMb: 2.0, HintOverride: PhysicalJoinMethod.HashJoin);

        var decision = policy.Evaluate(bigHashContext);
        Assert.Equal(PhysicalJoinMethod.MergeJoin, decision.SelectedMethod);
        Assert.False(decision.UsedHintOverride);
        Assert.True(decision.FellBackToSafeMethod);
        Assert.False(policy.IsMethodFeasible(PhysicalJoinMethod.HashJoin, bigHashContext, out _));
    }

    [Fact]
    public void ParameterSensitivityAdvisor_DetectsBimodalSkewAndRecommendsDispatch()
    {
        var advisor = new ParameterSensitivityAdvisor(minSamplesForAdvice: 4);
        var now = DateTimeOffset.UtcNow;

        for (var i = 0; i < 3; i++)
        {
            advisor.Record(new ParameterExecutionRecord("q_orders", "@tenant_id", 0.001, 2.0, 20.0, "plan_seek", now));
            advisor.Record(new ParameterExecutionRecord("q_orders", "@tenant_id", 0.50, 120.0, 15_000.0, "plan_scan", now));
        }

        var report = advisor.Analyze("q_orders", "@tenant_id");
        Assert.Equal(SensitivitySeverity.Critical, report.Severity);
        Assert.Equal(SensitivityRecommendation.EnablePlanVariantDispatch, report.Recommendation);
        Assert.Equal(2, report.DistinctPlans);
        Assert.Equal(2, report.Buckets.Count);
    }

    [Fact]
    public void ParameterSensitivityAdvisor_KeepsSinglePlanWhenStable()
    {
        var advisor = new ParameterSensitivityAdvisor(minSamplesForAdvice: 4);
        var now = DateTimeOffset.UtcNow;

        for (var i = 0; i < 6; i++)
        {
            advisor.Record(new ParameterExecutionRecord("q_stable", "@status", 0.02 + (i * 0.001), 10.0, 100.0, "plan_a", now));
        }

        var report = advisor.Analyze("q_stable", "@status");
        Assert.Equal(SensitivitySeverity.Low, report.Severity);
        Assert.Equal(SensitivityRecommendation.KeepSinglePlan, report.Recommendation);
        Assert.Single(advisor.AnalyzeAll());
        Assert.True(advisor.Clear("q_stable"));
    }
}
