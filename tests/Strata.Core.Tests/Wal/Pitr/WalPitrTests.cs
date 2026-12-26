using System;
using System.Collections.Generic;
using System.Text;
using Strata.Core.Wal.Pitr;
using Xunit;

namespace Strata.Core.Tests.Wal.Pitr;

public sealed class WalPitrTests
{
    private static readonly DateTimeOffset BaseUtc = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void WalArchiveSegmentManager_SegmentNamingLifecycleIntegrityAndGapDetection()
    {
        string formatted = WalArchiveSegmentManager.FormatSegmentName(timelineId: 2, segmentSequence: 15);
        Assert.Equal("00000002000000000000000F", formatted);
        Assert.True(WalArchiveSegmentManager.TryParseSegmentName(formatted, out int parsedTl, out long parsedSeq));
        Assert.Equal(2, parsedTl);
        Assert.Equal(15L, parsedSeq);

        Assert.False(WalArchiveSegmentManager.TryParseSegmentName("000000000000000000000001", out _, out _));
        Assert.False(WalArchiveSegmentManager.TryParseSegmentName("SHORT", out _, out _));
        Assert.False(WalArchiveSegmentManager.TryParseSegmentName("ZZZZZZZZ0000000000000001", out _, out _));

        WalArchiveSegmentManager manager = new();
        byte[] seg0Bytes = Encoding.UTF8.GetBytes("wal-segment-0-payload");
        byte[] seg1Bytes = Encoding.UTF8.GetBytes("wal-segment-1-payload");
        byte[] seg3Bytes = Encoding.UTF8.GetBytes("wal-segment-3-payload");

        ArchivedWalSegment pending0 = manager.RegisterPendingSegment(
            timelineId: 1,
            segmentSequence: 0,
            startLsn: 100,
            endLsn: 200,
            sizeBytes: seg0Bytes.Length,
            sha256Hex: WalArchiveSegmentManager.ComputeSha256Hex(seg0Bytes),
            createdAtUtc: BaseUtc);
        Assert.Equal(ArchivedSegmentStatus.PendingArchive, pending0.Status);

        ArchivedWalSegment archived1 = manager.ArchiveSegmentWithPayload(
            timelineId: 1,
            segmentSequence: 1,
            startLsn: 200,
            endLsn: 300,
            payload: seg1Bytes,
            createdAtUtc: BaseUtc.AddMinutes(1),
            archivedAtUtc: BaseUtc.AddMinutes(2),
            markVerified: false);
        Assert.Equal(ArchivedSegmentStatus.Archived, archived1.Status);

        ArchivedWalSegment verified3 = manager.ArchiveSegmentWithPayload(
            timelineId: 1,
            segmentSequence: 3,
            startLsn: 400,
            endLsn: 500,
            payload: seg3Bytes,
            createdAtUtc: BaseUtc.AddMinutes(3),
            archivedAtUtc: BaseUtc.AddMinutes(4));
        Assert.Equal(ArchivedSegmentStatus.Verified, verified3.Status);

        Assert.Throws<InvalidOperationException>(() =>
        {
            _ = manager.GetContiguousRange(1, 100, 300);
        });

        ArchivedWalSegment nowArchived0 = manager.MarkSegmentArchived(pending0.SegmentName, BaseUtc.AddSeconds(30));
        Assert.Equal(ArchivedSegmentStatus.Archived, nowArchived0.Status);

        IReadOnlyList<ArchivedWalSegment> firstTwo = manager.GetContiguousRange(1, 100, 300);
        Assert.Equal(2, firstTwo.Count);
        Assert.Equal(100L, firstTwo[0].StartLsn);
        Assert.Equal(200L, firstTwo[1].StartLsn);

        Assert.True(manager.TryFindSegmentCoveringLsn(1, 100, out ArchivedWalSegment? hit100));
        Assert.NotNull(hit100);
        Assert.Equal(pending0.SegmentName, hit100.SegmentName);
        Assert.False(manager.TryFindSegmentCoveringLsn(1, 350, out _));

        IReadOnlyList<WalLsnGap> gaps = manager.FindGaps(1, 50, 550);
        Assert.Equal(3, gaps.Count);
        Assert.Equal(50L, gaps[0].GapStartLsn);
        Assert.Equal(100L, gaps[0].GapEndLsn);
        Assert.Equal(300L, gaps[1].GapStartLsn);
        Assert.Equal(400L, gaps[1].GapEndLsn);
        Assert.Equal((long?)2L, gaps[1].MissingSequenceStart);
        Assert.Equal((long?)2L, gaps[1].MissingSequenceEnd);
        Assert.Equal(500L, gaps[2].GapStartLsn);
        Assert.Equal(550L, gaps[2].GapEndLsn);

        Assert.Empty(manager.FindGaps(1, 200, 200));

        byte[] tampered = Encoding.UTF8.GetBytes("wal-segment-1-corrupt");
        Assert.False(manager.VerifySegmentPayload(archived1.SegmentName, tampered));
        Assert.True(manager.TryGetSegment(archived1.SegmentName, out ArchivedWalSegment? corrupted));
        Assert.NotNull(corrupted);
        Assert.Equal(ArchivedSegmentStatus.Corrupted, corrupted.Status);

        Assert.Throws<InvalidOperationException>(() =>
        {
            _ = manager.GetContiguousRange(1, 100, 300);
        });
        Assert.Throws<InvalidOperationException>(() =>
        {
            _ = manager.MarkSegmentArchived(archived1.SegmentName, BaseUtc.AddMinutes(5));
        });
    }

    [Fact]
    public void WalArchiveSegmentManager_RetentionHoldsAndSafePruningEnforceFloors()
    {
        WalArchiveSegmentManager manager = new();
        for (int i = 0; i < 5; i++)
        {
            byte[] payload = Encoding.UTF8.GetBytes($"seg-{i}");
            _ = manager.ArchiveSegmentWithPayload(
                timelineId: 1,
                segmentSequence: i,
                startLsn: 100 + (i * 100L),
                endLsn: 200 + (i * 100L),
                payload: payload,
                createdAtUtc: BaseUtc.AddMinutes(i * 10),
                archivedAtUtc: BaseUtc.AddMinutes((i * 10) + 1));
        }

        _ = manager.AddRetentionHold("base-backup-1", timelineId: 1, minRetainedLsn: 250, BaseUtc, "Active backup");
        _ = manager.AddRetentionHold("replica-standby", timelineId: 1, minRetainedLsn: 350, BaseUtc, "Standby lag");

        ArchivePruneResult firstPrune = manager.PruneSegments(
            timelineId: 1,
            upToExclusiveLsn: 450,
            asOfUtc: BaseUtc.AddHours(2),
            minRetentionAge: TimeSpan.FromMinutes(15),
            keepLatestSegments: 1);

        Assert.Equal(250L, firstPrune.EffectiveFloorLsn);
        Assert.Equal(1, firstPrune.PrunedCount);
        Assert.Equal(2, firstPrune.SkippedByHoldCount);
        Assert.Equal(4, manager.SegmentCount);

        Assert.True(manager.ReleaseRetentionHold("base-backup-1"));
        Assert.False(manager.ReleaseRetentionHold("non-existent-hold"));

        ArchivePruneResult ageBlocked = manager.PruneSegments(
            timelineId: 1,
            upToExclusiveLsn: 500,
            asOfUtc: BaseUtc.AddMinutes(35),
            minRetentionAge: TimeSpan.FromMinutes(10),
            keepLatestSegments: 1);
        Assert.Equal(350L, ageBlocked.EffectiveFloorLsn);
        Assert.Equal(1, ageBlocked.PrunedCount);

        Assert.True(manager.ReleaseRetentionHold("replica-standby"));
        ArchivePruneResult tailProtected = manager.PruneSegments(
            timelineId: 1,
            upToExclusiveLsn: 1_000,
            asOfUtc: BaseUtc.AddHours(5),
            keepLatestSegments: 1);
        Assert.Equal(2, tailProtected.PrunedCount);
        Assert.Equal(1, manager.SegmentCount);

        ArchiveInventorySummary summary = manager.GetSummary(1);
        Assert.Equal(1, summary.TotalSegments);
        Assert.Equal(1, summary.VerifiedCount);
        Assert.Equal((long?)500L, summary.EarliestStartLsn);
        Assert.Equal((long?)600L, summary.LatestEndLsn);

        byte[] duplicatePayload = Encoding.UTF8.GetBytes("dup");
        Assert.Throws<InvalidOperationException>(() =>
        {
            _ = manager.ArchiveSegmentWithPayload(1, 4, 500, 600, duplicatePayload, BaseUtc, BaseUtc);
        });
        Assert.Throws<InvalidOperationException>(() =>
        {
            _ = manager.ArchiveSegmentWithPayload(1, 5, 550, 650, duplicatePayload, BaseUtc, BaseUtc);
        });
        Assert.Throws<ArgumentException>(() =>
        {
            _ = manager.ArchiveSegment(1, 5, 600, 700, 16, "not-hex", BaseUtc, BaseUtc);
        });
    }

    [Fact]
    public void WalSegmentRotator_EnforcesCapacityRecordCountAndTimeoutTriggers()
    {
        WalRotationPolicy policy = new(
            segmentCapacityBytes: 512,
            maxRecordsPerSegment: 3,
            maxSegmentAge: TimeSpan.FromSeconds(30),
            recyclePoolMaxSegments: 2,
            recordHeaderOverheadBytes: 24);

        WalSegmentRotator rotator = new(policy, initialTimelineId: 1, initialSegmentSequence: 0, initialStartLsn: 100, BaseUtc);

        WalAppendResult r1 = rotator.AppendRecord(100, 100, BaseUtc.AddSeconds(1));
        Assert.False(r1.RotatedBeforeAppend);
        Assert.Equal(0L, r1.SegmentByteOffset);
        Assert.Equal(124, r1.RecordBytesConsumed);

        WalAppendResult r2 = rotator.AppendRecord(110, 100, BaseUtc.AddSeconds(2));
        Assert.False(r2.RotatedBeforeAppend);
        Assert.Equal(124L, r2.SegmentByteOffset);

        WalAppendResult r3 = rotator.AppendRecord(120, 100, BaseUtc.AddSeconds(3));
        Assert.False(r3.RotatedBeforeAppend);
        Assert.True(rotator.GetActiveUtilizationRatio() > 0.70);

        Assert.Equal(WalRotationReason.RecordLimitReached, rotator.PreviewRotationTrigger(50, BaseUtc.AddSeconds(4)));
        WalAppendResult r4 = rotator.AppendRecord(130, 50, BaseUtc.AddSeconds(4));
        Assert.True(r4.RotatedBeforeAppend);
        Assert.Equal(WalRotationReason.RecordLimitReached, r4.RotationReason);
        Assert.NotNull(r4.SealedSegment);
        Assert.Equal(100L, r4.SealedSegment.StartLsn);
        Assert.Equal(130L, r4.SealedSegment.EndLsn);
        Assert.Equal(372L, r4.SealedSegment.BytesWritten);
        Assert.Equal(140L, r4.SealedSegment.WastedTailBytes);

        WalAppendResult r5 = rotator.AppendRecord(140, 300, BaseUtc.AddSeconds(5));
        Assert.False(r5.RotatedBeforeAppend);

        Assert.Equal(WalRotationReason.CapacityReached, rotator.PreviewRotationTrigger(200, BaseUtc.AddSeconds(6)));
        WalAppendResult r6 = rotator.AppendRecord(150, 200, BaseUtc.AddSeconds(6));
        Assert.True(r6.RotatedBeforeAppend);
        Assert.Equal(WalRotationReason.CapacityReached, r6.RotationReason);
        Assert.Equal(2L, r6.SegmentSequence);

        Assert.Null(rotator.RotateIfTimedOut(BaseUtc.AddSeconds(20)));
        SealedWalSegmentInfo? timedOut = rotator.RotateIfTimedOut(BaseUtc.AddSeconds(36));
        Assert.NotNull(timedOut);
        Assert.Equal(WalRotationReason.ArchiveTimeoutElapsed, timedOut.Reason);
        Assert.Equal(150L, timedOut.StartLsn);
        Assert.Equal(151L, timedOut.EndLsn);

        IReadOnlyList<SealedWalSegmentInfo> drained = rotator.DrainReadyForArchive();
        Assert.Equal(3, drained.Count);
        Assert.Equal(0, rotator.PendingArchiveCount);

        WalRotatorTelemetry telemetry = rotator.GetTelemetry();
        Assert.Equal(6L, telemetry.TotalRecordsAppended);
        Assert.Equal(3L, telemetry.TotalRotations);
        Assert.Equal(1L, telemetry.RecordLimitRotations);
        Assert.Equal(1L, telemetry.CapacityRotations);
        Assert.Equal(1L, telemetry.TimeoutRotations);
    }

    [Fact]
    public void WalSegmentRotator_RecyclePoolTimelineSwitchAndValidationErrors()
    {
        WalRotationPolicy policy = new(segmentCapacityBytes: 1024, recyclePoolMaxSegments: 2, recordHeaderOverheadBytes: 24);
        WalSegmentRotator rotator = new(policy, initialTimelineId: 1, initialSegmentSequence: 0, initialStartLsn: 1, BaseUtc);

        Assert.Null(rotator.ForceRotate(BaseUtc.AddSeconds(1), allowEmptySegment: false));
        _ = rotator.AppendRecord(10, 100, BaseUtc.AddSeconds(2));
        SealedWalSegmentInfo? s0 = rotator.ForceRotate(BaseUtc.AddSeconds(3));
        Assert.NotNull(s0);
        Assert.Equal(WalRotationReason.ManualSwitch, s0.Reason);

        _ = rotator.AppendRecord(20, 100, BaseUtc.AddSeconds(4));
        _ = rotator.ForceRotate(BaseUtc.AddSeconds(5));

        _ = rotator.AppendRecord(30, 100, BaseUtc.AddSeconds(6));
        _ = rotator.ForceRotate(BaseUtc.AddSeconds(7));

        Assert.True(rotator.OfferSegmentForRecycle(0));
        Assert.False(rotator.OfferSegmentForRecycle(0));
        Assert.True(rotator.OfferSegmentForRecycle(1));
        Assert.False(rotator.OfferSegmentForRecycle(2));

        _ = rotator.AppendRecord(40, 100, BaseUtc.AddSeconds(8));
        SealedWalSegmentInfo? switched = rotator.SwitchTimeline(newTimelineId: 2, branchStartLsn: 41, BaseUtc.AddSeconds(9));
        Assert.NotNull(switched);
        Assert.Equal(WalRotationReason.TimelineSwitch, switched.Reason);
        Assert.Equal(1, switched.TimelineId);

        ActiveWalSegmentState active = rotator.GetActiveState();
        Assert.Equal(2, active.TimelineId);
        Assert.True(active.FromRecyclePool);
        Assert.Equal(41L, active.StartLsn);

        WalRotatorTelemetry telemetry = rotator.GetTelemetry();
        Assert.Equal(1L, telemetry.RecycledAllocations);
        Assert.Equal(1L, telemetry.DiscardedRecycleOffers);
        Assert.Equal(1L, telemetry.TimelineSwitches);

        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new WalRotationPolicy(segmentCapacityBytes: 256); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = rotator.AppendRecord(50, 2000, BaseUtc.AddSeconds(10)); });
        Assert.Throws<InvalidOperationException>(() => { _ = rotator.AppendRecord(40, 64, BaseUtc.AddSeconds(10)); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = rotator.AppendRecord(50, 64, BaseUtc.AddSeconds(5)); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = rotator.SwitchTimeline(2, 60, BaseUtc.AddSeconds(10)); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = rotator.OfferSegmentForRecycle(active.SegmentSequence); });
    }

    [Fact]
    public void PointInTimeRecoveryPlanner_ResolvesMultiTimelinePathAndBuildsOptimalPlan()
    {
        WalArchiveSegmentManager archive = new();
        _ = archive.ArchiveSegmentWithPayload(1, 0, 100, 200, Encoding.UTF8.GetBytes("t1-s0"), BaseUtc, BaseUtc);
        _ = archive.ArchiveSegmentWithPayload(1, 1, 200, 300, Encoding.UTF8.GetBytes("t1-s1"), BaseUtc.AddMinutes(1), BaseUtc.AddMinutes(1));
        _ = archive.ArchiveSegmentWithPayload(2, 2, 300, 450, Encoding.UTF8.GetBytes("t2-s2"), BaseUtc.AddMinutes(2), BaseUtc.AddMinutes(2));
        _ = archive.ArchiveSegmentWithPayload(3, 3, 450, 650, Encoding.UTF8.GetBytes("t3-s3"), BaseUtc.AddMinutes(3), BaseUtc.AddMinutes(3));

        PointInTimeRecoveryPlanner planner = new(archive);
        planner.RegisterBaseBackup(new PitrBaseBackup("bk-old", 1, 100, 150, BaseUtc.AddMinutes(-10), 1024, IsVerified: true));
        planner.RegisterBaseBackup(new PitrBaseBackup("bk-best", 1, 200, 250, BaseUtc.AddMinutes(-2), 2048, IsVerified: true));
        planner.RegisterBaseBackup(new PitrBaseBackup("bk-unverified", 1, 250, 280, BaseUtc.AddMinutes(-1), 2048, IsVerified: false));

        planner.RegisterTimelineSwitch(new PitrTimelineSwitch(1, 2, 300, BaseUtc.AddMinutes(2), "Promote standby A"));
        planner.RegisterTimelineSwitch(new PitrTimelineSwitch(2, 3, 450, BaseUtc.AddMinutes(3), "PITR branch"));

        PitrRecoveryPlan plan = planner.BuildPlan(PitrRecoveryTarget.ToLsn(600, inclusive: true, timelineId: 3));

        Assert.Equal("bk-best", plan.SelectedBackup.BackupId);
        Assert.Equal(3, plan.EffectiveTargetTimelineId);
        Assert.Equal(4, plan.PromotedTimelineId);
        Assert.Equal(new[] { 1, 2, 3 }, plan.TimelinePath);
        Assert.Equal(3, plan.ReplaySegments.Count);
        Assert.Equal(250L, plan.ConsistencyLsn);
        Assert.Equal((long?)600L, plan.PlannedUpperLsn);
        Assert.True(plan.EstimatedReplayBytes > 0);
        Assert.Equal(PitrPlanStepKind.RestoreBaseBackup, plan.Steps[0].Kind);
        Assert.Equal(PitrPlanStepKind.PromoteTimeline, plan.Steps[plan.Steps.Count - 1].Kind);
    }

    [Fact]
    public void PointInTimeRecoveryPlanner_RejectsDivergedBackupsGapsAndInvalidTargets()
    {
        WalArchiveSegmentManager archive = new();
        _ = archive.ArchiveSegmentWithPayload(1, 0, 100, 250, Encoding.UTF8.GetBytes("t1-s0"), BaseUtc, BaseUtc);
        _ = archive.ArchiveSegmentWithPayload(2, 1, 200, 300, Encoding.UTF8.GetBytes("t2-s1"), BaseUtc.AddMinutes(1), BaseUtc.AddMinutes(1));
        _ = archive.ArchiveSegmentWithPayload(2, 3, 400, 500, Encoding.UTF8.GetBytes("t2-s3"), BaseUtc.AddMinutes(3), BaseUtc.AddMinutes(3));

        PointInTimeRecoveryPlanner planner = new(archive);
        planner.RegisterBaseBackup(new PitrBaseBackup("bk-diverged", 1, 100, 220, BaseUtc, 1024, IsVerified: true));
        planner.RegisterTimelineSwitch(new PitrTimelineSwitch(1, 2, 200, BaseUtc.AddMinutes(1), "Earlier branch"));

        Assert.Throws<InvalidOperationException>(() =>
        {
            _ = planner.BuildPlan(PitrRecoveryTarget.ToLsn(280, inclusive: true, timelineId: 2));
        });

        PointInTimeRecoveryPlanner gapPlanner = new(archive);
        gapPlanner.RegisterBaseBackup(new PitrBaseBackup("bk-t2", 2, 200, 250, BaseUtc.AddMinutes(1), 1024, IsVerified: true));

        Assert.Throws<InvalidOperationException>(() =>
        {
            _ = gapPlanner.BuildPlan(PitrRecoveryTarget.ToLsn(250, inclusive: false, timelineId: 2));
        });
        Assert.Throws<InvalidOperationException>(() =>
        {
            _ = gapPlanner.BuildPlan(PitrRecoveryTarget.ToTimestamp(BaseUtc, inclusive: true, timelineId: 2));
        });
        Assert.Throws<InvalidOperationException>(() =>
        {
            _ = gapPlanner.BuildPlan(PitrRecoveryTarget.ToLsn(450, inclusive: true, timelineId: 2));
        });

        gapPlanner.RegisterTimelineSwitch(new PitrTimelineSwitch(1, 2, 200, BaseUtc.AddMinutes(1)));
        Assert.Throws<InvalidOperationException>(() =>
        {
            gapPlanner.RegisterTimelineSwitch(new PitrTimelineSwitch(2, 3, 150, BaseUtc.AddMinutes(2)));
        });
        Assert.Throws<InvalidOperationException>(() =>
        {
            _ = gapPlanner.ResolveTimelinePath(1, 99);
        });
    }

    [Fact]
    public void StopAtTimestampFilter_EnforcesInclusiveExclusiveBoundariesAndUncommittedSet()
    {
        PitrLogEvent[] events =
        {
            new(90, 1, PitrEventKind.Begin, BaseUtc.AddSeconds(5)),
            new(95, 1, PitrEventKind.DataWrite, BaseUtc.AddSeconds(8)),
            new(100, 0, PitrEventKind.Checkpoint, BaseUtc.AddSeconds(9)),
            new(110, 1, PitrEventKind.Commit, BaseUtc.AddSeconds(10)),
            new(120, 2, PitrEventKind.Begin, BaseUtc.AddSeconds(12)),
            new(130, 2, PitrEventKind.DataWrite, BaseUtc.AddSeconds(15)),
            new(140, 3, PitrEventKind.Begin, BaseUtc.AddSeconds(18)),
            new(150, 2, PitrEventKind.Commit, BaseUtc.AddSeconds(20)),
            new(160, 3, PitrEventKind.DataWrite, BaseUtc.AddSeconds(22)),
            new(170, 3, PitrEventKind.Commit, BaseUtc.AddSeconds(25))
        };

        StopAtTimestampFilter inclusiveFilter = new(
            PitrRecoveryTarget.ToTimestamp(BaseUtc.AddSeconds(20), inclusive: true),
            minimumConsistencyLsn: 100,
            targetAction: RecoveryTargetAction.Pause,
            stopTimestampAtTransactionBoundaryOnly: true);

        PitrFilterSummary inclusiveSummary = inclusiveFilter.FilterStream(events);
        Assert.True(inclusiveSummary.Stopped);
        Assert.True(inclusiveSummary.TargetMatched);
        Assert.True(inclusiveSummary.ConsistencyReached);
        Assert.Equal(RecoveryTargetAction.Pause, inclusiveSummary.TargetAction);
        Assert.Equal((long?)160L, inclusiveSummary.StoppedAtLsn);
        Assert.Equal(9, inclusiveSummary.AppliedCount);
        Assert.Equal(new[] { 3L }, inclusiveSummary.UncommittedTransactionsAtStop);

        StopAtTimestampFilter exclusiveFilter = new(
            PitrRecoveryTarget.ToTimestamp(BaseUtc.AddSeconds(20), inclusive: false),
            minimumConsistencyLsn: 100);
        PitrFilterSummary exclusiveSummary = exclusiveFilter.FilterStream(events);
        Assert.True(exclusiveSummary.Stopped);
        Assert.Equal((long?)140L, exclusiveSummary.StoppedAtLsn);
        Assert.Equal(new[] { 2L, 3L }, exclusiveSummary.UncommittedTransactionsAtStop);

        StopAtTimestampFilter nonBoundaryFilter = new(
            PitrRecoveryTarget.ToTimestamp(BaseUtc.AddSeconds(20), inclusive: true),
            minimumConsistencyLsn: 100,
            stopTimestampAtTransactionBoundaryOnly: false);
        PitrFilterSummary nonBoundarySummary = nonBoundaryFilter.FilterStream(events);
        Assert.Equal((long?)150L, nonBoundarySummary.StoppedAtLsn);
    }

    [Fact]
    public void StopAtTimestampFilter_HandlesRestorePointsXidsClockSkewAndConsistencyErrors()
    {
        StopAtTimestampFilter restoreFilter = new(
            PitrRecoveryTarget.ToRestorePoint("before-ddl", inclusive: true),
            minimumConsistencyLsn: 50);

        Assert.Equal(PitrFilterAction.Apply, restoreFilter.Evaluate(new PitrLogEvent(50, 0, PitrEventKind.Checkpoint, BaseUtc)).Action);
        PitrFilterDecision skewDecision = restoreFilter.Evaluate(new PitrLogEvent(60, 4, PitrEventKind.Begin, BaseUtc.AddSeconds(-5)));
        Assert.Equal(PitrFilterAction.Apply, skewDecision.Action);
        Assert.Equal(1, restoreFilter.ClockSkewWarnings);

        PitrFilterDecision stopDecision = restoreFilter.Evaluate(new PitrLogEvent(70, 0, PitrEventKind.RestorePoint, BaseUtc.AddSeconds(1), "before-ddl"));
        Assert.Equal(PitrFilterAction.ApplyAndStop, stopDecision.Action);
        Assert.True(restoreFilter.IsStopped);

        PitrFilterDecision ignored = restoreFilter.Evaluate(new PitrLogEvent(80, 4, PitrEventKind.Commit, BaseUtc.AddSeconds(2)));
        Assert.Equal(PitrFilterAction.IgnoreAfterStop, ignored.Action);

        StopAtTimestampFilter xidFilter = new(PitrRecoveryTarget.ToTransaction(10, inclusive: false), minimumConsistencyLsn: 10);
        _ = xidFilter.Evaluate(new PitrLogEvent(10, 10, PitrEventKind.Begin, BaseUtc));
        PitrFilterDecision xidStop = xidFilter.Evaluate(new PitrLogEvent(20, 10, PitrEventKind.Commit, BaseUtc.AddSeconds(1)));
        Assert.Equal(PitrFilterAction.StopBeforeRecord, xidStop.Action);
        Assert.Equal(new[] { 10L }, xidFilter.GetSummary().UncommittedTransactionsAtStop);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            _ = new StopAtTimestampFilter(PitrRecoveryTarget.ToLsn(99, inclusive: true), minimumConsistencyLsn: 100);
        });
        Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            _ = new StopAtTimestampFilter(PitrRecoveryTarget.ToLsn(100, inclusive: false), minimumConsistencyLsn: 100);
        });

        StopAtTimestampFilter consistencyOvershoot = new(
            PitrRecoveryTarget.ToTimestamp(BaseUtc.AddSeconds(5), inclusive: true),
            minimumConsistencyLsn: 100);
        _ = consistencyOvershoot.Evaluate(new PitrLogEvent(80, 1, PitrEventKind.Commit, BaseUtc.AddSeconds(10)));
        Assert.Throws<InvalidOperationException>(() =>
        {
            _ = consistencyOvershoot.Evaluate(new PitrLogEvent(100, 0, PitrEventKind.Checkpoint, BaseUtc.AddSeconds(11)));
        });

        Assert.Throws<InvalidOperationException>(() =>
        {
            _ = xidFilter.Evaluate(new PitrLogEvent(15, 11, PitrEventKind.Begin, BaseUtc));
        });
    }

    [Fact]
    public void LogShippingManifest_TracksShippingWatermarksLagContinuityAndPruning()
    {
        WalArchiveSegmentManager archive = new();
        byte[] p0 = Encoding.UTF8.GetBytes("ship-seg-0");
        byte[] p1 = Encoding.UTF8.GetBytes("ship-seg-1");
        byte[] p2 = Encoding.UTF8.GetBytes("ship-seg-2");

        ArchivedWalSegment a0 = archive.ArchiveSegmentWithPayload(1, 0, 100, 200, p0, BaseUtc, BaseUtc);
        ArchivedWalSegment a1 = archive.ArchiveSegmentWithPayload(1, 1, 200, 300, p1, BaseUtc.AddMinutes(1), BaseUtc.AddMinutes(1));
        ArchivedWalSegment a2 = archive.ArchiveSegmentWithPayload(1, 2, 300, 400, p2, BaseUtc.AddMinutes(2), BaseUtc.AddMinutes(2));

        LogShippingManifest manifest = new("strata-prod-cluster", activeTimelineId: 1, primaryHeadLsn: 100, BaseUtc);
        _ = manifest.PublishArchivedSegment(a0, BaseUtc.AddSeconds(5));
        _ = manifest.PublishArchivedSegment(a1, BaseUtc.AddMinutes(1));
        _ = manifest.PublishArchivedSegment(a2, BaseUtc.AddMinutes(2));
        manifest.AdvancePrimaryState(1, 450, BaseUtc.AddMinutes(3));

        Assert.True(manifest.VerifySegmentPayload(a0.SegmentName, p0));
        Assert.False(manifest.VerifySegmentPayload(a0.SegmentName, p1));

        _ = manifest.UpdateReplicaProgress("replica-fast", 1, sentLsn: 450, writtenLsn: 400, flushedLsn: 400, replayedLsn: 380, BaseUtc.AddMinutes(3));
        _ = manifest.UpdateReplicaProgress("replica-slow", 1, sentLsn: 300, writtenLsn: 250, flushedLsn: 220, replayedLsn: 180, BaseUtc.AddMinutes(1));

        Assert.Equal(2, manifest.GetPendingSegmentsForReplica("replica-slow", ShippingWatermarkKind.Flushed).Count);
        Assert.Equal(3, manifest.GetPendingSegmentsForReplica("replica-slow", ShippingWatermarkKind.Replayed).Count);

        ReplicaLagReport fastLag = manifest.EvaluateReplicaLag("replica-fast", BaseUtc.AddMinutes(3).AddSeconds(5), maxHealthyReplayLagLsn: 100, maxHealthyHeartbeatAge: TimeSpan.FromMinutes(1));
        Assert.Equal(ReplicaHealthStatus.Healthy, fastLag.Health);
        Assert.Equal(70L, fastLag.ReplayLagLsn);

        ReplicaLagReport slowStale = manifest.EvaluateReplicaLag("replica-slow", BaseUtc.AddMinutes(5), maxHealthyReplayLagLsn: 500, maxHealthyHeartbeatAge: TimeSpan.FromSeconds(30));
        Assert.Equal(ReplicaHealthStatus.StaleHeartbeat, slowStale.Health);

        ReplicaLagReport slowLagging = manifest.EvaluateReplicaLag("replica-slow", BaseUtc.AddMinutes(1).AddSeconds(5), maxHealthyReplayLagLsn: 100);
        Assert.Equal(ReplicaHealthStatus.Lagging, slowLagging.Health);

        ShippingContinuityReport continuity = manifest.VerifyContinuity(1, 100);
        Assert.True(continuity.IsContiguous);
        Assert.Equal(3, continuity.SegmentCount);

        int pruned = manifest.PruneShippedSegmentsBeforeFloor(1, requireAllReplicasReplayed: false);
        Assert.Equal(1, pruned);
        Assert.Equal(2, manifest.SegmentCount);
    }

    [Fact]
    public void LogShippingManifest_JsonRoundTripTamperDetectionAndValidation()
    {
        LogShippingManifest original = new("cluster-alpha", activeTimelineId: 2, primaryHeadLsn: 500, BaseUtc);
        byte[] payload = Encoding.UTF8.GetBytes("alpha-wal-frame");
        string segName = WalArchiveSegmentManager.FormatSegmentName(2, 5);
        _ = original.PublishSegment(new LogShippingSegmentEntry(
            segName,
            2,
            5,
            300,
            500,
            payload.Length,
            WalArchiveSegmentManager.ComputeSha256Hex(payload),
            BaseUtc.AddSeconds(10)));
        _ = original.UpdateReplicaProgress("standby-1", 2, 500, 480, 450, 400, BaseUtc.AddSeconds(15));
        _ = original.UpdateReplicaProgress("standby-old", 1, 250, 250, 250, 250, BaseUtc.AddSeconds(15));

        ReplicaLagReport diverged = original.EvaluateReplicaLag("standby-old", BaseUtc.AddSeconds(20));
        Assert.Equal(ReplicaHealthStatus.TimelineDiverged, diverged.Health);

        string json = original.ToJson();
        LogShippingManifest restored = LogShippingManifest.FromJson(json);
        Assert.Equal(original.PrimaryClusterId, restored.PrimaryClusterId);
        Assert.Equal(original.ActiveTimelineId, restored.ActiveTimelineId);
        Assert.Equal(original.PrimaryHeadLsn, restored.PrimaryHeadLsn);
        Assert.Equal(original.SegmentCount, restored.SegmentCount);
        Assert.Equal(original.ReplicaCount, restored.ReplicaCount);
        Assert.Equal(original.ComputeCanonicalDigest(), restored.ComputeCanonicalDigest());

        string tamperedJson = json.Replace("cluster-alpha", "cluster-omega", StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() =>
        {
            _ = LogShippingManifest.FromJson(tamperedJson);
        });

        Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            _ = original.UpdateReplicaProgress("bad-watermarks", 2, sentLsn: 300, writtenLsn: 350, flushedLsn: 200, replayedLsn: 100, BaseUtc);
        });
        Assert.Throws<InvalidOperationException>(() =>
        {
            _ = original.UpdateReplicaProgress("standby-1", 2, 500, 480, 440, 400, BaseUtc.AddSeconds(20));
        });
    }

    [Fact]
    public void WalPitr_EndToEndRotateArchiveShipPlanAndReplay()
    {
        WalSegmentRotator rotator = new(
            new WalRotationPolicy(segmentCapacityBytes: 512, maxRecordsPerSegment: 2, recordHeaderOverheadBytes: 24),
            initialTimelineId: 1,
            initialSegmentSequence: 0,
            initialStartLsn: 100,
            openedAtUtc: BaseUtc);

        _ = rotator.AppendRecord(100, 80, BaseUtc.AddSeconds(1));
        _ = rotator.AppendRecord(110, 80, BaseUtc.AddSeconds(2));
        _ = rotator.AppendRecord(120, 80, BaseUtc.AddSeconds(3));
        _ = rotator.AppendRecord(130, 80, BaseUtc.AddSeconds(4));
        _ = rotator.ForceRotate(BaseUtc.AddSeconds(5));

        IReadOnlyList<SealedWalSegmentInfo> sealedSegments = rotator.DrainReadyForArchive();
        Assert.Equal(2, sealedSegments.Count);

        WalArchiveSegmentManager archive = new();
        LogShippingManifest shipping = new("e2e-cluster", activeTimelineId: 1, primaryHeadLsn: 100, BaseUtc);

        for (int i = 0; i < sealedSegments.Count; i++)
        {
            SealedWalSegmentInfo info = sealedSegments[i];
            byte[] bytes = Encoding.UTF8.GetBytes($"wal-data-{info.SegmentName}");
            ArchivedWalSegment archived = archive.ArchiveSegmentWithPayload(
                info.TimelineId,
                info.SegmentSequence,
                info.StartLsn,
                info.EndLsn,
                bytes,
                info.OpenedAtUtc,
                info.SealedAtUtc);
            _ = shipping.PublishArchivedSegment(archived, info.SealedAtUtc);
        }

        Assert.True(shipping.VerifyContinuity(1, 100).IsContiguous);

        PointInTimeRecoveryPlanner planner = new(archive);
        planner.RegisterBaseBackup(new PitrBaseBackup("bk-e2e", 1, 100, 110, BaseUtc, 4096));
        PitrRecoveryPlan plan = planner.BuildPlan(PitrRecoveryTarget.ToTimestamp(BaseUtc.AddSeconds(3), inclusive: true, timelineId: 1));
        Assert.Equal(2, plan.ReplaySegments.Count);

        PitrLogEvent[] replayStream =
        {
            new(100, 1, PitrEventKind.Begin, BaseUtc.AddSeconds(1)),
            new(110, 1, PitrEventKind.Commit, BaseUtc.AddSeconds(2)),
            new(120, 2, PitrEventKind.Begin, BaseUtc.AddSeconds(3)),
            new(125, 2, PitrEventKind.Commit, BaseUtc.AddSeconds(3)),
            new(130, 3, PitrEventKind.Begin, BaseUtc.AddSeconds(4)),
            new(135, 3, PitrEventKind.Commit, BaseUtc.AddSeconds(5))
        };

        StopAtTimestampFilter filter = new(plan.Target, minimumConsistencyLsn: plan.ConsistencyLsn);
        PitrFilterSummary summary = filter.FilterStream(replayStream);
        Assert.True(summary.Stopped);
        Assert.Equal((long?)130L, summary.StoppedAtLsn);
        Assert.Equal(new[] { 3L }, summary.UncommittedTransactionsAtStop);
    }
}
