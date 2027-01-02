using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Storage;
using Strata.Core.Transactions.Locks;
using Xunit;

namespace Strata.Core.Tests.Transactions.Locks;

public sealed class HierarchicalLocksTests
{
    [Fact]
    public void IntentLockHierarchy_EnforcesCompatibilityLatticeAtomicRollbackAndBottomUpRelease()
    {
        IntentLockHierarchy hierarchy = new();
        HierarchyNodeKey db = HierarchyNodeKey.ForDatabase("strata");
        HierarchyNodeKey schema = HierarchyNodeKey.ForSchema("strata", "public");
        HierarchyNodeKey table = HierarchyNodeKey.ForTable("strata", "public", "orders");
        HierarchyNodeKey page1 = HierarchyNodeKey.ForPage("strata", "public", "orders", pageId: 1);
        HierarchyNodeKey row1 = HierarchyNodeKey.ForRow("strata", "public", "orders", pageId: 1, rowId: 10);
        HierarchyNodeKey row2 = HierarchyNodeKey.ForRow("strata", "public", "orders", pageId: 1, rowId: 11);

        Assert.True(IntentLockHierarchy.AreCompatible(HierarchyLockMode.Shared, HierarchyLockMode.Update));
        Assert.False(IntentLockHierarchy.AreCompatible(HierarchyLockMode.Update, HierarchyLockMode.Update));
        Assert.Equal(
            HierarchyLockMode.SharedIntentExclusive,
            IntentLockHierarchy.CombineModes(HierarchyLockMode.Shared, HierarchyLockMode.IntentExclusive));

        Assert.True(hierarchy.TryAcquire(1, row1, HierarchyLockMode.Exclusive, out HierarchyConflictInfo? noConflict));
        Assert.Null(noConflict);
        Assert.Equal(HierarchyLockMode.IntentExclusive, hierarchy.GetEffectiveMode(1, db));
        Assert.Equal(HierarchyLockMode.IntentExclusive, hierarchy.GetEffectiveMode(1, schema));
        Assert.Equal(HierarchyLockMode.IntentExclusive, hierarchy.GetEffectiveMode(1, table));
        Assert.Equal(HierarchyLockMode.IntentExclusive, hierarchy.GetEffectiveMode(1, page1));
        Assert.Equal(HierarchyLockMode.Exclusive, hierarchy.GetEffectiveMode(1, row1));

        Assert.True(hierarchy.TryAcquire(2, row2, HierarchyLockMode.Shared, out _));
        Assert.Equal(HierarchyLockMode.IntentShared, hierarchy.GetEffectiveMode(2, table));

        Assert.False(hierarchy.TryAcquire(2, table, HierarchyLockMode.Shared, out HierarchyConflictInfo? conflict));
        Assert.NotNull(conflict);
        Assert.Equal(table, conflict.ConflictingNode);
        Assert.Equal(HierarchyLockMode.Shared, conflict.RequestedMode);
        Assert.Contains(1L, conflict.BlockingTransactionIds);

        Assert.True(hierarchy.TryAcquire(1, table, HierarchyLockMode.Shared, out _));
        Assert.Equal(HierarchyLockMode.SharedIntentExclusive, hierarchy.GetEffectiveMode(1, table));
        Assert.False(hierarchy.TryAcquire(3, row2, HierarchyLockMode.Exclusive, out HierarchyConflictInfo? sixConflict));
        Assert.NotNull(sixConflict);
        Assert.Equal(HierarchyLockMode.IntentExclusive, sixConflict.RequestedMode);
        Assert.Null(hierarchy.GetEffectiveMode(3, db));

        StrataStorageException orderEx = Assert.Throws<StrataStorageException>(() => hierarchy.Release(1, table));
        Assert.Equal("ST8103", orderEx.Code);

        hierarchy.Release(1, row1);
        Assert.Equal(HierarchyLockMode.Shared, hierarchy.GetEffectiveMode(1, table));
        Assert.Null(hierarchy.GetEffectiveMode(1, page1));

        StrataStorageException throwEx = Assert.Throws<StrataStorageException>(
            () => hierarchy.AcquireOrThrow(4, table, HierarchyLockMode.Exclusive));
        Assert.Equal("ST8101", throwEx.Code);

        StrataStorageException missingEx = Assert.Throws<StrataStorageException>(() => hierarchy.Release(1, row1));
        Assert.Equal("ST8102", missingEx.Code);

        Assert.Equal(3, hierarchy.ReleaseAll(1));
        Assert.Equal(5, hierarchy.ReleaseAll(2));
        Assert.Equal(0, hierarchy.ActiveLockedNodeCount);

        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = hierarchy.GetEffectiveMode(0, table); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = HierarchyNodeKey.ForPartition("d", "s", "t", -1); });
        Assert.Throws<ArgumentException>(() => { _ = HierarchyNodeKey.ForDatabase("  "); });
    }

    [Fact]
    public void PredicateGapLockManager_HandlesNextKeyGapInsertIntentionSplitMergeAndRangeScans()
    {
        PredicateGapLockManager manager = new();
        string idx = "idx_orders_amount";
        PredicateKey k10 = PredicateKey.FromInt64(10);
        PredicateKey k15 = PredicateKey.FromInt64(15);
        PredicateKey k18 = PredicateKey.FromInt64(18);
        PredicateKey k20 = PredicateKey.FromInt64(20);
        PredicateKey k25 = PredicateKey.FromInt64(25);
        PredicateKey k30 = PredicateKey.FromInt64(30);

        Assert.True(manager.TryAcquireGapLock(1, idx, k10, k20, exclusive: true, out _, out _));
        Assert.True(manager.TryAcquireGapLock(2, idx, k10, k20, exclusive: true, out _, out _));

        Assert.False(manager.TryAcquireInsertIntention(3, idx, k15, out _, out PredicateLockConflict? gapConflict));
        Assert.NotNull(gapConflict);
        Assert.Equal(1L, gapConflict.BlockingTransactionId);
        Assert.False(manager.TryAcquireInsertIntention(1, idx, k15, out _, out _));

        Assert.Equal(1, manager.ReleaseAllForTransaction(2));
        Assert.True(manager.TryAcquireInsertIntention(1, idx, k15, out _, out _));

        Assert.Equal(2, manager.ReleaseAllForTransaction(1));

        Assert.True(manager.TryAcquireInsertIntention(10, idx, k15, out _, out _));
        Assert.True(manager.TryAcquireInsertIntention(11, idx, k18, out _, out _));
        Assert.Equal(1, manager.ReleaseAllForTransaction(10));
        Assert.Equal(1, manager.ReleaseAllForTransaction(11));

        PredicateKey[] existing = [k10, k20, k30];
        Assert.True(manager.TryAcquireRangeScan(
            20,
            idx,
            k15,
            lowerInclusive: true,
            k25,
            upperInclusive: true,
            existing,
            exclusive: false,
            out IReadOnlyList<PredicateGapLockEntry> scanLocks,
            out _));

        Assert.Equal(2, scanLocks.Count);
        Assert.Equal(RangeLockMode.NextKeyShared, scanLocks[0].Mode);
        Assert.Equal(k10, scanLocks[0].LowerBound);
        Assert.Equal(k20, scanLocks[0].UpperBound);
        Assert.Equal(RangeLockMode.GapShared, scanLocks[1].Mode);
        Assert.Equal(k20, scanLocks[1].LowerBound);
        Assert.Equal(k30, scanLocks[1].UpperBound);

        Assert.False(manager.TryAcquireRecordLock(21, idx, k20, exclusive: true, out _, out PredicateLockConflict? recConflict));
        Assert.NotNull(recConflict);
        Assert.Equal(20L, recConflict.BlockingTransactionId);
        Assert.True(manager.TryAcquireRecordLock(21, idx, k20, exclusive: false, out _, out _));

        int splitCount = manager.SplitGapLocksOnInsert(idx, k15);
        Assert.Equal(1, splitCount);
        Assert.False(manager.TryAcquireInsertIntention(22, idx, PredicateKey.FromInt64(12), out _, out _));

        int merged = manager.MergeGapLocksOnDelete(idx, k15, k10, k20);
        Assert.Equal(2, merged);

        Assert.True(manager.TryAcquireRangeScan(
            30,
            "idx_names",
            PredicateKey.FromText("alpha"),
            true,
            PredicateKey.FromText("delta"),
            true,
            [PredicateKey.FromText("omega")],
            exclusive: true,
            out IReadOnlyList<PredicateGapLockEntry> emptyScan,
            out _));
        Assert.Single(emptyScan);
        Assert.Equal(RangeLockMode.GapExclusive, emptyScan[0].Mode);
        Assert.False(manager.TryAcquireInsertIntention(31, "idx_names", PredicateKey.FromText("beta"), out _, out _));

        StrataStorageException kindEx = Assert.Throws<StrataStorageException>(
            () => { _ = k10.CompareTo(PredicateKey.FromText("10")); });
        Assert.Equal("ST8111", kindEx.Code);

        StrataStorageException infRecEx = Assert.Throws<StrataStorageException>(
            () => { _ = manager.TryAcquireRecordLock(1, idx, PredicateKey.PositiveInfinity, true, out _, out _); });
        Assert.Equal("ST8112", infRecEx.Code);

        StrataStorageException boundsEx = Assert.Throws<StrataStorageException>(
            () => { _ = manager.TryAcquireGapLock(1, idx, k20, k10, true, out _, out _); });
        Assert.Equal("ST8113", boundsEx.Code);
    }

    [Fact]
    public void DeadlockVictimSelector_ResolvesOverlappingCyclesPoliciesAndPreemptiveSchemes()
    {
        DeadlockVictimSelector selector = new();
        TransactionCostProfile t1 = new(1, StartTimeMs: 100, Priority: 5, LocksHeld: 8, WalBytesWritten: 40_000, UndoRecordsGenerated: 200);
        TransactionCostProfile t2 = new(2, StartTimeMs: 300, Priority: 0, LocksHeld: 3, WalBytesWritten: 1_000, UndoRecordsGenerated: 10);
        TransactionCostProfile t3 = new(3, StartTimeMs: 200, Priority: 3, LocksHeld: 6, WalBytesWritten: 20_000, UndoRecordsGenerated: 120);

        selector.RegisterTransaction(t1);
        selector.RegisterTransaction(t2);
        selector.RegisterTransaction(t3);

        selector.AddWaitEdge(1, 2, "row:1");
        selector.AddWaitEdge(2, 1, "row:2");
        selector.AddWaitEdge(2, 3, "row:3");
        selector.AddWaitEdge(3, 2, "row:4");

        IReadOnlyList<long>? cycleFromOne = selector.FindCycleFrom(1);
        Assert.NotNull(cycleFromOne);
        Assert.Equal(1L, cycleFromOne[0]);
        Assert.Equal(1L, cycleFromOne[^1]);

        DeadlockResolutionPlan plan = selector.PlanResolution(
            DeadlockVictimPolicy.MinimumRollbackCost,
            currentTimeMs: 1000,
            preferCycleBreaker: true);

        Assert.True(plan.HasDeadlocks);
        Assert.Single(plan.Victims);
        Assert.Equal(2L, plan.Victims[0].VictimTxId);
        Assert.Equal(2, plan.Victims[0].CyclesBrokenCount);
        Assert.Equal(0, plan.RemainingEdgeCount);
        Assert.Equal(new[] { 1L, 3L }, plan.SurvivingTransactions);

        DeadlockResolutionPlan oldestPlan = selector.PlanResolution(
            DeadlockVictimPolicy.OldestTransaction,
            currentTimeMs: 1000,
            preferCycleBreaker: false);
        Assert.Equal(1L, oldestPlan.Victims[0].VictimTxId);

        DeadlockResolutionPlan pruned = selector.ResolveAndPrune(
            DeadlockVictimPolicy.MinimumRollbackCost,
            currentTimeMs: 1000);
        Assert.Single(pruned.Victims);
        Assert.Equal(0, selector.EdgeCount);
        Assert.Null(selector.FindCycleFrom(1));

        Assert.Equal(PreemptiveDecision.Wait, selector.EvaluatePreemptive(t1, t2, PreemptiveDeadlockScheme.WaitDie));
        Assert.Equal(PreemptiveDecision.DieAbortRequester, selector.EvaluatePreemptive(t2, t1, PreemptiveDeadlockScheme.WaitDie));
        Assert.Equal(PreemptiveDecision.WoundAbortHolder, selector.EvaluatePreemptive(t1, t2, PreemptiveDeadlockScheme.WoundWait));
        Assert.Equal(PreemptiveDecision.Wait, selector.EvaluatePreemptive(t2, t1, PreemptiveDeadlockScheme.WoundWait));

        StrataStorageException selfEx = Assert.Throws<StrataStorageException>(
            () => { _ = selector.EvaluatePreemptive(t1, t1, PreemptiveDeadlockScheme.WaitDie); });
        Assert.Equal("ST8131", selfEx.Code);

        Assert.Throws<ArgumentOutOfRangeException>(
            () => { _ = new DeadlockVictimSelector(new VictimCostWeights(PriorityWeight: -1)); });
    }

    [Fact]
    public void LockEscalationEngine_EscalatesPartitionAndTableHandlesConflictsAndCooldowns()
    {
        IntentLockHierarchy hierarchy = new();
        LockEscalationConfig config = new(
            TableLockThreshold: 4,
            PartitionLockThreshold: 3,
            GlobalLockMemoryCeiling: 12,
            MemoryPressureTriggerRatio: 0.75,
            ConflictBackoffEvaluations: 2,
            EstimatedBytesPerLock: 128,
            MinNetLocksSaved: 2);
        LockEscalationEngine engine = new(hierarchy, config);

        for (long row = 1; row <= 3; row++)
        {
            Assert.True(hierarchy.TryAcquire(
                10,
                HierarchyNodeKey.ForRow("app", "dbo", "events", pageId: 1, rowId: row, partitionId: 0),
                HierarchyLockMode.Shared,
                out _));
        }

        LockEscalationOutcome partOutcome = engine.EvaluateAndEscalate(10, "app", "dbo", "events", partitionId: 0);
        Assert.Equal(EscalationStatus.Escalated, partOutcome.Status);
        Assert.Equal(LockGranularity.Partition, partOutcome.TargetGranularity);
        Assert.Equal(HierarchyLockMode.Shared, partOutcome.TargetMode);
        Assert.Equal(3, partOutcome.FineLocksReleased);
        Assert.Equal(384, partOutcome.EstimatedBytesReclaimed);
        Assert.Equal(
            HierarchyLockMode.Shared,
            hierarchy.GetEffectiveMode(10, HierarchyNodeKey.ForPartition("app", "dbo", "events", 0)));

        engine.SetTableSetting("app", "dbo", "audit", TableEscalationSetting.Disable);
        LockEscalationOutcome disabledOutcome = engine.EvaluateAndEscalate(10, "app", "dbo", "audit");
        Assert.Equal(EscalationStatus.DisabledForTable, disabledOutcome.Status);

        HierarchyNodeKey blockerRow = HierarchyNodeKey.ForRow("app", "dbo", "accounts", pageId: 0, rowId: 99);
        Assert.True(hierarchy.TryAcquire(21, blockerRow, HierarchyLockMode.Shared, out _));

        for (long row = 1; row <= 4; row++)
        {
            Assert.True(hierarchy.TryAcquire(
                20,
                HierarchyNodeKey.ForRow("app", "dbo", "accounts", pageId: 1, rowId: row),
                HierarchyLockMode.Exclusive,
                out _));
        }

        LockEscalationOutcome blocked = engine.EvaluateAndEscalate(20, "app", "dbo", "accounts");
        Assert.Equal(EscalationStatus.BlockedByConflict, blocked.Status);
        Assert.Contains(21L, blocked.BlockingTransactions);

        Assert.Equal(EscalationStatus.InCooldown, engine.EvaluateAndEscalate(20, "app", "dbo", "accounts").Status);
        Assert.Equal(EscalationStatus.InCooldown, engine.EvaluateAndEscalate(20, "app", "dbo", "accounts").Status);

        Assert.Equal(5, hierarchy.ReleaseAll(21));
        LockEscalationOutcome succeeded = engine.EvaluateAndEscalate(20, "app", "dbo", "accounts");
        Assert.Equal(EscalationStatus.Escalated, succeeded.Status);
        Assert.Equal(LockGranularity.Table, succeeded.TargetGranularity);
        Assert.Equal(HierarchyLockMode.Exclusive, succeeded.TargetMode);
        Assert.Equal(4, succeeded.FineLocksReleased);

        EscalationTelemetrySnapshot telemetry = engine.GetTelemetry();
        Assert.Equal(6, telemetry.TotalEvaluations);
        Assert.Equal(2, telemetry.SuccessfulEscalations);
        Assert.Equal(1, telemetry.BlockedByConflictCount);
        Assert.Equal(2, telemetry.SkippedCooldownCount);
        Assert.Equal(1, telemetry.SkippedDisabledCount);
        Assert.Equal(7, telemetry.TotalFineLocksCollapsed);

        Assert.Throws<ArgumentOutOfRangeException>(
            () => { _ = new LockEscalationEngine(hierarchy, new LockEscalationConfig(TableLockThreshold: 1)); });
    }

    [Fact]
    public void LockWaitQueueMonitor_EnforcesUpgradePriorityFairnessTimeoutsAndTelemetry()
    {
        LockWaitQueueMonitor monitor = new();
        string res = "strata.public.accounts:R42";

        LockWaitRequest w1 = monitor.Enqueue(1, res, WaitRequestMode.Shared, currentTimeMs: 100, timeoutMs: 200);
        LockWaitRequest w2 = monitor.Enqueue(2, res, WaitRequestMode.Exclusive, currentTimeMs: 110, timeoutMs: 200);
        LockWaitRequest w3 = monitor.Enqueue(3, res, WaitRequestMode.Shared, currentTimeMs: 120, timeoutMs: 500);
        LockWaitRequest u4 = monitor.Enqueue(4, res, WaitRequestMode.Exclusive, currentTimeMs: 130, timeoutMs: 500, isUpgradeConversion: true);

        Assert.Equal(4, monitor.ActiveWaiterCount);
        Assert.False(monitor.CanBypassQueue(res, isUpgradeConversion: false));

        ResourceWaitSnapshot snap = monitor.GetResourceSnapshot(res, currentTimeMs: 150);
        Assert.Equal(4, snap.WaitingCount);
        Assert.Equal(1, snap.UpgradeWaiterCount);
        Assert.Equal(50, snap.OldestWaitDurationMs);
        Assert.Equal(u4.TransactionId, snap.OrderedQueue[0].TransactionId);
        Assert.Equal(w1.TransactionId, snap.OrderedQueue[1].TransactionId);

        StrataStorageException dupEx = Assert.Throws<StrataStorageException>(
            () => { _ = monitor.Enqueue(4, res, WaitRequestMode.Exclusive, currentTimeMs: 155, timeoutMs: 100); });
        Assert.Equal("ST8121", dupEx.Code);

        IReadOnlyList<LockWaitRequest> grantedHead = monitor.GrantCompatibleHeadWaiters(
            res,
            static (txId, _) => txId == 4 || txId == 1,
            currentTimeMs: 180);
        Assert.Equal(2, grantedHead.Count);
        Assert.Equal(WaitRequestStatus.Granted, grantedHead[0].Status);
        Assert.Equal(4L, grantedHead[0].TransactionId);
        Assert.Equal(1L, grantedHead[1].TransactionId);

        IReadOnlyList<StarvationAlert> alerts = monitor.DetectStarvingWaiters(currentTimeMs: 260, starvationThresholdMs: 145);
        Assert.Single(alerts);
        Assert.Equal(2L, alerts[0].TransactionId);
        Assert.Equal(0, alerts[0].QueuePosition);

        IReadOnlyList<LockWaitRequest> expired = monitor.ExpireTimedOutWaiters(currentTimeMs: 320);
        Assert.Single(expired);
        Assert.Equal(2L, expired[0].TransactionId);
        Assert.Equal(WaitRequestStatus.TimedOut, expired[0].Status);

        IReadOnlyList<ResourceWaitSnapshot> hotspots = monitor.DetectHotspots(minWaitingCount: 1, minOldestWaitMs: 150, currentTimeMs: 320);
        Assert.Single(hotspots);
        Assert.Equal(res, hotspots[0].ResourceKey);

        Assert.True(monitor.CancelWaiter(3, res, currentTimeMs: 330));
        Assert.Empty(monitor.CancelAllForTransaction(3, currentTimeMs: 335));
        Assert.Equal(0, monitor.ActiveWaiterCount);

        GlobalWaitQueueReport report = monitor.GetGlobalReport(currentTimeMs: 340);
        Assert.Equal(4, report.TotalEnqueued);
        Assert.Equal(2, report.TotalGranted);
        Assert.Equal(1, report.TotalTimedOut);
        Assert.Equal(1, report.TotalCancelled);
        Assert.Equal(res, report.HottestResourceKey);
        Assert.True(report.MaxCompletedWaitMs >= 210);
        Assert.True(report.AverageCompletedWaitMs > 0.0);

        Assert.Throws<ArgumentOutOfRangeException>(
            () => { _ = monitor.Enqueue(0, res, WaitRequestMode.Shared, 100, 50); });
        Assert.Throws<ArgumentException>(
            () => { _ = monitor.Enqueue(9, "  ", WaitRequestMode.Shared, 100, 50); });
    }
}
