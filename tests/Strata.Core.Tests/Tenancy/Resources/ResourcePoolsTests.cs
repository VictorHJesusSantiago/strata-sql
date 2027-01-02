using System;
using System.Collections.Generic;
using Strata.Core.Tenancy.Resources;
using Xunit;

namespace Strata.Core.Tests.Tenancy.Resources;

public sealed class ResourcePoolsTests
{
    [Fact]
    public void CpuShareScheduler_SchedulesHigherShareTenantMoreFrequently()
    {
        var scheduler = new CpuShareScheduler(quantumMs: 10.0);
        scheduler.RegisterTenant("gold", shares: 4);
        scheduler.RegisterTenant("bronze", shares: 1);

        scheduler.Enqueue("bronze", "b1", 10.0);
        scheduler.Enqueue("bronze", "b2", 10.0);
        scheduler.Enqueue("gold", "g1", 10.0);
        scheduler.Enqueue("gold", "g2", 10.0);
        scheduler.Enqueue("gold", "g3", 10.0);

        var order = new List<string>();
        while (scheduler.DequeueNext() is { } decision)
        {
            order.Add(decision.TaskId);
        }

        Assert.Equal(new[] { "g1", "g2", "g3", "b1", "b2" }, order);
        Assert.Equal(30, scheduler.GetSnapshot("gold").TotalConsumedMs);
        Assert.Equal(20, scheduler.GetSnapshot("bronze").TotalConsumedMs);
    }

    [Fact]
    public void CpuShareScheduler_ComputesEffectiveSharesWithMinMaxBounds()
    {
        var scheduler = new CpuShareScheduler();
        scheduler.RegisterTenant("capped", shares: 90, minFraction: 0.0, maxFraction: 0.5);
        scheduler.RegisterTenant("floor", shares: 1, minFraction: 0.25, maxFraction: 1.0);
        scheduler.RegisterTenant("flex", shares: 9, minFraction: 0.0, maxFraction: 1.0);

        IReadOnlyDictionary<string, double> effective = scheduler.ComputeEffectiveShares();

        Assert.Equal(0.5, effective["capped"], precision: 6);
        Assert.Equal(0.25, effective["floor"], precision: 6);
        Assert.Equal(0.25, effective["flex"], precision: 6);
    }

    [Fact]
    public void CpuShareScheduler_EnforcesPendingLimitAndValidation()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new CpuShareScheduler(quantumMs: 0.0));
        var scheduler = new CpuShareScheduler(quantumMs: 5.0, maxPendingPerTenant: 1);
        Assert.Throws<ArgumentOutOfRangeException>(() => scheduler.RegisterTenant("t1", shares: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => scheduler.RegisterTenant("t1", shares: 1, minFraction: 0.8, maxFraction: 0.2));

        scheduler.RegisterTenant("t1", shares: 2);
        scheduler.Enqueue("t1", "task-1", 12.0);
        Assert.Throws<InvalidOperationException>(() => scheduler.Enqueue("t1", "task-2", 4.0));

        CpuScheduleDecision? first = scheduler.DequeueNext(5.0);
        Assert.NotNull(first);
        Assert.Equal(5.0, first.GrantedMs);
        Assert.Equal(1, scheduler.PendingCount);
    }

    [Fact]
    public void IoBandwidthShaper_RefillsAndRejectsAtomically()
    {
        long now = 1000;
        var shaper = new IoBandwidthShaper(globalBytesPerSecond: 1000, globalBurstBytes: 1000, () => now);
        shaper.ConfigureTenant(new IoBucketConfig("t1", BytesPerSecond: 500, BurstBytes: 600, IopsPerSecond: 10, BurstIops: 2));

        IoPermitResult p1 = shaper.TryAcquire("t1", bytes: 400, operations: 1);
        Assert.True(p1.Granted);

        IoPermitResult p2 = shaper.TryAcquire("t1", bytes: 300, operations: 1);
        Assert.False(p2.Granted);
        Assert.Equal("tenant_bandwidth_exhausted", p2.Reason);
        Assert.Equal(200, p2.RetryAfterMs);

        IoTenantStats statsBefore = shaper.GetStats("t1");
        Assert.Equal(200.0, statsBefore.AvailableBytes, precision: 2);
        Assert.Equal(1.0, statsBefore.AvailableIops, precision: 2);

        now += 400;
        IoPermitResult p3 = shaper.TryAcquire("t1", bytes: 300, operations: 1);
        Assert.True(p3.Granted);
        Assert.Equal(700, shaper.GetStats("t1").TotalGrantedBytes);
    }

    [Fact]
    public void IoBandwidthShaper_RespectsGlobalCapAcrossTenants()
    {
        long now = 0;
        var shaper = new IoBandwidthShaper(globalBytesPerSecond: 500, globalBurstBytes: 500, () => now);
        shaper.ConfigureTenant(new IoBucketConfig("a", BytesPerSecond: 1000, BurstBytes: 1000, IopsPerSecond: 100, BurstIops: 100));
        shaper.ConfigureTenant(new IoBucketConfig("b", BytesPerSecond: 1000, BurstBytes: 1000, IopsPerSecond: 100, BurstIops: 100));

        Assert.True(shaper.TryAcquire("a", 450).Granted);
        IoPermitResult denied = shaper.TryAcquire("b", 100);
        Assert.False(denied.Granted);
        Assert.Equal("global_bandwidth_exhausted", denied.Reason);

        now += 100;
        Assert.True(shaper.TryAcquire("b", 100).Granted);
    }

    [Fact]
    public void TempDiskQuotaGuard_ManagesLeaseLifecycleAndSoftHardLimits()
    {
        var guard = new TempDiskQuotaGuard(globalLimitBytes: 1000);
        guard.SetQuota(new TempDiskQuota("t1", SoftLimitBytes: 300, HardLimitBytes: 500, MaxActiveFiles: 2));

        TempFileLease lease1 = guard.Reserve("t1", 250, "hash_join");
        Assert.False(lease1.IsSoftLimitExceeded);

        TempFileLease expanded = guard.Expand(lease1.LeaseId, 150);
        Assert.True(expanded.IsSoftLimitExceeded);
        Assert.Equal(400, expanded.ReservedBytes);

        Assert.Throws<TempDiskQuotaExceededException>(() => guard.Reserve("t1", 200));
        Assert.False(guard.TryReserve("t1", 200, out TempFileLease? failed));
        Assert.Null(failed);

        TempFileLease shrunk = guard.Shrink(lease1.LeaseId, 150);
        Assert.False(shrunk.IsSoftLimitExceeded);
        Assert.Equal(400, guard.GetSnapshot("t1").PeakReservedBytes);

        Assert.Throws<InvalidOperationException>(() => guard.RemoveQuota("t1"));
        Assert.True(guard.Release(lease1.LeaseId));
        Assert.Equal(1000, guard.GlobalAvailableBytes);
        Assert.True(guard.RemoveQuota("t1"));
    }

    [Fact]
    public void ConnectionPoolGovernor_GuaranteesMinimumAndBorrowsSpareCapacity()
    {
        long now = 100;
        var governor = new ConnectionPoolGovernor(globalMaxConnections: 4, () => now);
        governor.RegisterPolicy(new ConnectionPoolPolicy("t1", GuaranteedSlots: 2, MaxSlots: 4, MaxQueuedRequests: 2, Priority: 1));
        governor.RegisterPolicy(new ConnectionPoolPolicy("t2", GuaranteedSlots: 2, MaxSlots: 3, MaxQueuedRequests: 2, Priority: 5));

        Assert.True(governor.TryAcquire("t1", out ConnectionLease? l1));
        Assert.True(governor.TryAcquire("t1", out ConnectionLease? l2));
        Assert.False(l1!.IsBorrowed);
        Assert.False(l2!.IsBorrowed);

        Assert.False(governor.TryAcquire("t1", out _));
        Assert.True(governor.EnqueueWaiter("t1", "req-1"));

        Assert.True(governor.TryAcquire("t2", out ConnectionLease? t2Lease));
        Assert.Equal(1, governor.GlobalAvailableConnections);

        ConnectionLease? promoted = governor.Release(t2Lease!.LeaseId);
        Assert.Null(promoted);

        now += 5000;
        int evicted = governor.EvictIdle(idleTimeoutMs: 4000);
        Assert.Equal(2, evicted);
        Assert.Equal(2, governor.GetSnapshot("t1").TotalTimedOut);
        Assert.Equal(0, governor.GlobalActiveConnections);
    }

    [Fact]
    public void ConnectionPoolGovernor_PromotesHigherPriorityWaiterOnRelease()
    {
        var governor = new ConnectionPoolGovernor(globalMaxConnections: 1);
        governor.RegisterPolicy(new ConnectionPoolPolicy("low", GuaranteedSlots: 0, MaxSlots: 1, MaxQueuedRequests: 2, Priority: 1));
        governor.RegisterPolicy(new ConnectionPoolPolicy("high", GuaranteedSlots: 0, MaxSlots: 1, MaxQueuedRequests: 2, Priority: 10));

        Assert.True(governor.TryAcquire("low", out ConnectionLease? active));
        Assert.True(governor.EnqueueWaiter("low", "low-req"));
        Assert.True(governor.EnqueueWaiter("high", "high-req"));

        ConnectionLease? promoted = governor.Release(active!.LeaseId);
        Assert.NotNull(promoted);
        Assert.Equal("high", promoted.TenantId);
        Assert.True(promoted.IsBorrowed);
    }

    [Fact]
    public void WorkloadClassifierEngine_MatchesSqlCommentsWindowsAndSpecificity()
    {
        var engine = new WorkloadClassifierEngine(defaultPool: "general", defaultPriority: 3);
        engine.AddRule(new WorkloadClassifierRule(
            ruleId: "tenant-broad",
            targetPool: "analytics",
            priority: 4,
            precedence: 10,
            tenantPattern: "acme-",
            tenantOperator: WorkloadMatchOperator.StartsWith));

        engine.AddRule(new WorkloadClassifierRule(
            ruleId: "night-batch-specific",
            targetPool: "batch",
            priority: 1,
            precedence: 10,
            tenantPattern: "acme-",
            tenantOperator: WorkloadMatchOperator.StartsWith,
            requiredRoles: ["etl_runner"],
            sqlPrefix: "SELECT",
            minEstimatedCost: 500,
            windowStart: TimeSpan.FromHours(22),
            windowEnd: TimeSpan.FromHours(6),
            requiredTagKey: "job",
            requiredTagValue: "nightly"));

        var req = new WorkloadRequest(
            TenantId: "acme-corp",
            UserRole: "etl_runner",
            SqlText: "  -- nightly export\n  /* hint */ select * from ledger",
            EstimatedCost: 850,
            EstimatedRows: 100000,
            TimeOfDay: TimeSpan.FromHours(2),
            Tags: new Dictionary<string, string> { ["job"] = "nightly" });

        ClassificationResult matched = engine.Classify(req);
        Assert.False(matched.UsedDefaultFallback);
        Assert.Equal("night-batch-specific", matched.MatchedRuleId);
        Assert.Equal("batch", matched.PoolName);

        Assert.True(engine.SetRuleEnabled("night-batch-specific", false));
        Assert.Equal("tenant-broad", engine.Classify(req).MatchedRuleId);

        var other = req with { TenantId = "other-co" };
        ClassificationResult fallback = engine.Classify(other);
        Assert.True(fallback.UsedDefaultFallback);
        Assert.Equal("general", fallback.PoolName);
    }
}
