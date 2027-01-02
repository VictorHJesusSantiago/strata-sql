using System;
using System.Collections.Generic;
using Strata.Core.Maintenance.Vacuum;
using Xunit;

namespace Strata.Core.Tests.Maintenance.Vacuum;

public sealed class VacuumEngineTests
{
    [Fact]
    public void DeadTupleReclaimer_ReclaimsOldDeadTuplesAndTruncatesTrailingEmptyPages()
    {
        var vm = new VisibilityMapTracker();
        var reclaimer = new DeadTupleReclaimer();

        reclaimer.RegisterTuple("orders", 0, 1, 10, 128);
        reclaimer.RegisterTuple("orders", 0, 2, 11, 256);
        reclaimer.MarkDeleted("orders", 0, 2, 20);
        reclaimer.RegisterTuple("orders", 1, 1, 12, 512);
        reclaimer.MarkDeleted("orders", 1, 1, 25);

        vm.EnsurePage("orders", 0);
        vm.EnsurePage("orders", 1);

        var result = reclaimer.Reclaim("orders", horizonXid: 30, visibilityMap: vm);

        Assert.Equal(2, result.PagesScanned);
        Assert.Equal(0, result.PagesSkippedAllVisible);
        Assert.Equal(2, result.DeadTuplesRemoved);
        Assert.Equal(768, result.BytesReclaimed);
        Assert.Equal(1, result.TruncatedPages);
        Assert.Equal(1, result.RemainingLiveTuples);
        Assert.Equal(new[] { new TuplePointer(0, 2), new TuplePointer(1, 1) }, result.RemovedPointers);
        Assert.True(vm.IsAllVisible("orders", 0));
        Assert.Equal(1, vm.GetSummary("orders").TotalPages);
    }

    [Fact]
    public void DeadTupleReclaimer_SkipsAllVisiblePagesAndPreservesRecentDeletes()
    {
        var vm = new VisibilityMapTracker();
        var reclaimer = new DeadTupleReclaimer();

        reclaimer.RegisterTuple("users", 0, 1, 5, 64);
        vm.SetAllVisible("users", 0, allFrozen: true);

        reclaimer.RegisterTuple("users", 1, 1, 5, 64);
        reclaimer.MarkDeleted("users", 1, 1, 100);

        var result = reclaimer.Reclaim("users", horizonXid: 50, visibilityMap: vm);

        Assert.Equal(1, result.PagesSkippedAllVisible);
        Assert.Equal(1, result.PagesScanned);
        Assert.Equal(0, result.DeadTuplesRemoved);
        Assert.Equal(1, reclaimer.GetDeadTupleCount("users"));
        Assert.Equal(64, reclaimer.GetEstimatedDeadBytes("users"));
    }

    [Fact]
    public void DeadTupleReclaimer_FreezeOldTuplesAndErrorPaths()
    {
        var reclaimer = new DeadTupleReclaimer();
        reclaimer.RegisterTuple("items", 0, 1, 10, 100);
        reclaimer.RegisterTuple("items", 0, 2, 50, 100);

        int frozen = reclaimer.FreezeOldTuples("items", 30);
        Assert.Equal(1, frozen);
        Assert.True(reclaimer.GetTuplesOnPage("items", 0)[0].IsFrozen);
        Assert.Equal(FreezeXidWraparoundGuard.FrozenXid, reclaimer.GetTuplesOnPage("items", 0)[0].CreateXid);

        Assert.Throws<InvalidOperationException>(() => reclaimer.RegisterTuple("items", 0, 1, 12, 100));
        Assert.Throws<KeyNotFoundException>(() => reclaimer.MarkDeleted("items", 9, 9, 40));
        Assert.Throws<ArgumentException>(() => reclaimer.RegisterTuple(" ", 0, 3, 10, 100));
        Assert.Throws<ArgumentOutOfRangeException>(() => reclaimer.MarkDeleted("items", 0, 2, 0));

        reclaimer.MarkDeleted("items", 0, 2, 60);
        Assert.Throws<InvalidOperationException>(() => reclaimer.MarkDeleted("items", 0, 2, 61));
    }

    [Fact]
    public void VisibilityMapTracker_ManagesBitsSummariesAndTruncation()
    {
        var vm = new VisibilityMapTracker();
        vm.EnsurePage("events", 0);
        vm.SetAllFrozen("events", 1);
        vm.SetAllVisible("events", 2, allFrozen: false);
        vm.EnsurePage("events", 3);

        Assert.True(vm.IsAllVisible("events", 1));
        Assert.True(vm.IsAllFrozen("events", 1));
        Assert.True(vm.IsAllVisible("events", 2));
        Assert.False(vm.IsAllFrozen("events", 2));
        Assert.Equal(new[] { 0, 3 }, vm.GetDirtyPages("events"));
        Assert.Equal(new[] { 0, 2, 3 }, vm.GetUnfrozenPages("events"));

        var summary = vm.GetSummary("events");
        Assert.Equal(4, summary.TotalPages);
        Assert.Equal(2, summary.AllVisiblePages);
        Assert.Equal(1, summary.AllFrozenPages);
        Assert.Equal(0.5, summary.AllVisibleRatio);
        Assert.Equal(0.25, summary.AllFrozenRatio);

        vm.ClearAllFrozen("events", 1);
        Assert.True(vm.IsAllVisible("events", 1));
        Assert.False(vm.IsAllFrozen("events", 1));

        vm.ClearBits("events", 2);
        Assert.Equal(PageVisibilityFlags.None, vm.GetFlags("events", 2));

        int removed = vm.TruncateRelation("events", 2);
        Assert.Equal(2, removed);
        Assert.Equal(new[] { "events" }, vm.GetTrackedRelations());
    }

    [Fact]
    public void AutoVacuumScheduler_PrioritizesAntiWraparoundAndRespectsWorkerLimit()
    {
        var now = new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        var policy = new AutoVacuumPolicy(
            ScaleFactor: 0.1,
            BaseThreshold: 10,
            AnalyzeScaleFactor: 0.1,
            AnalyzeBaseThreshold: 10,
            MaxConcurrentWorkers: 1,
            FreezeAgeTrigger: 100,
            AntiWraparoundAge: 200);
        var scheduler = new AutoVacuumScheduler(policy);

        scheduler.UpdateStats(new RelationVacuumStats("hot_table", 100, 50, 20, 10, 990, null, null));
        scheduler.UpdateStats(new RelationVacuumStats("old_table", 100, 0, 0, 5, 700, null, null));
        scheduler.UpdateStats(new RelationVacuumStats("clean_table", 100, 5, 5, 2, 995, null, null));

        var pending = scheduler.EvaluatePendingTasks(currentXid: 1000, now);
        Assert.Equal(2, pending.Count);
        Assert.Equal("old_table", pending[0].Relation);
        Assert.True(pending[0].NeedsAntiWraparound);
        Assert.Equal("hot_table", pending[1].Relation);

        Assert.True(scheduler.TryAcquireNextTask(1000, now, out var acquired));
        Assert.NotNull(acquired);
        Assert.Equal("old_table", acquired.Relation);
        Assert.Equal(1, scheduler.ActiveWorkerCount);
        Assert.False(scheduler.TryAcquireNextTask(1000, now, out _));

        scheduler.CompleteTask("old_table", now.AddMinutes(1), vacuumed: true, analyzed: true, newOldestUnfrozenXid: 999);
        Assert.Equal(0, scheduler.ActiveWorkerCount);
        Assert.Equal(999u, scheduler.GetStats("old_table")?.OldestUnfrozenXid);
        Assert.Throws<InvalidOperationException>(() => scheduler.CompleteTask("old_table", now, true, true));
    }

    [Fact]
    public void FreezeXidWraparoundGuard_Handles32BitWraparoundAndEmergencyBlocks()
    {
        uint nearMax = uint.MaxValue - 5;
        uint wrapped = FreezeXidWraparoundGuard.AdvanceXid(nearMax, 10);
        Assert.Equal(7u, wrapped);
        Assert.Equal(10u, FreezeXidWraparoundGuard.ComputeAge(nearMax, wrapped));
        Assert.True(FreezeXidWraparoundGuard.IsXidOlder(nearMax, wrapped));
        Assert.True(FreezeXidWraparoundGuard.IsXidOlder(FreezeXidWraparoundGuard.FrozenXid, wrapped));

        var guard = new FreezeXidWraparoundGuard(warningThreshold: 100, criticalThreshold: 200, emergencyThreshold: 300);
        guard.RecordRelationXid("ledger", 100);
        guard.RecordRelationXid("audit", 350);

        Assert.Equal(WraparoundRiskLevel.Emergency, guard.EvaluateRelation("ledger", 450).RiskLevel);
        Assert.Equal(WraparoundRiskLevel.Warning, guard.EvaluateRelation("audit", 450).RiskLevel);
        Assert.True(guard.ShouldBlockNewWrites(450));
        Assert.Equal(100u, guard.GetGlobalOldestXid(450));
        Assert.Single(guard.GetRelationsRequiringFreeze(450));
        Assert.Throws<InvalidOperationException>(() => guard.AssertWriteAllowed("ledger", 450));

        guard.MarkFrozen("ledger", 440);
        Assert.False(guard.ShouldBlockNewWrites(450));
        guard.AssertWriteAllowed("ledger", 450);
    }

    [Fact]
    public void VacuumProgressReporter_TracksLifecycleSubscribersAndHistory()
    {
        var reporter = new VacuumProgressReporter();
        var events = new List<VacuumProgressSnapshot>();
        using var sub = reporter.Subscribe(events.Add);

        var t0 = new DateTimeOffset(2026, 12, 26, 10, 0, 0, TimeSpan.Zero);
        string id = reporter.StartSession("invoices", heapBlksTotal: 100, maxDeadTuples: 5000, startedUtc: t0);

        reporter.ReportHeapScan(id, blksScanned: 50, deadTuplesFound: 1200, t0.AddSeconds(10));
        reporter.TransitionPhase(id, VacuumPhase.VacuumingIndexes, t0.AddSeconds(12));
        reporter.IncrementIndexVacuum(id, t0.AddSeconds(15));
        reporter.ReportHeapVacuum(id, blksVacuumed: 50, t0.AddSeconds(20));

        Assert.Throws<InvalidOperationException>(() =>
            reporter.TransitionPhase(id, VacuumPhase.ScanningHeap, t0.AddSeconds(21)));

        var done = reporter.CompleteSession(id, t0.AddSeconds(30));
        Assert.Equal(VacuumPhase.Completed, done.Phase);
        Assert.Equal(100.0, done.ProgressPercent);
        Assert.Equal(1, done.IndexVacuumCount);
        Assert.Empty(reporter.GetActiveSessions());
        Assert.Single(reporter.GetHistory("invoices"));
        Assert.True(events.Count >= 6);

        string abortedId = reporter.StartSession("logs", heapBlksTotal: 20, maxDeadTuples: 100, startedUtc: t0);
        var aborted = reporter.AbortSession(abortedId, "Lock timeout", t0.AddSeconds(5));
        Assert.Equal(VacuumPhase.Aborted, aborted.Phase);
        Assert.Equal("Lock timeout", aborted.ErrorMessage);
        Assert.Equal(1, reporter.PruneHistory(1));
        Assert.Single(reporter.GetHistory());
        Assert.Throws<KeyNotFoundException>(() => reporter.GetSnapshot("vac-missing"));
    }
}
