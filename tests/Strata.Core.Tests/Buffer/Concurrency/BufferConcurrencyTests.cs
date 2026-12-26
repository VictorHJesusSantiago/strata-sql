using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Strata.Core.Buffer.Concurrency;
using Strata.Core.Storage;
using Xunit;

namespace Strata.Core.Tests.Buffer.Concurrency;

public sealed class BufferConcurrencyTests
{
    [Fact]
    public void BufferPoolPartitioner_RoutesDeterministicallySlicesFramesAndEvictsClockVictims()
    {
        BufferPoolPartitioner partitioner = new(totalFrames: 10, partitionCount: 3);
        Assert.Equal(10, partitioner.TotalFrames);
        Assert.Equal(3, partitioner.PartitionCount);

        int coveredFrames = 0;
        for (int p = 0; p < partitioner.PartitionCount; p++)
        {
            PartitionFrameRange range = partitioner.GetPartitionRange(p);
            coveredFrames += range.FrameCount;
            for (int f = range.StartFrameId; f < range.EndFrameIdExclusive; f++)
            {
                Assert.True(range.ContainsFrame(f));
                Assert.Equal(p, partitioner.GetFramePartition(f));
            }
        }
        Assert.Equal(10, coveredFrames);

        int expectedPartition = partitioner.RoutePartition(new PageId(42), spaceId: 2);
        Assert.Equal(expectedPartition, partitioner.RoutePartition(new PageId(42), spaceId: 2));

        List<PageId> samePartitionPages = new();
        for (int id = 0; id < 200 && samePartitionPages.Count < 6; id++)
        {
            PageId pid = new(id);
            if (partitioner.RoutePartition(pid, spaceId: 0) == 1)
            {
                samePartitionPages.Add(pid);
            }
        }
        Assert.Equal(6, samePartitionPages.Count);

        int p1Capacity = partitioner.GetPartitionRange(1).FrameCount;
        Assert.Equal(3, p1Capacity);

        int frame0 = partitioner.PinPageOrThrow(samePartitionPages[0], 0, out bool hit0);
        Assert.False(hit0);
        Assert.Equal(1, partitioner.GetFramePartition(frame0));
        int hitFrame0 = partitioner.PinPageOrThrow(samePartitionPages[0], 0, out bool hitAgain);
        Assert.True(hitAgain);
        Assert.Equal(frame0, hitFrame0);

        Assert.True(partitioner.UnpinPage(samePartitionPages[0], 0));
        Assert.True(partitioner.UnpinPage(samePartitionPages[0], 0));

        _ = partitioner.PinPageOrThrow(samePartitionPages[1], 0, out _);
        Assert.True(partitioner.UnpinPage(samePartitionPages[1], 0));
        _ = partitioner.PinPageOrThrow(samePartitionPages[2], 0, out _);
        Assert.True(partitioner.UnpinPage(samePartitionPages[2], 0));

        int evictedFrame = partitioner.PinPageOrThrow(samePartitionPages[3], 0, out bool hit3);
        Assert.False(hit3);
        Assert.InRange(evictedFrame, 4, 6);

        PartitionStatsSnapshot p1Stats = partitioner.GetPartitionStats(1);
        Assert.Equal(3, p1Stats.ResidentCount);
        Assert.Equal(1, p1Stats.PinnedCount);
        Assert.Equal(1, p1Stats.Evictions);
        Assert.Equal(1, p1Stats.Hits);
        Assert.Equal(4, p1Stats.Misses);
    }

    [Fact]
    public void BufferPoolPartitioner_DetectsSaturationDoubleUnpinPinnedInvalidationAndSkew()
    {
        BufferPoolPartitioner partitioner = new(totalFrames: 4, partitionCount: 2);
        List<PageId> p0Pages = new();
        for (int id = 0; id < 64 && p0Pages.Count < 3; id++)
        {
            PageId pid = new(id);
            if (partitioner.RoutePartition(pid, 0) == 0)
            {
                p0Pages.Add(pid);
            }
        }
        Assert.Equal(3, p0Pages.Count);

        _ = partitioner.PinPageOrThrow(p0Pages[0], 0, out _);
        _ = partitioner.PinPageOrThrow(p0Pages[1], 0, out _);

        Assert.False(partitioner.TryPinPage(p0Pages[2], 0, out int deniedFrame, out bool deniedHit));
        Assert.Equal(-1, deniedFrame);
        Assert.False(deniedHit);
        StrataStorageException satEx = Assert.Throws<StrataStorageException>(
            () => { _ = partitioner.PinPageOrThrow(p0Pages[2], 0, out _); });
        Assert.Equal("ST3101", satEx.Code);

        StrataStorageException invEx = Assert.Throws<StrataStorageException>(
            () => { _ = partitioner.InvalidatePage(p0Pages[0], 0); });
        Assert.Equal("ST3103", invEx.Code);

        Assert.True(partitioner.UnpinPage(p0Pages[0], 0));
        StrataStorageException doubleUnpin = Assert.Throws<StrataStorageException>(
            () => { _ = partitioner.UnpinPage(p0Pages[0], 0); });
        Assert.Equal("ST3102", doubleUnpin.Code);

        Assert.True(partitioner.InvalidatePage(p0Pages[0], 0));
        Assert.False(partitioner.TryLookupFrame(p0Pages[0], 0, out _));

        for (int i = 0; i < 12; i++)
        {
            _ = partitioner.PinPageOrThrow(p0Pages[1], 0, out _);
            Assert.True(partitioner.UnpinPage(p0Pages[1], 0));
        }
        partitioner.RecordContentionWait(0);

        PartitionSkewReport skew = partitioner.AnalyzeSkew(skewThreshold: 1.5);
        Assert.Equal(0, skew.HottestPartitionId);
        Assert.True(skew.RebalanceRecommended);
        Assert.Equal(1, partitioner.GetPartitionStats(0).ContentionEvents);

        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new BufferPoolPartitioner(3, 4); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = partitioner.RoutePartition(PageId.Invalid, 0); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = partitioner.GetFramePartition(99); });
    }

    [Fact]
    public async Task BufferPoolPartitioner_HandlesConcurrentMultiThreadPinningAndRepartitionPlanning()
    {
        BufferPoolPartitioner partitioner = new(totalFrames: 32, partitionCount: 8);
        Task[] workers = Enumerable.Range(0, 8).Select(workerId => Task.Run(() =>
        {
            for (int iter = 0; iter < 50; iter++)
            {
                PageId pid = new((workerId * 13) + (iter % 10));
                if (partitioner.TryPinPage(pid, spaceId: workerId % 2, out int frameId, out _))
                {
                    Assert.InRange(frameId, 0, 31);
                    Assert.True(partitioner.UnpinPage(pid, spaceId: workerId % 2));
                }
            }
        })).ToArray();

        await Task.WhenAll(workers);

        IReadOnlyList<PartitionStatsSnapshot> allStats = partitioner.GetAllPartitionStats();
        Assert.Equal(400, allStats.Sum(static s => s.Lookups));
        Assert.All(allStats, static s => Assert.Equal(0, s.PinnedCount));

        List<BufferPageKey> keys = Enumerable.Range(0, 40)
            .Select(static i => new BufferPageKey(i % 3, new PageId(i)))
            .ToList();
        RepartitionMigrationPlan samePlan = partitioner.PlanRepartition(8, keys);
        Assert.Equal(0, samePlan.PagesMigrated);
        Assert.Equal(0.0, samePlan.MigrationRatio);

        RepartitionMigrationPlan resizePlan = partitioner.PlanRepartition(16, keys);
        Assert.Equal(40, resizePlan.TotalPagesEvaluated);
        Assert.True(resizePlan.PagesMigrated > 0);
    }

    [Fact]
    public void FrameLatchCoordinator_EnforcesSharedUpdateExclusiveCompatibilityAndUpgrades()
    {
        FrameLatchCoordinator coordinator = new(frameCount: 8);

        Assert.True(coordinator.TryAcquire(0, holderId: 1, FrameLatchMode.Shared));
        Assert.True(coordinator.TryAcquire(0, holderId: 2, FrameLatchMode.Shared));
        Assert.True(coordinator.TryAcquire(0, holderId: 3, FrameLatchMode.Update));
        Assert.False(coordinator.TryAcquire(0, holderId: 4, FrameLatchMode.Update));
        Assert.False(coordinator.TryAcquire(0, holderId: 4, FrameLatchMode.Exclusive));

        Assert.False(coordinator.TryUpgradeToExclusive(0, holderId: 3));
        coordinator.Release(0, holderId: 1);
        coordinator.Release(0, holderId: 2);
        Assert.True(coordinator.TryUpgradeToExclusive(0, holderId: 3));

        FrameLatchSnapshot snap = coordinator.GetFrameSnapshot(0);
        Assert.Equal(FrameLatchMode.Exclusive, snap.DominantMode);
        Assert.Equal(3, snap.ExclusiveHolderId);
        Assert.Equal(1, snap.TotalUpgrades);

        Assert.True(coordinator.TryAcquire(0, holderId: 3, FrameLatchMode.Shared));
        coordinator.Release(0, holderId: 3);
        Assert.Equal(FrameLatchMode.Exclusive, coordinator.GetFrameSnapshot(0).DominantMode);
        coordinator.Release(0, holderId: 3);
        Assert.Null(coordinator.GetFrameSnapshot(0).DominantMode);

        StrataStorageException relEx = Assert.Throws<StrataStorageException>(
            () => coordinator.Release(0, holderId: 3));
        Assert.Equal("ST3111", relEx.Code);
    }

    [Fact]
    public async Task FrameLatchCoordinator_EnforcesAscendingOrderAndDetectsDeadlockCycle()
    {
        FrameLatchCoordinator ordered = new(frameCount: 6, enforceAscendingFrameOrder: true);
        Assert.True(ordered.TryAcquire(3, holderId: 10, FrameLatchMode.Shared));
        StrataStorageException orderEx = Assert.Throws<StrataStorageException>(
            () => { _ = ordered.TryAcquire(1, holderId: 10, FrameLatchMode.Shared); });
        Assert.Equal("ST3114", orderEx.Code);
        Assert.Equal(1, ordered.ReleaseAllForHolder(10));

        FrameLatchCoordinator coord = new(frameCount: 4);
        Assert.True(coord.TryAcquire(0, holderId: 100, FrameLatchMode.Exclusive));
        Assert.True(coord.TryAcquire(1, holderId: 200, FrameLatchMode.Exclusive));

        Task<bool> waiterTask = Task.Run(
            () => coord.Acquire(1, holderId: 100, FrameLatchMode.Exclusive, TimeSpan.FromSeconds(5)));

        bool waiterRegistered = SpinWait.SpinUntil(
            () => coord.GetFrameSnapshot(1).WaitingCount == 1,
            TimeSpan.FromSeconds(5));
        Assert.True(waiterRegistered);

        StrataStorageException deadlockEx = Assert.Throws<StrataStorageException>(
            () => { _ = coord.Acquire(0, holderId: 200, FrameLatchMode.Exclusive, TimeSpan.FromSeconds(5)); });
        Assert.Equal("ST3113", deadlockEx.Code);

        coord.Release(1, holderId: 200);
        Assert.True(await waiterTask);
        Assert.Equal(2, coord.ReleaseAllForHolder(100));

        LatchContentionSummary summary = coord.GetContentionSummary();
        Assert.Equal(0, summary.ActiveLatchedFrames);
        Assert.Equal(1, summary.DeadlocksDetected);
    }

    [Fact]
    public async Task FrameLatchCoordinator_SupportsMultiThreadBlockingWaitTimeoutAndInspection()
    {
        FrameLatchCoordinator coord = new(frameCount: 4);
        Assert.True(coord.TryAcquire(2, holderId: 7, FrameLatchMode.Exclusive));
        Assert.False(coord.Acquire(2, holderId: 8, FrameLatchMode.Shared, TimeSpan.Zero));
        Assert.Throws<StrataStorageException>(
            () => coord.AcquireOrThrow(2, holderId: 8, FrameLatchMode.Exclusive, TimeSpan.FromMilliseconds(15)));

        Task<bool> blockedReader = Task.Run(
            () => coord.Acquire(2, holderId: 9, FrameLatchMode.Shared, TimeSpan.FromSeconds(5)));

        Assert.True(SpinWait.SpinUntil(() => coord.GetFrameSnapshot(2).WaitingCount == 1, TimeSpan.FromSeconds(5)));
        IReadOnlyList<HeldFrameLatch> held = coord.GetHeldFrames(7);
        Assert.Single(held);
        Assert.Equal(2, held[0].FrameId);

        coord.Release(2, holderId: 7);
        Assert.True(await blockedReader);
        coord.Release(2, holderId: 9);

        LatchContentionSummary summary = coord.GetContentionSummary();
        Assert.True(summary.Timeouts >= 2);
        Assert.Equal(2, summary.HottestFrameId);
    }

    [Fact]
    public void PinLeakDetector_TracksLeaseDurationsAndRejectsDoubleUnpinAndUnknownLeases()
    {
        DateTimeOffset now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
        PinLeakDetector detector = new(overPinThreshold: 3, clock: () => now);

        ActivePinLease l1 = detector.AcquirePin(frameId: 5, new PageId(100), ownerId: 42, "IndexProbe");
        now = now.AddMilliseconds(25);
        TimeSpan held1 = detector.ReleasePin(l1.LeaseId);
        Assert.Equal(TimeSpan.FromMilliseconds(25), held1);

        StrataStorageException doubleEx = Assert.Throws<StrataStorageException>(
            () => { _ = detector.ReleasePin(l1.LeaseId); });
        Assert.Equal("ST3121", doubleEx.Code);

        StrataStorageException unknownEx = Assert.Throws<StrataStorageException>(
            () => { _ = detector.ReleasePin(99999); });
        Assert.Equal("ST3123", unknownEx.Code);

        IReadOnlyList<PinTagStatistics> stats = detector.GetTagStatistics();
        Assert.Single(stats);
        Assert.Equal("IndexProbe", stats[0].OperationTag);
        Assert.Equal(1, stats[0].TotalAcquires);
        Assert.Equal(1, stats[0].TotalReleases);
        Assert.Equal(0, stats[0].ActiveCount);
        Assert.Equal(TimeSpan.FromMilliseconds(25), stats[0].MaxHoldDuration);
    }

    [Fact]
    public void PinLeakDetector_DetectsSuspectCriticalLeaksOverPinnedFramesAndScopeAudits()
    {
        DateTimeOffset now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
        PinLeakDetector detector = new(overPinThreshold: 3, clock: () => now);

        _ = detector.AcquirePin(frameId: 2, new PageId(10), ownerId: 101, "SeqScan");
        now = now.AddSeconds(12);
        _ = detector.AcquirePin(frameId: 2, new PageId(10), ownerId: 101, "SeqScan");
        _ = detector.AcquirePin(frameId: 2, new PageId(10), ownerId: 102, "JoinProbe");
        now = now.AddSeconds(6);
        _ = detector.AcquirePin(frameId: 7, new PageId(20), ownerId: 103, "Checkpoint");

        PinLeakReport report = detector.DetectLeaks(
            suspectThreshold: TimeSpan.FromSeconds(5),
            criticalThreshold: TimeSpan.FromSeconds(15));

        Assert.Equal(4, report.TotalActivePins);
        Assert.Equal(2, report.SuspectCount);
        Assert.Equal(1, report.CriticalCount);
        Assert.True(report.OverPinnedFrames.TryGetValue(2, out int pinCount));
        Assert.Equal(3, pinCount);
        Assert.Contains("Critical", PinLeakDetector.FormatReport(report));

        PinScopeAuditResult audit = detector.AuditOwnerScope(101);
        Assert.False(audit.IsClean);
        Assert.Equal(2, audit.LeakedPinCount);

        StrataStorageException scopeEx = Assert.Throws<StrataStorageException>(
            () => detector.AssertOwnerScopeClean(101));
        Assert.Equal("ST3122", scopeEx.Code);

        IReadOnlyList<ActivePinLease> reclaimed = detector.ReleaseAllForOwner(101);
        Assert.Equal(2, reclaimed.Count);
        detector.AssertOwnerScopeClean(101);
        Assert.Equal(1, detector.GetFramePinCount(2));
        Assert.Single(detector.GetActivePinsForFrame(2));
    }

    [Fact]
    public void ColdStartWarmupProfile_RanksHeatDecaysTrimsAndCoalescesSequentialBatches()
    {
        ColdStartWarmupProfile profile = new();
        profile.RecordPageAccess(new PageId(10), spaceId: 0, WarmupPageClass.HeapHot, weight: 1.0);
        profile.RecordPageAccess(new PageId(11), spaceId: 0, WarmupPageClass.HeapHot, weight: 1.0);
        profile.RecordPageAccess(new PageId(12), spaceId: 0, WarmupPageClass.HeapHot, weight: 1.0);
        profile.RecordPageAccess(new PageId(13), spaceId: 0, WarmupPageClass.HeapHot, weight: 1.0);
        profile.RecordPageAccess(new PageId(50), spaceId: 0, WarmupPageClass.CatalogRoot, weight: 2.0, isDirty: true);
        profile.RecordPageAccess(new PageId(99), spaceId: 1, WarmupPageClass.Auxiliary, weight: 0.01);

        int pruned = profile.ApplyDecay(0.005);
        Assert.Equal(1, pruned);
        Assert.Equal(5, profile.EntryCount);

        WarmupExecutionPlan plan = profile.BuildWarmupPlan(
            poolCapacity: 8,
            reservedFreeFrames: 3,
            maxWarmupPages: 10,
            maxContiguousPagesPerBatch: 3);

        Assert.Equal(5, plan.UsableWarmupBudget);
        Assert.Equal(5, plan.SelectedPageCount);
        Assert.Equal(new BufferPageKey(0, new PageId(50)), plan.OrderedPages[0]);
        Assert.Equal(3, plan.Batches.Count);
        Assert.Equal(50, plan.Batches[0].StartPageId);
        Assert.Equal(1, plan.Batches[0].PageCount);
        Assert.Equal(10, plan.Batches[1].StartPageId);
        Assert.Equal(3, plan.Batches[1].PageCount);
        Assert.Equal(13, plan.Batches[2].StartPageId);
        Assert.Equal(1, plan.Batches[2].PageCount);

        WarmupCoverageReport coverage = profile.EvaluateCoverage(
            new[]
            {
                new BufferPageKey(0, new PageId(50)),
                new BufferPageKey(0, new PageId(10)),
                new BufferPageKey(0, new PageId(88))
            },
            plan);
        Assert.Equal(2, coverage.MatchedPages);
        Assert.InRange(coverage.RecallRatio, 0.66, 0.67);
        Assert.Equal(0.4, coverage.PrecisionRatio);

        int trimmed = profile.TrimToTopEntries(2);
        Assert.Equal(3, trimmed);
        Assert.Equal(2, profile.EntryCount);
    }

    [Fact]
    public void ColdStartWarmupProfile_SerializesRoundTripMergesAndDetectsCorruption()
    {
        ColdStartWarmupProfile primary = new();
        primary.RecordPageAccess(new PageId(1), spaceId: 0, WarmupPageClass.CatalogRoot, weight: 3.0);
        primary.RecordPageAccess(new PageId(2), spaceId: 0, WarmupPageClass.IndexInternal, weight: 2.0);

        ColdStartWarmupProfile secondary = new();
        secondary.RecordPageAccess(new PageId(2), spaceId: 0, WarmupPageClass.IndexLeaf, weight: 1.0);
        secondary.RecordPageAccess(new PageId(25), spaceId: 2, WarmupPageClass.FreeSpaceMap, weight: 4.0);

        primary.MergeFrom(secondary, otherWeight: 0.5);
        byte[] bytes = primary.Serialize();
        ColdStartWarmupProfile restored = ColdStartWarmupProfile.Deserialize(bytes);

        Assert.Equal(primary.EntryCount, restored.EntryCount);
        Assert.Equal(primary.CurrentTick, restored.CurrentTick);
        IReadOnlyList<WarmupPageEntry> ranked = restored.GetRankedPages();
        Assert.Equal(3, ranked.Count);
        Assert.Equal(new BufferPageKey(0, new PageId(1)), ranked[0].Key);

        byte[] tampered = (byte[])bytes.Clone();
        tampered[22] ^= 0x55;
        StrataStorageException crcEx = Assert.Throws<StrataStorageException>(
            () => { _ = ColdStartWarmupProfile.Deserialize(tampered); });
        Assert.Equal("ST3131", crcEx.Code);

        Assert.Throws<StrataStorageException>(
            () => { _ = ColdStartWarmupProfile.Deserialize(new byte[] { 1, 2, 3 }); });
        Assert.Throws<ArgumentOutOfRangeException>(
            () => primary.RecordPageAccess(PageId.Invalid));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => primary.ApplyDecay(1.5));
    }

    [Fact]
    public void BufferMemoryBudgeter_GuaranteesMinimumReservesRespectsHardCapsAndReclaimsUnderPressure()
    {
        MemoryClassPolicy[] policies = new[]
        {
            new MemoryClassPolicy(BufferMemoryClass.CatalogAndMetadata, MinReservedFrames: 2, SoftTargetFrames: 3, HardMaxFrames: 4),
            new MemoryClassPolicy(BufferMemoryClass.IndexPages, MinReservedFrames: 2, SoftTargetFrames: 4, HardMaxFrames: 6),
            new MemoryClassPolicy(BufferMemoryClass.HeapData, MinReservedFrames: 2, SoftTargetFrames: 4, HardMaxFrames: 8),
            new MemoryClassPolicy(BufferMemoryClass.TempAndSortSpill, MinReservedFrames: 0, SoftTargetFrames: 2, HardMaxFrames: 4),
            new MemoryClassPolicy(BufferMemoryClass.WalAndRecovery, MinReservedFrames: 0, SoftTargetFrames: 2, HardMaxFrames: 4)
        };

        BufferMemoryBudgeter budgeter = new(
            totalMemoryBytes: 10L * 4160L,
            pageSizeBytes: 4096,
            frameDescriptorOverheadBytes: 64,
            softPressureThreshold: 0.70,
            criticalPressureThreshold: 0.90,
            customPolicies: policies);

        Assert.Equal(10, budgeter.TotalFrames);

        for (int i = 0; i < 6; i++)
        {
            budgeter.AllocateFrameOrThrow(BufferMemoryClass.HeapData);
        }

        BudgetAllocationResult deniedReserve = budgeter.TryAllocateFrame(BufferMemoryClass.HeapData);
        Assert.False(deniedReserve.Granted);
        Assert.Equal(BudgetAllocationOutcome.DeniedGlobalReserve, deniedReserve.Outcome);

        budgeter.AllocateFrameOrThrow(BufferMemoryClass.CatalogAndMetadata);
        budgeter.AllocateFrameOrThrow(BufferMemoryClass.CatalogAndMetadata);
        budgeter.AllocateFrameOrThrow(BufferMemoryClass.IndexPages);
        budgeter.AllocateFrameOrThrow(BufferMemoryClass.IndexPages);

        BudgetAllocationResult deniedFull = budgeter.TryAllocateFrame(BufferMemoryClass.TempAndSortSpill);
        Assert.False(deniedFull.Granted);
        Assert.Equal(BudgetAllocationOutcome.DeniedPoolFull, deniedFull.Outcome);

        MemoryPressureReport pressure = budgeter.EvaluatePressure(additionalFramesNeeded: 2);
        Assert.True(pressure.IsUnderSoftPressure);
        Assert.True(pressure.IsCriticalPressure);
        ClassEvictionTarget heapTarget = pressure.EvictionTargets.Single(static t => t.MemoryClass == BufferMemoryClass.HeapData);
        Assert.Equal(3, heapTarget.RecommendedEvictCount);

        budgeter.ReleaseFrame(BufferMemoryClass.HeapData, count: 6);
        for (int i = 0; i < 2; i++)
        {
            budgeter.AllocateFrameOrThrow(BufferMemoryClass.CatalogAndMetadata);
        }
        BudgetAllocationResult deniedCap = budgeter.TryAllocateFrame(BufferMemoryClass.CatalogAndMetadata);
        Assert.False(deniedCap.Granted);
        Assert.Equal(BudgetAllocationOutcome.DeniedClassHardCap, deniedCap.Outcome);
        Assert.Equal(4, budgeter.GetClassSnapshot(BufferMemoryClass.CatalogAndMetadata).UsedFrames);
    }

    [Fact]
    public void BufferMemoryBudgeter_ResizesDynamicallyAndRejectsInvalidPoliciesOrUnderflows()
    {
        BufferMemoryBudgeter budgeter = new(totalMemoryBytes: 20L * 4160L);
        Assert.Equal(20, budgeter.TotalFrames);

        budgeter.AllocateFrameOrThrow(BufferMemoryClass.HeapData);
        Assert.False(budgeter.TryResizeBudget(8L * 4160L));
        Assert.True(budgeter.TryResizeBudget(16L * 4160L));
        Assert.Equal(16, budgeter.TotalFrames);

        IReadOnlyList<MemoryClassSnapshot> snapshots = budgeter.GetAllClassSnapshots();
        Assert.Equal(5, snapshots.Count);
        Assert.All(snapshots, static s => Assert.True(s.HardMaxFrames <= 16));

        StrataStorageException underflowEx = Assert.Throws<StrataStorageException>(
            () => budgeter.ReleaseFrame(BufferMemoryClass.HeapData, 2));
        Assert.Equal("ST3142", underflowEx.Code);

        StrataStorageException throwAllocEx = Assert.Throws<StrataStorageException>(() =>
        {
            for (int i = 0; i < 30; i++)
            {
                budgeter.AllocateFrameOrThrow(BufferMemoryClass.TempAndSortSpill);
            }
        });
        Assert.Equal("ST3143", throwAllocEx.Code);

        MemoryClassPolicy[] badReserveSum = new[]
        {
            new MemoryClassPolicy(BufferMemoryClass.CatalogAndMetadata, 6, 6, 8),
            new MemoryClassPolicy(BufferMemoryClass.IndexPages, 6, 6, 8)
        };
        StrataStorageException policyEx = Assert.Throws<StrataStorageException>(
            () => { _ = new BufferMemoryBudgeter(10L * 4160L, customPolicies: badReserveSum); });
        Assert.Equal("ST3141", policyEx.Code);
    }
}
