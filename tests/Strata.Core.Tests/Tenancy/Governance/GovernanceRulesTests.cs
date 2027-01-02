using System;
using System.Collections.Generic;
using Strata.Core.Tenancy.Governance;
using Xunit;

namespace Strata.Core.Tests.Tenancy.Governance;

public sealed class GovernanceRulesTests
{
    [Fact]
    public void MaxScanRowLimiter_EvaluatesPlanThresholdsAndExactKeyOverride()
    {
        var limiter = new MaxScanRowLimiter(new ScanLimitPolicy(GlobalMaxRows: 1_000, WarningThresholdRatio: 0.8));
        limiter.SetTenantLimit("tenant-a", 500);

        ScanEvaluationResult allowed = limiter.EvaluatePlan("tenant-a", [
            new TableScanRequest("orders", 300),
            new TableScanRequest("users", 1, IsExactKeyLookup: true)
        ]);
        Assert.Equal(ScanLimitAction.Allow, allowed.Action);
        Assert.Equal(300, allowed.TotalEstimatedRows);
        Assert.Equal(200, allowed.RemainingRows);

        ScanEvaluationResult warned = limiter.EvaluatePlan("tenant-a", [new TableScanRequest("orders", 420)]);
        Assert.Equal(ScanLimitAction.Warn, warned.Action);

        ScanEvaluationResult rejected = limiter.EvaluatePlan("tenant-a", [new TableScanRequest("orders", 600)]);
        Assert.Equal(ScanLimitAction.Reject, rejected.Action);
        Assert.Contains("orders", rejected.ViolatingTables);

        Assert.Equal(1_000, limiter.GetEffectiveLimit("tenant-b"));
        Assert.True(limiter.RemoveTenantLimit("tenant-a"));
        Assert.Equal(1_000, limiter.GetEffectiveLimit("tenant-a"));
    }

    [Fact]
    public void MaxScanRowLimiter_TracksRuntimeQueriesAndValidatesErrors()
    {
        var limiter = new MaxScanRowLimiter(new ScanLimitPolicy(GlobalMaxRows: 100, WarningThresholdRatio: 0.5));
        limiter.BeginQuery("t1", "q1", customLimitOverride: 80);

        Assert.Equal(1, limiter.GetTenantActiveQueryCount("t1"));
        Assert.Equal(ScanLimitAction.Allow, limiter.RecordRowsScanned("t1", "q1", 30).Action);
        Assert.Equal(ScanLimitAction.Warn, limiter.RecordRowsScanned("t1", "q1", 20).Action);
        Assert.Equal(50, limiter.GetQueryConsumedRows("t1", "q1"));
        Assert.Equal(ScanLimitAction.Reject, limiter.RecordRowsScanned("t1", "q1", 40).Action);

        Assert.Throws<InvalidOperationException>(() => limiter.BeginQuery("t1", "q1"));
        Assert.True(limiter.CompleteQuery("t1", "q1"));
        Assert.Equal(0, limiter.GetTenantActiveQueryCount("t1"));
        Assert.Throws<InvalidOperationException>(() => limiter.RecordRowsScanned("t1", "q1", 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MaxScanRowLimiter(new ScanLimitPolicy(0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MaxScanRowLimiter(new ScanLimitPolicy(100, 1.0)));
    }

    [Fact]
    public void CartesianJoinBlocker_BlocksCrossAndDisconnectedJoinsButAllowsWhitelistedAndDimensions()
    {
        var blocker = new CartesianJoinBlocker(new CartesianPolicy(
            BlockExplicitCrossJoin: true,
            BlockPredicateLessJoin: true,
            MaxAllowedProductRows: 10_000,
            AllowSingleRowDimensionCross: true));

        CartesianCheckResult blocked = blocker.Evaluate(
            ["orders", "customers"],
            [new JoinNode("orders", "customers", JoinType.Cross, false, [], 5_000, 200)]);
        Assert.False(blocked.IsAllowed);
        Assert.Single(blocked.Violations);

        CartesianCheckResult dimAllowed = blocker.Evaluate(
            ["orders", "settings"],
            [new JoinNode("orders", "settings", JoinType.Cross, false, [], 50_000, 1)]);
        Assert.True(dimAllowed.IsAllowed);

        blocker.AllowTablePair("regions", "calendars");
        Assert.True(blocker.IsTablePairAllowed("calendars", "regions"));
        CartesianCheckResult whitelisted = blocker.Evaluate(
            ["regions", "calendars"],
            [new JoinNode("regions", "calendars", JoinType.Cross, false, [], 10, 365)]);
        Assert.True(whitelisted.IsAllowed);

        CartesianCheckResult disconnected = blocker.Evaluate(["a", "b", "c"], [
            new JoinNode("a", "b", JoinType.Inner, true, ["id"], 100, 100)
        ]);
        Assert.False(disconnected.IsAllowed);
        Assert.Equal(2, disconnected.ConnectedComponents);
        Assert.Contains("c", disconnected.DisconnectedTables);
        Assert.Equal(long.MaxValue, CartesianJoinBlocker.EstimateProductRows(long.MaxValue, 2));
    }

    [Fact]
    public void UnindexedFilterGuard_ChecksLeadingColumnsSargabilityAndExemptions()
    {
        var guard = new UnindexedFilterGuard(new FilterGuardPolicy(
            MinRowsToRequireIndex: 1_000,
            BlockNonSargableOnLargeTables: true,
            RequireLeadingCompositeColumn: true,
            ExemptTables: ["audit_small"]));

        var idx = new TableIndexDefinition("ix_orders_tenant_created", "orders", ["tenant_id", "created_at"]);
        guard.RegisterIndex(idx);
        guard.RegisterTableRowCount("orders", 50_000);
        guard.RegisterTableRowCount("lookup", 50);

        Assert.Equal(2, UnindexedFilterGuard.CountCompositePrefixCoverage(idx, ["tenant_id", "created_at"]));
        Assert.Equal(0, UnindexedFilterGuard.CountCompositePrefixCoverage(idx, ["created_at"]));
        Assert.False(UnindexedFilterGuard.IsSargable(FilterOperator.LikeContains));

        FilterGuardResult result = guard.Evaluate([
            new FilterPredicate("orders", "tenant_id", FilterOperator.Equals),
            new FilterPredicate("orders", "created_at", FilterOperator.Range),
            new FilterPredicate("orders", "tenant_id", FilterOperator.LikeContains),
            new FilterPredicate("lookup", "code", FilterOperator.Equals),
            new FilterPredicate("audit_small", "payload", FilterOperator.FunctionWrap)
        ]);

        Assert.False(result.IsAllowed);
        Assert.Equal(3, result.CoveredPredicateCount);
        Assert.Equal(2, result.UncoveredPredicateCount);
        Assert.Equal(2, result.Findings.Count);
        Assert.Single(guard.GetIndexesForTable("orders"));
    }

    [Fact]
    public void QueryComplexityBudget_ScoresAcquiresExpiresAndRefunds()
    {
        DateTimeOffset now = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        var budget = new QueryComplexityBudget(
            new ComplexityWeights(),
            maxSingleQueryScore: 100.0,
            defaultTenantWindowBudget: 60.0,
            windowDuration: TimeSpan.FromMinutes(1),
            clock: () => now);

        var moderate = new QueryShape(JoinCount: 2, SubqueryDepth: 1, AggregationCount: 1, EstimatedScanRows: 20_000);
        ComplexityScore score = budget.CalculateScore(moderate);
        Assert.Equal(29.0, score.TotalScore);
        Assert.False(score.ExceedsSingleQueryLimit);

        Assert.True(budget.TryAcquireBudget("t1", moderate, out _, out string? err1));
        Assert.Null(err1);
        Assert.True(budget.TryAcquireBudget("t1", moderate, out _, out _));
        Assert.False(budget.TryAcquireBudget("t1", moderate, out ComplexityScore rejected, out string? err2));
        Assert.True(rejected.ExceedsTenantWindowBudget);
        Assert.NotNull(err2);

        Assert.True(budget.RefundLatestQuery("t1"));
        Assert.Equal(31.0, budget.GetTenantBudgetState("t1").RemainingBudget);

        now = now.AddMinutes(2);
        Assert.Equal(60.0, budget.GetTenantBudgetState("t1").RemainingBudget);

        var huge = new QueryShape(JoinCount: 10, ContainsRecursiveCte: true);
        Assert.False(budget.TryAcquireBudget("t1", huge, out ComplexityScore tooBig, out _));
        Assert.True(tooBig.ExceedsSingleQueryLimit);
    }

    [Fact]
    public void SafeModeReadOnlySwitch_EnforcesGlobalTenantBypassAndAuditLog()
    {
        DateTimeOffset now = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        var sw = new SafeModeReadOnlySwitch(bypassRoles: ["maintenance"], clock: () => now);

        Assert.True(sw.Evaluate("t1", SqlCommandKind.Insert).IsAllowed);
        sw.EnableTenantSafeMode("t1", "ops", "migration");

        Assert.True(sw.Evaluate("t1", SqlCommandKind.Select).IsAllowed);
        Assert.False(sw.Evaluate("t1", SqlCommandKind.Delete).IsAllowed);
        Assert.True(sw.Evaluate("t2", SqlCommandKind.Delete).IsAllowed);

        SafeModeDecision bypassed = sw.Evaluate("t1", SqlCommandKind.Alter, ["maintenance"]);
        Assert.True(bypassed.IsAllowed);
        Assert.True(bypassed.BypassedByRole);
        Assert.Equal(SafeModeScope.Tenant, bypassed.BlockingScope);

        sw.EnableGlobalSafeMode("sre", "incident-42");
        Assert.False(sw.Evaluate("t2", SqlCommandKind.Drop).IsAllowed);
        Assert.Equal(SafeModeScope.Global, sw.Evaluate("t1", SqlCommandKind.Update).BlockingScope);
        Assert.True(sw.GetStatus("t2").EffectiveReadOnly);

        sw.DisableGlobalSafeMode("sre", "resolved");
        Assert.True(sw.Evaluate("t2", SqlCommandKind.Update).IsAllowed);
        Assert.False(sw.Evaluate("t1", SqlCommandKind.Update).IsAllowed);

        sw.DisableTenantSafeMode("t1", "ops", "done");
        Assert.False(sw.GetStatus("t1").EffectiveReadOnly);
        Assert.Equal(4, sw.GetAuditLog("t1").Count);
        Assert.Throws<ArgumentOutOfRangeException>(() => sw.GetAuditLog(maxEntries: 0));
    }
}
