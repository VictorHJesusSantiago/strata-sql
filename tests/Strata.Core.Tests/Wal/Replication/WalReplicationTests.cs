using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Strata.Core.Storage;
using Strata.Core.Wal;
using Strata.Core.Wal.Replication;
using Xunit;

namespace Strata.Core.Tests.Wal.Replication;

public sealed class WalReplicationTests
{
    [Fact]
    public void WalStreamChecksumFraming_RoundTripsBatchesAndReassemblesFragmentedChunks()
    {
        WalStreamChecksumFraming sender = new();
        WalStreamChecksumFraming receiver = new();

        List<WalRecord> batch1 =
        [
            new WalRecord(1, 10, WalRecordType.Begin, string.Empty, 0, Array.Empty<byte>()),
            new WalRecord(2, 10, WalRecordType.Insert, "orders", 1001, Encoding.UTF8.GetBytes("amount=42")),
            new WalRecord(3, 10, WalRecordType.Commit, string.Empty, 0, Array.Empty<byte>())
        ];
        List<WalRecord> batch2 =
        [
            new WalRecord(4, 11, WalRecordType.Begin, string.Empty, 0, Array.Empty<byte>()),
            new WalRecord(5, 11, WalRecordType.Delete, "orders", 1001, Array.Empty<byte>()),
            new WalRecord(6, 11, WalRecordType.Checkpoint, "__checkpoint__", 4, Array.Empty<byte>())
        ];

        byte[] frame1 = sender.EncodeRecordsFrame(timelineId: 1, sequenceNumber: 0, batch1);
        byte[] frame2 = sender.EncodeRecordsFrame(timelineId: 1, sequenceNumber: 1, batch2);
        byte[] keepalive = sender.EncodeKeepaliveFrame(timelineId: 1, sequenceNumber: 2, primaryHeadLsn: 6);
        byte[] tlSwitch = sender.EncodeTimelineSwitchFrame(newTimelineId: 2, sequenceNumber: 3, previousTimelineId: 1, switchLsn: 6);
        byte[] eos = sender.EncodeEndOfStreamFrame(timelineId: 2, sequenceNumber: 4, finalLsn: 6);

        byte[] combinedStream = frame1.Concat(frame2).Concat(keepalive).Concat(tlSwitch).Concat(eos).ToArray();
        List<DecodedWalFrame> decoded = new();
        int offset = 0;
        int[] chunkSizes = [7, 19, 23, 5, 31, 64];
        int chunkIdx = 0;
        while (offset < combinedStream.Length)
        {
            int len = Math.Min(chunkSizes[chunkIdx % chunkSizes.Length], combinedStream.Length - offset);
            receiver.AppendIncomingChunk(combinedStream.AsSpan(offset, len));
            decoded.AddRange(receiver.DrainAllFramesOrThrow());
            offset += len;
            chunkIdx++;
        }

        Assert.Equal(0, receiver.PendingBufferedBytes);
        Assert.Equal(5, decoded.Count);
        Assert.Equal(5L, sender.FramesEncoded);
        Assert.Equal(5L, receiver.FramesDecoded);
        Assert.Equal(WalFrameKind.DataBatch, decoded[0].Header.Kind);
        Assert.Equal(3, decoded[0].Records.Count);
        Assert.Equal("orders", decoded[0].Records[1].TableName);
        Assert.Equal("amount=42", Encoding.UTF8.GetString(decoded[0].Records[1].Payload));
        Assert.Equal(WalFrameKind.Keepalive, decoded[2].Header.Kind);
        Assert.Equal(WalFrameKind.TimelineSwitch, decoded[3].Header.Kind);
        Assert.Equal(2, decoded[3].Header.TimelineId);
        Assert.Equal(WalFrameKind.EndOfStream, decoded[4].Header.Kind);
    }

    [Fact]
    public void WalStreamChecksumFraming_DetectsCorruptionTruncationAndInvalidInputs()
    {
        WalStreamChecksumFraming framing = new(maxPayloadBytes: 512);
        List<WalRecord> records =
        [
            new WalRecord(10, 77, WalRecordType.Insert, "accounts", 5, Encoding.UTF8.GetBytes("balance=900"))
        ];
        byte[] validFrame = framing.EncodeRecordsFrame(timelineId: 1, sequenceNumber: 4, records);

        byte[] headerCorrupted = validFrame.ToArray();
        headerCorrupted[14] ^= 0x01;
        StrataStorageException hdrEx = Assert.Throws<StrataStorageException>(() =>
        {
            _ = framing.DecodeSingleFrameOrThrow(headerCorrupted);
        });
        Assert.Equal("ST7403", hdrEx.Code);

        byte[] payloadCorrupted = validFrame.ToArray();
        payloadCorrupted[WalStreamChecksumFraming.HeaderSizeBytes + 6] ^= 0x80;
        StrataStorageException payEx = Assert.Throws<StrataStorageException>(() =>
        {
            _ = framing.DecodeSingleFrameOrThrow(payloadCorrupted);
        });
        Assert.Equal("ST7404", payEx.Code);
        Assert.Equal(2L, framing.ChecksumFailures);

        byte[] badMagic = validFrame.ToArray();
        badMagic[0] = 0xFF;
        StrataStorageException magicEx = Assert.Throws<StrataStorageException>(() =>
        {
            _ = framing.DecodeSingleFrameOrThrow(badMagic);
        });
        Assert.Equal("ST7402", magicEx.Code);

        framing.AppendIncomingChunk(validFrame.AsSpan(0, 15));
        StrataStorageException truncEx = Assert.Throws<StrataStorageException>(() =>
        {
            _ = framing.DrainAllFramesOrThrow(requireEmptyRemainder: true);
        });
        Assert.Equal("ST7406", truncEx.Code);
        framing.ResetReceiveBuffer();

        byte[] oversized = new byte[600];
        StrataStorageException sizeEx = Assert.Throws<StrataStorageException>(() =>
        {
            _ = framing.EncodeRawFrame(WalFrameKind.Keepalive, 1, 0, 1, 1, oversized);
        });
        Assert.Equal("ST7401", sizeEx.Code);

        Assert.Throws<ArgumentException>(() =>
        {
            _ = framing.EncodeRecordsFrame(1, 0, Array.Empty<WalRecord>());
        });
        Assert.Throws<StrataStorageException>(() =>
        {
            _ = WalStreamChecksumFraming.EncodeRecordsPayload(
            [
                new WalRecord(5, 1, WalRecordType.Begin, string.Empty, 0, Array.Empty<byte>()),
                new WalRecord(5, 1, WalRecordType.Commit, string.Empty, 0, Array.Empty<byte>())
            ]);
        });
    }

    [Fact]
    public void ReplicationSlotTracker_ManagesLifecycleRetentionHorizonAndAutoInvalidation()
    {
        ReplicationSlotTracker tracker = new(maxSlots: 3);
        ReplicationSlotSnapshot s1 = tracker.CreateSlot("standby_a", ReplicationSlotType.Physical, 100, timelineId: 1, currentTick: 10);
        ReplicationSlotSnapshot s2 = tracker.CreateSlot("cdc_b", ReplicationSlotType.Logical, 250, timelineId: 1, currentTick: 10, catalogXmin: 500, activateImmediately: true);
        Assert.Equal(ReplicationSlotState.Inactive, s1.State);
        Assert.Equal(ReplicationSlotState.Active, s2.State);
        Assert.Equal(1, tracker.ActiveSlotCount);

        ReplicationSlotSnapshot s1Active = tracker.AcquireSlot("standby_a", currentTick: 20);
        Assert.Equal(ReplicationSlotState.Active, s1Active.State);
        Assert.Equal(2, tracker.ActiveSlotCount);

        StrataStorageException dupEx = Assert.Throws<StrataStorageException>(() =>
        {
            _ = tracker.CreateSlot("standby_a", ReplicationSlotType.Physical, 100);
        });
        Assert.Equal("ST7411", dupEx.Code);

        StrataStorageException acqEx = Assert.Throws<StrataStorageException>(() =>
        {
            _ = tracker.AcquireSlot("standby_a", 21);
        });
        Assert.Equal("ST7413", acqEx.Code);

        _ = tracker.AdvanceSlot("standby_a", restartLsn: 180, confirmedFlushLsn: 220, currentTick: 30);
        WalRetentionHorizon horizon = tracker.ComputeWalRetentionHorizon(currentPrimaryLsn: 400);
        Assert.Equal("standby_a", horizon.BlockingSlotName);
        Assert.Equal(180L, horizon.MinRestartLsn);
        Assert.Equal(179L, horizon.SafeTruncateUpToLsn);
        Assert.Equal(220L, horizon.RetainedLsnSpan);
        Assert.Equal(500L, horizon.MinCatalogXmin);

        StrataStorageException regEx = Assert.Throws<StrataStorageException>(() =>
        {
            _ = tracker.AdvanceSlot("standby_a", restartLsn: 170, confirmedFlushLsn: 220, currentTick: 35);
        });
        Assert.Equal("ST7416", regEx.Code);

        _ = tracker.ReleaseSlot("standby_a", currentTick: 40);
        IReadOnlyList<ReplicationSlotSnapshot> invalidated = tracker.InvalidateLaggingOrIdleSlots(
            currentPrimaryLsn: 500,
            currentTick: 200,
            maxRetainedLsnSpan: 280,
            maxIdleTicks: 100);
        Assert.Single(invalidated);
        Assert.Equal("standby_a", invalidated[0].SlotName);
        Assert.Equal(ReplicationSlotState.Invalidated, invalidated[0].State);
        Assert.Equal(1, tracker.InvalidatedSlotCount);

        StrataStorageException invUseEx = Assert.Throws<StrataStorageException>(() =>
        {
            _ = tracker.AcquireSlot("standby_a", 205);
        });
        Assert.Equal("ST7414", invUseEx.Code);

        StrataStorageException dropActiveEx = Assert.Throws<StrataStorageException>(() =>
        {
            _ = tracker.DropSlot("cdc_b", force: false);
        });
        Assert.Equal("ST7415", dropActiveEx.Code);
        Assert.True(tracker.DropSlot("cdc_b", force: true));
        Assert.False(tracker.DropSlot("missing_slot"));
    }

    [Fact]
    public void WalReplicationPublisher_ShipsWalEvaluatesSyncQuorumSwitchesTimelineAndPrunes()
    {
        WalReplicationPublisher publisher = new();
        for (long lsn = 1; lsn <= 6; lsn++)
        {
            publisher.PublishRecord(new WalRecord(lsn, 100 + lsn, WalRecordType.Insert, "items", lsn * 10, BitConverter.GetBytes(lsn)));
        }

        _ = publisher.RegisterStandby("sync_1", startFromLsn: 1, currentTick: 1);
        _ = publisher.RegisterStandby("sync_2", startFromLsn: 1, currentTick: 1);

        ShippedWalPacket pkt1 = publisher.ShipNextBatch("sync_1", maxRecords: 4);
        Assert.Equal(WalFrameKind.DataBatch, pkt1.FrameKind);
        Assert.Equal(1L, pkt1.FromLsn);
        Assert.Equal(4L, pkt1.ThroughLsn);
        Assert.False(pkt1.CaughtUp);

        ShippedWalPacket pkt2 = publisher.ShipNextBatch("sync_1", maxRecords: 4);
        Assert.Equal(5L, pkt2.FromLsn);
        Assert.Equal(6L, pkt2.ThroughLsn);
        Assert.True(pkt2.CaughtUp);

        ShippedWalPacket keepalive = publisher.ShipNextBatch("sync_1", maxRecords: 4);
        Assert.Equal(WalFrameKind.Keepalive, keepalive.FrameKind);
        Assert.True(keepalive.CaughtUp);

        _ = publisher.AcknowledgeFeedback("sync_1", receivedLsn: 6, flushedLsn: 5, appliedLsn: 3, currentTick: 10);
        _ = publisher.AcknowledgeFeedback("sync_2", receivedLsn: 5, flushedLsn: 4, appliedLsn: 4, currentTick: 10);

        Assert.True(publisher.EvaluateSynchronousCommit(6, SynchronousCommitMode.AsyncLocal).IsSatisfied);
        Assert.True(publisher.EvaluateSynchronousCommit(5, SynchronousCommitMode.RemoteWrite, requiredSyncStandbys: 2).IsSatisfied);
        Assert.True(publisher.EvaluateSynchronousCommit(4, SynchronousCommitMode.RemoteFlush, requiredSyncStandbys: 2).IsSatisfied);
        Assert.False(publisher.EvaluateSynchronousCommit(5, SynchronousCommitMode.RemoteFlush, requiredSyncStandbys: 2).IsSatisfied);
        Assert.False(publisher.EvaluateSynchronousCommit(4, SynchronousCommitMode.RemoteApply, requiredSyncStandbys: 2).IsSatisfied);

        SynchronousCommitStatus quorumNamed = publisher.EvaluateSynchronousCommit(
            5,
            SynchronousCommitMode.QuorumAny,
            requiredSyncStandbys: 1,
            syncStandbyNames: ["sync_1", "sync_2"]);
        Assert.True(quorumNamed.IsSatisfied);
        Assert.Single(quorumNamed.ConfirmedStandbys);
        Assert.Equal("sync_1", quorumNamed.ConfirmedStandbys[0]);

        int pruned = publisher.PruneShippedWindow();
        Assert.Equal(3, pruned);
        Assert.Equal(4L, publisher.OldestRetainedLsn);
        Assert.Equal(3, publisher.RetainedRecordCount);

        StrataStorageException prunedEx = Assert.Throws<StrataStorageException>(() =>
        {
            _ = publisher.ShipNextBatch("sync_1", maxRecords: 2, overrideFromLsn: 2);
        });
        Assert.Equal("ST7423", prunedEx.Code);

        TimelineTransition tl = publisher.SwitchTimeline(newTimelineId: 2, currentTick: 20);
        Assert.Equal(2, tl.TimelineId);
        Assert.Equal(1, tl.PreviousTimelineId);
        ShippedWalPacket tlPacket = publisher.ShipNextBatch("sync_1", maxRecords: 2);
        Assert.Equal(WalFrameKind.TimelineSwitch, tlPacket.FrameKind);
        Assert.Equal(2, tlPacket.TimelineId);

        Assert.Throws<StrataStorageException>(() =>
        {
            _ = publisher.AcknowledgeFeedback("sync_1", receivedLsn: 6, flushedLsn: 6, appliedLsn: 7, currentTick: 25);
        });
        Assert.Throws<StrataStorageException>(() =>
        {
            _ = publisher.AcknowledgeFeedback("sync_1", receivedLsn: 7, flushedLsn: 6, appliedLsn: 4, currentTick: 25);
        });
    }

    [Fact]
    public void StandbyApplyCoordinator_HandlesReorderDuplicatesPauseAndConsistency()
    {
        WalStreamChecksumFraming encoder = new();
        StandbyApplyCoordinator standby = new("standby_hot", initialTimelineId: 1, maxReorderBufferFrames: 2);

        byte[] seq0 = encoder.EncodeRecordsFrame(1, 0,
        [
            new WalRecord(1, 50, WalRecordType.Begin, string.Empty, 0, Array.Empty<byte>()),
            new WalRecord(2, 50, WalRecordType.Insert, "users", 1, Encoding.UTF8.GetBytes("alice"))
        ]);
        byte[] seq1 = encoder.EncodeRecordsFrame(1, 1,
        [
            new WalRecord(3, 50, WalRecordType.Commit, string.Empty, 0, Array.Empty<byte>())
        ]);
        byte[] seq2 = encoder.EncodeRecordsFrame(1, 2,
        [
            new WalRecord(4, 51, WalRecordType.Begin, string.Empty, 0, Array.Empty<byte>()),
            new WalRecord(5, 51, WalRecordType.Insert, "users", 2, Encoding.UTF8.GetBytes("bob"))
        ]);
        byte[] seq3 = encoder.EncodeRecordsFrame(1, 3,
        [
            new WalRecord(6, 51, WalRecordType.Commit, string.Empty, 0, Array.Empty<byte>())
        ]);

        StandbyApplyResult r0 = standby.IngestWireFrame(seq0);
        Assert.Equal(StandbyIngestDisposition.AppliedOrBuffered, r0.Disposition);
        Assert.Equal(2L, r0.AppliedLsn);
        Assert.False(r0.IsConsistentForReads);
        Assert.Contains(50L, standby.GetActiveTransactions());

        StandbyApplyResult r2OutOfOrder = standby.IngestWireFrame(seq2);
        Assert.Equal(StandbyIngestDisposition.BufferedOutOfOrder, r2OutOfOrder.Disposition);
        Assert.Equal(1, standby.BufferedOutOfOrderCount);

        StandbyApplyResult r1 = standby.IngestWireFrame(seq1);
        Assert.Equal(5L, r1.AppliedLsn);
        Assert.True(r1.IsConsistentForReads);
        Assert.Equal(3L, standby.ConsistentRecoveryLsn);
        Assert.Equal(0, standby.BufferedOutOfOrderCount);
        Assert.Contains(50L, standby.GetCommittedTransactions());

        StandbyApplyResult dup = standby.IngestWireFrame(seq1);
        Assert.Equal(StandbyIngestDisposition.DuplicateIgnored, dup.Disposition);
        Assert.Equal(1L, standby.DuplicateFramesIgnored);

        standby.PauseReplay("Long analytical query running");
        StandbyApplyResult pausedIngest = standby.IngestWireFrame(seq3, autoFlush: true, autoApply: true);
        Assert.Equal(6L, pausedIngest.ReceivedLsn);
        Assert.Equal(6L, pausedIngest.FlushedLsn);
        Assert.Equal(5L, pausedIngest.AppliedLsn);
        Assert.Equal(0, standby.ReplayPending());

        standby.ResumeReplay();
        int replayed = standby.ReplayPending();
        Assert.Equal(1, replayed);
        Assert.Equal(6L, standby.AppliedLsn);
        Assert.Empty(standby.GetActiveTransactions());

        byte[] seq4BadTimeline = encoder.EncodeRecordsFrame(9, 4,
        [
            new WalRecord(7, 52, WalRecordType.Checkpoint, "__ckpt__", 1, Array.Empty<byte>())
        ]);
        StrataStorageException tlEx = Assert.Throws<StrataStorageException>(() =>
        {
            _ = standby.IngestWireFrame(seq4BadTimeline);
        });
        Assert.Equal("ST7433", tlEx.Code);
    }

    [Fact]
    public void ReplicationLagMonitor_ComputesTimeLagEtaHealthAndFailoverRanking()
    {
        LagThresholds thresholds = new(
            WarningLagLsn: 100,
            CriticalLagLsn: 500,
            WarningReplayLagMs: 500,
            CriticalReplayLagMs: 2_000,
            StaleHeartbeatTimeoutMs: 5_000,
            MaxFailoverDataLossLsn: 150);

        ReplicationLagMonitor monitor = new(thresholds, ewmaAlpha: 0.5);
        monitor.RecordPrimaryProgress(primaryLsn: 100, primaryBytes: 10_000, timestampMs: 1_000);
        monitor.RecordPrimaryProgress(primaryLsn: 250, primaryBytes: 25_000, timestampMs: 2_000);
        monitor.RecordPrimaryProgress(primaryLsn: 400, primaryBytes: 40_000, timestampMs: 3_000);

        StandbyLagMetrics fastStart = monitor.RecordStandbyProgress("standby_fast", 250, 250, 200, 25_000, sampleTimestampMs: 2_500);
        Assert.Equal(150L, fastStart.FlushLagLsn);
        Assert.Equal(200L, fastStart.ReplayLagLsn);
        Assert.Equal(1_000L, fastStart.ReplayLagMs);

        StandbyLagMetrics fastCatchup = monitor.RecordStandbyProgress("standby_fast", 400, 400, 380, 40_000, sampleTimestampMs: 3_000);
        Assert.Equal(ReplicationHealthState.Healthy, fastCatchup.Health);
        Assert.Equal(20L, fastCatchup.ReplayLagLsn);
        Assert.NotNull(fastCatchup.EstimatedCatchupMs);
        Assert.True(fastCatchup.EstimatedCatchupMs is > 0.0);

        _ = monitor.RecordStandbyProgress("standby_stalled", 150, 120, 100, 15_000, sampleTimestampMs: 2_000);
        _ = monitor.RecordStandbyProgress("standby_stalled", 150, 120, 100, 15_000, sampleTimestampMs: 2_500);
        _ = monitor.RecordStandbyProgress("standby_stalled", 150, 120, 100, 15_000, sampleTimestampMs: 3_000);
        StandbyLagMetrics stalled = monitor.RecordStandbyProgress("standby_stalled", 150, 120, 100, 15_000, sampleTimestampMs: 3_200);
        Assert.Equal(ReplicationHealthState.Stalled, stalled.Health);

        _ = monitor.RecordStandbyProgress("standby_dead", 100, 100, 100, 10_000, sampleTimestampMs: 1_000);

        IReadOnlyList<FailoverCandidateRank> ranking = monitor.RankFailoverCandidates(currentTimestampMs: 7_000);
        Assert.Equal(3, ranking.Count);
        Assert.Equal("standby_fast", ranking[0].StandbyName);
        Assert.True(ranking[0].EligibleForAutoFailover);
        Assert.Equal("standby_stalled", ranking[1].StandbyName);
        Assert.False(ranking[1].EligibleForAutoFailover);
        Assert.Equal("standby_dead", ranking[2].StandbyName);
        Assert.Equal(ReplicationHealthState.Disconnected, ranking[2].Health);

        ClusterReplicationSummary summary = monitor.GetClusterSummary(currentTimestampMs: 7_000);
        Assert.Equal(3, summary.TotalStandbys);
        Assert.Equal(1, summary.DisconnectedStandbys);
        Assert.True(summary.MaxReplayLagLsn >= 300L);

        Assert.Throws<StrataStorageException>(() =>
        {
            _ = monitor.RecordStandbyProgress("standby_fast", 300, 300, 300, 30_000, 7_500);
        });
        Assert.Throws<StrataStorageException>(() =>
        {
            _ = monitor.GetStandbyMetricsOrThrow("unknown_standby", 7_500);
        });
    }

    [Fact]
    public void EndToEnd_WalFileLogShippingFromPublisherThroughStandbyToMonitorAndPruning()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"strata-wal-repl-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string walPath = Path.Combine(tempDir, "primary.wal");

        try
        {
            using WriteAheadLog wal = WriteAheadLog.OpenOrCreate(walPath);
            _ = wal.Append(1, WalRecordType.Begin, string.Empty, 0);
            _ = wal.Append(1, WalRecordType.Insert, "ledger", 10, Encoding.UTF8.GetBytes("debit=50"));
            _ = wal.Append(1, WalRecordType.Commit, string.Empty, 0);
            _ = wal.Append(2, WalRecordType.Begin, string.Empty, 0);
            _ = wal.Append(2, WalRecordType.Insert, "ledger", 11, Encoding.UTF8.GetBytes("credit=50"));
            _ = wal.Append(2, WalRecordType.Commit, string.Empty, 0);

            WalReplicationPublisher publisher = new();
            int imported = publisher.PublishFromWal(wal);
            Assert.Equal(6, imported);

            _ = publisher.RegisterStandby("replica_east", startFromLsn: 1, currentTick: 100);
            StandbyApplyCoordinator standby = new("replica_east");
            ReplicationLagMonitor lagMonitor = new();
            lagMonitor.RecordPrimaryProgress(publisher.LastPublishedLsn, 4096, timestampMs: 1_000);

            ShippedWalPacket packet1 = publisher.ShipNextBatch("replica_east", maxRecords: 3);
            ShippedWalPacket packet2 = publisher.ShipNextBatch("replica_east", maxRecords: 3);

            _ = standby.IngestStreamChunk(packet1.WireFrame.AsSpan(0, 25));
            _ = standby.IngestStreamChunk(packet1.WireFrame.AsSpan(25));
            _ = standby.IngestStreamChunk(packet2.WireFrame);

            StandbyFeedbackSnapshot fb = standby.GetFeedbackSnapshot();
            Assert.True(fb.IsConsistentForReads);
            Assert.Equal(6L, fb.AppliedLsn);
            Assert.Equal(6, standby.GetAppliedRecords().Count);

            _ = publisher.AcknowledgeFeedback("replica_east", fb.ReceivedLsn, fb.FlushedLsn, fb.AppliedLsn, currentTick: 150);
            Assert.True(publisher.EvaluateSynchronousCommit(6, SynchronousCommitMode.RemoteApply).IsSatisfied);

            StandbyLagMetrics lag = lagMonitor.RecordStandbyProgress("replica_east", fb.ReceivedLsn, fb.FlushedLsn, fb.AppliedLsn, 4096, sampleTimestampMs: 1_100);
            Assert.Equal(0L, lag.ReplayLagLsn);
            Assert.Equal(ReplicationHealthState.Healthy, lag.Health);

            int pruned = publisher.PruneShippedWindow();
            Assert.Equal(5, pruned);
            Assert.Equal(6L, publisher.OldestRetainedLsn);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
