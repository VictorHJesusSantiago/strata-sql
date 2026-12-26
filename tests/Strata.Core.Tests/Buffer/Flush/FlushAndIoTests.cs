using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Buffer.Flush;
using Strata.Core.Storage;
using Xunit;

namespace Strata.Core.Tests.Buffer.Flush;

public sealed class FlushAndIoTests
{
    [Fact]
    public void DirtyPageWatermarkController_HysteresisPreventsZoneOscillationAndComputesRates()
    {
        DirtyPageWatermarkController controller = new(
            totalFrames: 100,
            lowRatio: 0.25,
            highRatio: 0.60,
            criticalRatio: 0.85,
            hysteresisBand: 0.05,
            maxWalLsnLag: 5_000,
            ewmaAlpha: 0.50);

        Assert.Equal(25, controller.LowFrameThreshold);
        Assert.Equal(60, controller.HighFrameThreshold);
        Assert.Equal(85, controller.CriticalFrameThreshold);

        WatermarkEvaluation normal = controller.Evaluate(
            dirtyFrames: 20,
            currentWalLsn: 1_000,
            oldestDirtyLsn: 800,
            elapsedTicks: 1.0,
            newlyDirtiedPages: 10,
            flushedPages: 4);
        Assert.Equal(WatermarkZone.Normal, normal.Zone);
        Assert.Equal(0, normal.RecommendedFlushPages);
        Assert.False(normal.RequiresForegroundThrottle);

        WatermarkEvaluation low = controller.Evaluate(
            dirtyFrames: 26,
            currentWalLsn: 1_500,
            oldestDirtyLsn: 900,
            elapsedTicks: 1.0,
            newlyDirtiedPages: 8,
            flushedPages: 2);
        Assert.Equal(WatermarkZone.Low, low.Zone);
        Assert.True(low.RecommendedFlushPages > 0);

        WatermarkEvaluation heldInLow = controller.Evaluate(
            dirtyFrames: 21,
            currentWalLsn: 1_600,
            oldestDirtyLsn: 900,
            elapsedTicks: 1.0,
            newlyDirtiedPages: 2,
            flushedPages: 7);
        Assert.Equal(WatermarkZone.Low, heldInLow.Zone);

        WatermarkEvaluation droppedToNormal = controller.Evaluate(
            dirtyFrames: 19,
            currentWalLsn: 1_650,
            oldestDirtyLsn: 900,
            elapsedTicks: 1.0,
            newlyDirtiedPages: 0,
            flushedPages: 2);
        Assert.Equal(WatermarkZone.Normal, droppedToNormal.Zone);

        WatermarkEvaluation high = controller.Evaluate(
            dirtyFrames: 65,
            currentWalLsn: 3_000,
            oldestDirtyLsn: 1_200,
            elapsedTicks: 1.0,
            newlyDirtiedPages: 20,
            flushedPages: 4);
        Assert.Equal(WatermarkZone.High, high.Zone);
        Assert.False(high.RequiresForegroundThrottle);

        WatermarkEvaluation critical = controller.Evaluate(
            dirtyFrames: 88,
            currentWalLsn: 9_500,
            oldestDirtyLsn: 1_200,
            elapsedTicks: 1.0,
            newlyDirtiedPages: 25,
            flushedPages: 2);
        Assert.Equal(WatermarkZone.Critical, critical.Zone);
        Assert.True(critical.RequiresForegroundThrottle);
        Assert.True(critical.RequiresUrgentCheckpoint);
        Assert.InRange(critical.DirtyRatePagesPerTick, 10.0, 25.0);
        Assert.True(controller.PeakDirtyRatio >= 0.88);
        Assert.Equal(4L, controller.ZoneTransitionCount);
    }

    [Fact]
    public void DirtyPageWatermarkController_WalLagThresholdUpdatesAndValidationErrors()
    {
        DirtyPageWatermarkController controller = new(
            totalFrames: 40,
            lowRatio: 0.25,
            highRatio: 0.55,
            criticalRatio: 0.80,
            hysteresisBand: 0.05,
            maxWalLsnLag: 1_000);

        WatermarkEvaluation walDriven = controller.Evaluate(
            dirtyFrames: 6,
            currentWalLsn: 2_500,
            oldestDirtyLsn: 1_000,
            elapsedTicks: 2.0,
            newlyDirtiedPages: 6,
            flushedPages: 0);
        Assert.Equal(WatermarkZone.Normal, walDriven.Zone);
        Assert.True(walDriven.RequiresUrgentCheckpoint);
        Assert.True(walDriven.RequiresForegroundThrottle);
        Assert.True(walDriven.RecommendedFlushPages > 0);

        Assert.True(controller.ShouldStallForegroundWriter(dirtyFrames: 32, currentWalLsn: 2_000, oldestDirtyLsn: 1_900));
        Assert.True(controller.ShouldStallForegroundWriter(dirtyFrames: 5, currentWalLsn: 2_300, oldestDirtyLsn: 1_000));
        Assert.False(controller.ShouldStallForegroundWriter(dirtyFrames: 0, currentWalLsn: 5_000, oldestDirtyLsn: 5_000));
        Assert.Equal(16, controller.ComputeTargetPagesToClean(dirtyFrames: 26, targetDirtyRatio: 0.25));

        controller.UpdateWatermarks(0.20, 0.50, 0.75);
        Assert.Equal(8, controller.LowFrameThreshold);
        controller.ResetTelemetry();
        Assert.Equal(0L, controller.EvaluationCount);
        Assert.Equal(WatermarkZone.Normal, controller.CurrentZone);

        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new DirtyPageWatermarkController(0); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new DirtyPageWatermarkController(10, lowRatio: double.NaN); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new DirtyPageWatermarkController(10, lowRatio: 0.6, highRatio: 0.5); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new DirtyPageWatermarkController(10, hysteresisBand: 0.4); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = controller.Evaluate(50, 100, 50); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = controller.Evaluate(5, 100, 200); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = controller.Evaluate(5, 100, 50, elapsedTicks: 0.0); });
    }

    [Fact]
    public void BackgroundFlushPlanner_PreservesRecLsnAndPlansByFlushReason()
    {
        BackgroundFlushPlanner planner = new(maxBatchSize: 10, lsnAgeWeight: 0.6, coldnessWeight: 0.4);

        planner.MarkDirty(new PageId(10), lsn: 100, currentTick: 50);
        planner.MarkDirty(new PageId(10), lsn: 450, currentTick: 90);
        planner.MarkDirty(new PageId(20), lsn: 200, currentTick: 10);
        planner.MarkDirty(new PageId(30), lsn: 300, currentTick: 40, isPinned: true);
        planner.MarkDirty(new PageId(40), lsn: 150, currentTick: 30);
        planner.MarkFlushInFlight(new PageId(40), inFlight: true);

        Assert.Equal((long?)100L, planner.GetOldestRecLsn());
        Assert.True(planner.TryGetEntry(new PageId(10), out DirtyPageEntry? entry10));
        Assert.NotNull(entry10);
        Assert.Equal(100L, entry10.RecLsn);
        Assert.Equal(450L, entry10.LastModifiedLsn);

        FlushBatchPlan checkpointPlan = planner.PlanFlushBatch(
            requestedPages: 1,
            FlushReason.CheckpointAdvance,
            currentWalLsn: 500,
            currentTick: 100);
        Assert.Single(checkpointPlan.Candidates);
        Assert.Equal(10, checkpointPlan.Candidates[0].PageId.Value);
        Assert.Equal(150L, checkpointPlan.ProjectedNewOldestRecLsn);
        Assert.Equal(1, checkpointPlan.SkippedPinnedCount);
        Assert.Equal(1, checkpointPlan.SkippedInFlightCount);

        FlushBatchPlan evictionPlan = planner.PlanFlushBatch(
            requestedPages: 2,
            FlushReason.EvictionRelief,
            currentWalLsn: 500,
            currentTick: 100);
        Assert.Equal(2, evictionPlan.Candidates.Count);
        Assert.Equal(20, evictionPlan.Candidates[0].PageId.Value);
        Assert.Equal(10, evictionPlan.Candidates[1].PageId.Value);

        Assert.False(planner.MarkFlushed(new PageId(10), flushedThroughLsn: 250));
        Assert.True(planner.TryGetEntry(new PageId(10), out DirtyPageEntry? reDirtied));
        Assert.NotNull(reDirtied);
        Assert.Equal(251L, reDirtied.RecLsn);

        Assert.True(planner.MarkFlushed(new PageId(10), flushedThroughLsn: 450));
        Assert.False(planner.TryGetEntry(new PageId(10), out _));

        IReadOnlyList<DirtyPageEntry> snapshot = planner.GetDirtySnapshotSortedByRecLsn();
        Assert.Equal(3, snapshot.Count);
        Assert.Equal(150L, snapshot[0].RecLsn);
        Assert.Equal(200L, snapshot[1].RecLsn);
        Assert.Equal(300L, snapshot[2].RecLsn);
    }

    [Fact]
    public void BackgroundFlushPlanner_HandlesEmptyWeightsValidationAndPartialAccess()
    {
        BackgroundFlushPlanner planner = new(maxBatchSize: 2, lsnAgeWeight: 0.7, coldnessWeight: 0.3);
        planner.MarkDirty(new PageId(5), lsn: 10, currentTick: 1, priorityWeight: 1);
        planner.MarkDirty(new PageId(6), lsn: 12, currentTick: 2, priorityWeight: 4);
        planner.MarkDirty(new PageId(7), lsn: 14, currentTick: 3, priorityWeight: 1);

        Assert.True(planner.UpdatePageAccess(new PageId(5), currentTick: 20, isPinned: false));
        Assert.False(planner.UpdatePageAccess(new PageId(999), currentTick: 20, isPinned: false));
        Assert.False(planner.MarkFlushInFlight(new PageId(999), true));
        Assert.False(planner.MarkFlushed(new PageId(999), 100));

        FlushBatchPlan pressurePlan = planner.PlanFlushBatch(
            requestedPages: 5,
            FlushReason.WatermarkPressure,
            currentWalLsn: 100,
            currentTick: 50);
        Assert.Equal(2, pressurePlan.Candidates.Count);
        Assert.Equal(6, pressurePlan.Candidates[0].PageId.Value);

        planner.Clear();
        Assert.Equal(0, planner.DirtyCount);
        Assert.Null(planner.GetOldestRecLsn());

        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new BackgroundFlushPlanner(0); });
        Assert.Throws<ArgumentException>(() => { _ = new BackgroundFlushPlanner(4, 0.0, 0.0); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { planner.MarkDirty(PageId.Invalid, 10, 1); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { planner.MarkDirty(new PageId(1), 0, 1); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = planner.PlanFlushBatch(-1, FlushReason.Periodic, 10, 10); });
    }

    [Fact]
    public void WriteCoalescingBatcher_CoalescesWithGapToleranceExtentAlignmentAndDrain()
    {
        WriteCoalescingBatcher batcher = new(
            maxPagesPerRun: 4,
            maxGapPages: 1,
            extentAlignmentPages: 8,
            defaultPageSize: 4096);

        batcher.Enqueue(new PageId(5), recLsn: 400);
        batcher.Enqueue(new PageId(5), recLsn: 250, payloadBytes: 2048);
        batcher.Enqueue(new PageId(7), recLsn: 300);
        batcher.Enqueue(new PageId(8), recLsn: 150);
        batcher.Enqueue(new PageId(9), recLsn: 180);
        batcher.Enqueue(new PageId(10), recLsn: 210);
        batcher.Enqueue(new PageId(11), recLsn: 220);

        Assert.Equal(6, batcher.PendingCount);
        Assert.True(batcher.Contains(new PageId(5)));

        CoalescingReport orderedByLsn = batcher.BuildBatches(
            WriteBatchOrder.OldestRecLsnFirst,
            maxRuns: 1,
            drainSelected: true);

        Assert.Single(orderedByLsn.Runs);
        CoalescedWriteRun firstRun = orderedByLsn.Runs[0];
        Assert.Equal(8, firstRun.StartPageId);
        Assert.Equal(4, firstRun.PageCount);
        Assert.Equal(150L, firstRun.MinRecLsn);
        Assert.Equal(220L, firstRun.MaxRecLsn);
        Assert.Equal(2, batcher.PendingCount);

        CoalescingReport remaining = batcher.BuildBatches(WriteBatchOrder.PhysicalAscending);
        Assert.Single(remaining.Runs);
        CoalescedWriteRun bridgedRun = remaining.Runs[0];
        Assert.Equal(5, bridgedRun.StartPageId);
        Assert.Equal(2, bridgedRun.PageCount);
        Assert.Equal(3, bridgedRun.SpanPages);
        Assert.Equal(1, bridgedRun.GapPageCount);
        Assert.Equal(6, bridgedRun.GapPages[0].Value);
        Assert.Equal(250L, bridgedRun.MinRecLsn);
        Assert.Equal(6144L, bridgedRun.TotalPayloadBytes);
    }

    [Fact]
    public void WriteCoalescingBatcher_SupportsLargestRunOrderStaticHelperAndValidation()
    {
        WriteCoalescingBatcher batcher = new(maxPagesPerRun: 8, maxGapPages: 0);
        batcher.EnqueueRange(new[]
        {
            new PendingDirtyWrite(new PageId(1), 50, 4096),
            new PendingDirtyWrite(new PageId(10), 90, 4096),
            new PendingDirtyWrite(new PageId(11), 95, 4096),
            new PendingDirtyWrite(new PageId(12), 100, 4096)
        });

        CoalescingReport largestFirst = batcher.BuildBatches(WriteBatchOrder.LargestRunFirst);
        Assert.Equal(2, largestFirst.OutputIoCount);
        Assert.Equal(10, largestFirst.Runs[0].StartPageId);
        Assert.Equal(3, largestFirst.Runs[0].PageCount);
        Assert.Equal(2.0, largestFirst.CoalescingRatio, precision: 6);

        Assert.True(batcher.Remove(new PageId(1)));
        Assert.False(batcher.Remove(new PageId(1)));
        batcher.Clear();
        Assert.Empty(batcher.BuildBatches().Runs);

        CoalescingReport staticReport = WriteCoalescingBatcher.CoalescePages(
            new[] { new PageId(3), new PageId(1), new PageId(2), new PageId(20) },
            maxPagesPerRun: 4);
        Assert.Equal(2, staticReport.OutputIoCount);
        Assert.Equal(4, staticReport.InputPageCount);

        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new WriteCoalescingBatcher(0); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new WriteCoalescingBatcher(4, maxGapPages: -1); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { batcher.Enqueue(PageId.Invalid, 10); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { batcher.Enqueue(new PageId(1), -1); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = batcher.BuildBatches(maxRuns: 0); });
    }

    [Fact]
    public void ReadPrefetchQueue_PrioritizesPreemptsDeduplicatesAndCoalescesExtents()
    {
        ReadPrefetchQueue queue = new(capacity: 3, maxInFlight: 3, maxCoalescedReadPages: 2);
        HashSet<int> buffered = new() { 99 };

        Assert.Equal(
            PrefetchOutcome.RejectedAlreadyBuffered,
            queue.TryEnqueue(new PageId(99), streamId: 1, PrefetchPriority.IndexLookup, currentTick: 1, isAlreadyBuffered: p => buffered.Contains(p.Value)));

        Assert.Equal(
            PrefetchOutcome.Enqueued,
            queue.TryEnqueue(new PageId(10), streamId: 1, PrefetchPriority.Background, currentTick: 1));
        Assert.Equal(
            PrefetchOutcome.Enqueued,
            queue.TryEnqueue(new PageId(11), streamId: 1, PrefetchPriority.SequentialScan, currentTick: 2));
        Assert.Equal(
            PrefetchOutcome.Enqueued,
            queue.TryEnqueue(new PageId(12), streamId: 1, PrefetchPriority.SequentialScan, currentTick: 3));

        Assert.Equal(
            PrefetchOutcome.UpgradedPriority,
            queue.TryEnqueue(new PageId(11), streamId: 1, PrefetchPriority.IndexLookup, currentTick: 4));

        Assert.Equal(
            PrefetchOutcome.RejectedCapacityFull,
            queue.TryEnqueue(new PageId(50), streamId: 2, PrefetchPriority.Background, currentTick: 5));

        Assert.Equal(
            PrefetchOutcome.Enqueued,
            queue.TryEnqueue(new PageId(13), streamId: 2, PrefetchPriority.CriticalRecovery, currentTick: 6));
        Assert.False(queue.IsPending(new PageId(10)));

        IReadOnlyList<PrefetchExtentBatch> extents = queue.DequeueCoalescedExtents(maxPages: 3, currentTick: 7);
        Assert.Equal(2, extents.Count);
        Assert.Equal(new[] { 11, 12 }, extents[0].Pages.Select(static p => p.Value).ToArray());
        Assert.Equal(PrefetchPriority.IndexLookup, extents[0].MaxPriority);
        Assert.Equal(new[] { 13 }, extents[1].Pages.Select(static p => p.Value).ToArray());
        Assert.True(queue.IsInFlight(new PageId(11)));

        Assert.Equal(
            PrefetchOutcome.RejectedDuplicateInFlight,
            queue.TryEnqueue(new PageId(11), streamId: 1, PrefetchPriority.CriticalRecovery, currentTick: 8));

        Assert.True(queue.MarkCompleted(new PageId(11)));
        Assert.False(queue.MarkCompleted(new PageId(11)));

        PrefetchQueueSnapshot snap = queue.GetSnapshot();
        Assert.Equal(0, snap.PendingCount);
        Assert.Equal(2, snap.InFlightCount);
        Assert.Equal(1L, snap.TotalPreempted);
        Assert.Equal(1L, snap.TotalDroppedFull);
        Assert.Equal(1L, snap.TotalCompleted);
    }

    [Fact]
    public void ReadPrefetchQueue_ExpiresDeadlinesCancelsStreamsAndValidatesArgs()
    {
        ReadPrefetchQueue queue = new(capacity: 10, maxInFlight: 2, maxCoalescedReadPages: 4);

        queue.TryEnqueue(new PageId(1), streamId: 7, PrefetchPriority.SequentialScan, currentTick: 10, deadlineTick: 15);
        queue.TryEnqueue(new PageId(2), streamId: 7, PrefetchPriority.SequentialScan, currentTick: 10, deadlineTick: 30);
        queue.TryEnqueue(new PageId(3), streamId: 8, PrefetchPriority.IndexLookup, currentTick: 10, deadlineTick: 50);

        int expired = queue.ExpireStale(currentTick: 20);
        Assert.Equal(1, expired);
        Assert.False(queue.IsPending(new PageId(1)));

        Assert.Equal(1, queue.CancelStream(7));
        Assert.True(queue.CancelPage(new PageId(3)));
        Assert.False(queue.CancelPage(new PageId(3)));
        Assert.Empty(queue.DequeueBatch(5, currentTick: 21));

        queue.TryEnqueue(new PageId(4), streamId: 1, PrefetchPriority.Background, currentTick: 22);
        Assert.Equal(1, queue.ClearPending());
        Assert.Equal(0, queue.PendingCount);

        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new ReadPrefetchQueue(0); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new ReadPrefetchQueue(10, 0); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = queue.TryEnqueue(PageId.Invalid, 1, PrefetchPriority.Background, 0); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = queue.TryEnqueue(new PageId(5), 1, PrefetchPriority.Background, 20, deadlineTick: 10); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = queue.DequeueBatch(-1, 0); });
    }

    [Fact]
    public void IoThrottleController_EnforcesReserveFloorRefillAndWaitCalculation()
    {
        IoThrottleController throttle = new(
            baseBytesPerSec: 1_000.0,
            minBytesPerSec: 200.0,
            maxBytesPerSec: 4_000.0,
            burstBytes: 1_000.0,
            baseIops: 100.0,
            minIops: 20.0,
            maxIops: 400.0,
            burstIops: 100.0,
            backgroundReserveRatio: 0.20,
            targetLatencyMicros: 1_000,
            criticalLatencyMicros: 5_000);

        IoThrottleDecision bgOk = throttle.TryAcquire(IoWorkloadClass.BackgroundFlush, 700, 10, currentTimeMs: 0);
        Assert.True(bgOk.Allowed);
        Assert.Equal(700, bgOk.GrantedBytes);

        IoThrottleDecision bgBlocked = throttle.TryAcquire(IoWorkloadClass.BackgroundFlush, 150, 5, currentTimeMs: 0);
        Assert.False(bgBlocked.Allowed);
        Assert.Equal(50L, bgBlocked.WaitMs);

        IoThrottleDecision fgOk = throttle.TryAcquire(IoWorkloadClass.ForegroundRead, 250, 10, currentTimeMs: 0);
        Assert.True(fgOk.Allowed);

        IoThrottleDecision afterRefill = throttle.TryAcquire(IoWorkloadClass.BackgroundFlush, 150, 5, currentTimeMs: 300);
        Assert.True(afterRefill.Allowed);

        int partialUnits = throttle.AcquireUpTo(IoWorkloadClass.PrefetchRead, maxUnits: 10, bytesPerUnit: 100, currentTimeMs: 300);
        Assert.Equal(0, partialUnits);

        int refilledUnits = throttle.AcquireUpTo(IoWorkloadClass.PrefetchRead, maxUnits: 10, bytesPerUnit: 100, currentTimeMs: 1_300);
        Assert.Equal(8, refilledUnits);
    }

    [Fact]
    public void IoThrottleController_AdaptsRatesWithAimdAndRejectsInvalidInputs()
    {
        IoThrottleController throttle = new(
            baseBytesPerSec: 10_000.0,
            minBytesPerSec: 2_000.0,
            maxBytesPerSec: 20_000.0,
            burstBytes: 5_000.0,
            baseIops: 500.0,
            minIops: 100.0,
            maxIops: 1_000.0,
            burstIops: 250.0,
            backgroundReserveRatio: 0.10,
            targetLatencyMicros: 2_000,
            criticalLatencyMicros: 8_000);

        throttle.RecordObservedLatency(latencyMicros: 12_000, currentTimeMs: 100);
        IoThrottleStats afterCritical = throttle.GetStats(currentTimeMs: 100);
        Assert.Equal(5_000.0, afterCritical.CurrentBytesPerSec, precision: 2);
        Assert.Equal(250.0, afterCritical.CurrentIops, precision: 2);
        Assert.Equal(1, afterCritical.ScaleDownEvents);

        for (int i = 1; i <= 16; i++)
        {
            throttle.RecordObservedLatency(latencyMicros: 200, currentTimeMs: 100 + (i * 100L));
        }
        IoThrottleStats recovered = throttle.GetStats(currentTimeMs: 1_700);
        Assert.True(recovered.CurrentBytesPerSec > 5_000.0);
        Assert.True(recovered.ScaleUpEvents >= 1);

        throttle.SetManualThrottleFactor(0.5);
        Assert.Equal(0.5, throttle.GetStats(currentTimeMs: 1_700).ManualThrottleFactor, precision: 4);

        throttle.ResetToBaseline(currentTimeMs: 1_800);
        Assert.Equal(10_000.0, throttle.CurrentBytesPerSec, precision: 2);
        Assert.Equal(500.0, throttle.CurrentIops, precision: 2);

        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new IoThrottleController(baseBytesPerSec: 100, minBytesPerSec: 500); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new IoThrottleController(backgroundReserveRatio: 0.95); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { throttle.SetManualThrottleFactor(0.01); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = throttle.TryAcquire(IoWorkloadClass.ForegroundRead, 6_000, 1, 1_800); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = throttle.GetStats(currentTimeMs: 1_750); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { throttle.RecordObservedLatency(-1, 1_800); });
    }
}
