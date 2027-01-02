using System;
using System.Collections.Generic;
using Strata.Core.Runtime.Memory;
using Xunit;

namespace Strata.Core.Tests.Runtime.Memory;

public sealed class MemoryArenasTests
{
    [Fact]
    public void QueryMemoryArena_AllocatesWithAlignmentAndCopy()
    {
        using QueryMemoryArena arena = new("q-align", initialBlockSize: 128, maxBlockSize: 512, hardLimitBytes: 4096);
        ArenaSlice first = arena.Allocate(5, alignment: 1);
        ArenaSlice second = arena.Allocate(16, alignment: 8);
        ArenaSlice copied = arena.AllocateCopy(new byte[] { 10, 20, 30, 40 });

        Assert.Equal(5, first.Length);
        Assert.Equal(0, second.Offset % 8);
        Assert.Equal(new byte[] { 10, 20, 30, 40 }, copied.AsSpan().ToArray());
        Assert.Equal(3, arena.AllocationCount);
        Assert.True(arena.PeakUsedBytes >= arena.UsedBytes);
    }

    [Fact]
    public void QueryMemoryArena_CheckpointRollbackAndResetInvalidateStale()
    {
        using QueryMemoryArena arena = new("q-ckpt", initialBlockSize: 64, maxBlockSize: 256, hardLimitBytes: 4096);
        arena.Allocate(32);
        ArenaCheckpoint cp = arena.SaveCheckpoint();
        arena.Allocate(128);
        arena.Allocate(300);

        Assert.True(arena.BlockCount >= 2);
        Assert.Equal(1, arena.LargeBlockCount);

        arena.Rollback(cp);
        Assert.Equal(cp.UsedBytes, arena.UsedBytes);
        Assert.Equal(0, arena.LargeBlockCount);

        arena.Reset(releaseExtraBlocks: true);
        Assert.Equal(0, arena.UsedBytes);
        Assert.Equal(1, arena.BlockCount);
        Assert.Throws<InvalidOperationException>(() => arena.Rollback(cp));
    }

    [Fact]
    public void QueryMemoryArena_EnforcesHardLimitAndValidation()
    {
        using QueryMemoryArena arena = new("q-limit", initialBlockSize: 64, maxBlockSize: 256, hardLimitBytes: 128);
        arena.Allocate(80);
        Assert.Throws<ArenaAllocationException>(() => arena.Allocate(80));
        Assert.Throws<ArgumentOutOfRangeException>(() => arena.Allocate(8, alignment: 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => arena.Allocate(-1));

        arena.Dispose();
        Assert.Throws<ObjectDisposedException>(() => arena.Allocate(4));
    }

    [Fact]
    public void TempBufferSlabAllocator_ReusesSlabsAndPreventsDoubleReturn()
    {
        TempBufferSlabAllocator allocator = new(minSlabSize: 256, maxSlabSize: 4096, maxCachedPerClass: 4, maxTotalCachedBytes: 8192);
        SlabLease first = allocator.Rent(300);
        Assert.Equal(512, first.Capacity);
        first.AsSpan()[0] = 99;
        first.Dispose();
        first.Dispose();

        SlabLease second = allocator.Rent(300, clearOnRent: true);
        Assert.Equal(0, second.AsSpan()[0]);
        SlabAllocatorSnapshot snap = allocator.GetSnapshot();
        Assert.Equal(2, snap.TotalRents);
        Assert.Equal(1, snap.TotalReturns);
        second.Dispose();

        Assert.True(allocator.ClearCache() >= 512);
        Assert.Equal(0, allocator.TotalCachedBytes);
    }

    [Fact]
    public void TempBufferSlabAllocator_HandlesOversizedAndTrim()
    {
        TempBufferSlabAllocator allocator = new(minSlabSize: 256, maxSlabSize: 1024, maxCachedPerClass: 4, maxTotalCachedBytes: 2048);
        using SlabLease big = allocator.Rent(2048);
        Assert.True(big.IsOversized);
        Assert.Equal(1, allocator.GetSnapshot().ActiveOversizedCount);

        SlabLease s1 = allocator.Rent(1024);
        SlabLease s2 = allocator.Rent(1024);
        SlabLease s3 = allocator.Rent(1024);
        s1.Dispose();
        s2.Dispose();
        s3.Dispose();

        Assert.True(allocator.TotalCachedBytes <= 2048);
        Assert.Throws<ArgumentOutOfRangeException>(() => allocator.Rent(0));
    }

    [Fact]
    public void MemoryPressureSpillSignal_AppliesHysteresisAndNotifiesSubscribers()
    {
        DateTimeOffset now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        List<SpillSignalEvent> events = new();
        MemoryPressureSpillSignal signal = new(0.60, 0.75, 0.88, 0.95, hysteresisRatio: 0.05, clock: () => now);
        using IDisposable sub = signal.Subscribe(events.Add);

        SpillSignalEvent? e1 = signal.ReportUsage(780, 1000, "hash-join");
        Assert.NotNull(e1);
        Assert.Equal(MemoryPressureLevel.SpillRecommended, signal.CurrentLevel);
        Assert.True(signal.ShouldSpill());

        Assert.Null(signal.ReportUsage(720, 1000, "hash-join"));
        Assert.Equal(MemoryPressureLevel.SpillRecommended, signal.CurrentLevel);

        SpillSignalEvent? e2 = signal.ReportUsage(500, 1000, "hash-join");
        Assert.NotNull(e2);
        Assert.Equal(MemoryPressureLevel.None, signal.CurrentLevel);
        Assert.Equal(2, events.Count);
        Assert.Equal(100, signal.GetSpillTargetBytes(750, 1000, targetRatio: 0.65));
    }

    [Fact]
    public void MemoryPressureSpillSignal_SupportsForcedSpillAndClear()
    {
        MemoryPressureSpillSignal signal = new();
        signal.ReportUsage(100, 1000, "idle");
        Assert.Equal(MemoryPressureLevel.None, signal.CurrentLevel);

        signal.ForceSpill("oom-guard");
        Assert.True(signal.ForcedSpillActive);
        Assert.Equal(MemoryPressureLevel.SpillUrgent, signal.CurrentLevel);

        signal.ClearForcedSpill();
        Assert.False(signal.ForcedSpillActive);
        Assert.Equal(MemoryPressureLevel.None, signal.CurrentLevel);
        Assert.Throws<ArgumentOutOfRangeException>(() => signal.ForceSpill("bad", MemoryPressureLevel.Advisory));
    }

    [Fact]
    public void WorkMemFairShareScheduler_QueuesRebalancesAndPromotes()
    {
        WorkMemFairShareScheduler scheduler = new(totalBudgetBytes: 10000, minGrantBytes: 1000, maxGrantBytes: 9000, reserveRatio: 0.10);
        WorkMemGrant g1 = scheduler.Request("q1", "sort", 7000, weight: 1.0);
        WorkMemGrant g2 = scheduler.Request("q2", "hash", 5000, weight: 2.0, minAcceptableBytes: 4000);

        Assert.Equal(WorkMemGrantStatus.Granted, g1.Status);
        Assert.Equal(WorkMemGrantStatus.Queued, g2.Status);

        scheduler.Rebalance();
        WorkMemGrant resized = scheduler.Resize(g1.GrantId, 3000);
        Assert.Equal(3000, resized.GrantedBytes);

        IReadOnlyList<WorkMemGrant> active = scheduler.GetActiveGrants();
        Assert.Equal(2, active.Count);
        Assert.Equal(0, scheduler.GetSnapshot().PendingRequestCount);
        Assert.True(scheduler.Release(g1.GrantId));
        Assert.False(scheduler.Release(Guid.NewGuid()));
    }

    [Fact]
    public void WorkMemFairShareScheduler_CancelPendingAndValidation()
    {
        WorkMemFairShareScheduler scheduler = new(totalBudgetBytes: 4000, minGrantBytes: 500, reserveRatio: 0.0);
        WorkMemGrant g1 = scheduler.Request("q1", "agg", 4000);
        WorkMemGrant queued = scheduler.Request("q2", "agg", 1000, minAcceptableBytes: 1000);
        Assert.Equal(WorkMemGrantStatus.Queued, queued.Status);
        Assert.True(scheduler.CancelPending(queued.GrantId));
        Assert.False(scheduler.CancelPending(queued.GrantId));
        Assert.Throws<KeyNotFoundException>(() => scheduler.Resize(Guid.NewGuid(), 1000));
        scheduler.Release(g1.GrantId);
    }

    [Fact]
    public void AllocationWatermarkAudit_DetectsLeaksSpikesAndBuildsReport()
    {
        DateTimeOffset now = new(2026, 2, 1, 12, 0, 0, TimeSpan.Zero);
        AllocationWatermarkAudit audit = new(leakThresholdBytes: 500, spikeMultiplier: 3.0, minSpikeBytes: 4096, clock: () => now);

        audit.RecordAllocation("s1", "sort", 1000);
        audit.RecordAllocation("s1", "sort", 8000);
        audit.RecordRelease("s1", 2000);
        now = now.AddMinutes(5);
        audit.CloseScope("s1");

        WatermarkAuditReport report = audit.BuildReport(TimeSpan.FromMinutes(1));
        Assert.Equal(7000, report.TotalCurrentBytes);
        Assert.Equal(9000, report.GlobalPeakBytes);
        Assert.Single(report.LeakSuspects);
        Assert.Single(report.Spikes);
        Assert.Equal(7000, report.CategoryTotals["sort"]);

        Assert.Throws<InvalidOperationException>(() => audit.RecordRelease("s1", 99999, strict: true));
        audit.Reset();
        Assert.Equal(0, audit.TotalCurrentBytes);
    }
}
