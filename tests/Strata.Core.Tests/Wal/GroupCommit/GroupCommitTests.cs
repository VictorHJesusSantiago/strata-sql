using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Strata.Core.Storage;
using Strata.Core.Wal;
using Strata.Core.Wal.GroupCommit;
using Xunit;

namespace Strata.Core.Tests.Wal.GroupCommit;

public sealed class GroupCommitTests : IDisposable
{
    private readonly string _tempDir;

    public GroupCommitTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"strata_gc_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void WalGroupCommitBuffer_BatchesBySiblingsAndDelayAndRoundTripsFrame()
    {
        WalGroupCommitBuffer buffer = new(
            initialNextLsn: 100,
            maxBufferBytes: 64 * 1024,
            maxBatchBytes: 8 * 1024,
            maxBatchRecords: 10,
            minCommitSiblings: 2,
            commitDelayTicks: 50);

        long lsn1 = buffer.AppendRecord(1, WalRecordType.Begin, string.Empty, 0, null, currentTicks: 10);
        long lsn2 = buffer.AppendRecord(1, WalRecordType.Insert, "orders", 42, [1, 2, 3, 4], currentTicks: 12);
        Assert.Equal(100L, lsn1);
        Assert.Equal(101L, lsn2);

        GroupCommitTicket ticket1 = buffer.AppendCommitAndAwait(1, currentTicks: 15);
        Assert.False(ticket1.IsSatisfied);
        Assert.Equal(GroupCommitTriggerReason.None, buffer.EvaluateFlushTrigger(currentTicks: 30));
        Assert.Null(buffer.TryFlushBatch(currentTicks: 30));

        GroupCommitTicket ticket2 = buffer.AppendCommitAndAwait(2, currentTicks: 35);
        Assert.Equal(GroupCommitTriggerReason.CommitSiblingsReached, buffer.EvaluateFlushTrigger(currentTicks: 35));

        GroupCommitFlushBatch? batch = buffer.TryFlushBatch(currentTicks: 35);
        Assert.NotNull(batch);
        Assert.Equal(1L, batch.BatchId);
        Assert.Equal(100L, batch.MinLsn);
        Assert.Equal(103L, batch.MaxLsn);
        Assert.Equal(4, batch.RecordCount);
        Assert.Equal(2, batch.CommitRecordCount);
        Assert.Equal(2, batch.SatisfiedTicketCount);
        Assert.Equal(GroupCommitTriggerReason.CommitSiblingsReached, batch.TriggerReason);

        Assert.True(buffer.IsTicketSatisfied(ticket1.TicketId));
        Assert.True(buffer.IsTicketSatisfied(ticket2.TicketId));
        Assert.True(buffer.TryGetTicket(ticket2.TicketId, out GroupCommitTicket? updatedTicket2));
        Assert.NotNull(updatedTicket2);
        Assert.Equal(1L, updatedTicket2.FlushedInBatchId);

        IReadOnlyList<WalRecord> decoded = WalGroupCommitBuffer.DecodeBatchFrame(
            batch.FrameBytes,
            out long decodedBatchId,
            out long minLsn,
            out long maxLsn);
        Assert.Equal(1L, decodedBatchId);
        Assert.Equal(100L, minLsn);
        Assert.Equal(103L, maxLsn);
        Assert.Equal(4, decoded.Count);
        Assert.Equal("orders", decoded[1].TableName);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, decoded[1].Payload);

        long lsnAfter = buffer.AppendRecord(3, WalRecordType.Insert, "items", 7, [9, 8], currentTicks: 100);
        Assert.Equal(GroupCommitTriggerReason.None, buffer.EvaluateFlushTrigger(currentTicks: 120));
        Assert.Equal(GroupCommitTriggerReason.CommitDelayExpired, buffer.EvaluateFlushTrigger(currentTicks: 150));
        GroupCommitFlushBatch? delayed = buffer.TryFlushBatch(currentTicks: 150);
        Assert.NotNull(delayed);
        Assert.Equal(lsnAfter, delayed.MinLsn);
        Assert.Equal(GroupCommitTriggerReason.CommitDelayExpired, delayed.TriggerReason);

        GroupCommitTicket immediate = buffer.RegisterCommitWaiter(3, lsnAfter, currentTicks: 160);
        Assert.True(immediate.IsSatisfied);
        Assert.Equal(0L, immediate.FlushedInBatchId);

        GroupCommitBufferStats stats = buffer.GetStats();
        Assert.Equal(2L, stats.TotalFlushedBatches);
        Assert.Equal(5L, stats.TotalFlushedRecords);
        Assert.Equal(1L, stats.TotalPiggybackedCommits);
        Assert.Equal(4, stats.MaxObservedBatchRecords);
    }

    [Fact]
    public void WalGroupCommitBuffer_FlushesToWalHandlesCrashResetAndValidationErrors()
    {
        string walPath = Path.Combine(_tempDir, "group_commit.wal");
        using WriteAheadLog wal = WriteAheadLog.OpenOrCreate(walPath);

        WalGroupCommitBuffer buffer = new(
            initialNextLsn: 1,
            maxBufferBytes: 2048,
            maxBatchBytes: 512,
            maxBatchRecords: 3,
            minCommitSiblings: 4,
            commitDelayTicks: 1000);

        for (int i = 1; i <= 5; i++)
        {
            buffer.AppendRecord(i, WalRecordType.Insert, "ledger", i, new byte[40], currentTicks: i);
        }

        Assert.Equal(GroupCommitTriggerReason.MaxRecordsReached, buffer.EvaluateFlushTrigger(currentTicks: 10));
        IReadOnlyList<GroupCommitFlushBatch> allBatches = buffer.FlushAll(currentTicks: 10);
        Assert.Equal(2, allBatches.Count);
        Assert.Equal(3, allBatches[0].RecordCount);
        Assert.Equal(2, allBatches[1].RecordCount);

        GroupCommitTicket lostTicket = buffer.AppendCommitAndAwait(99, currentTicks: 20);
        Assert.Equal(6L, buffer.DurableLsn + 1);
        int discarded = buffer.ClearUnflushedRecords();
        Assert.Equal(1, discarded);
        Assert.Equal(6L, buffer.NextLsn);
        Assert.False(buffer.TryGetTicket(lostTicket.TicketId, out _));

        buffer.StageExistingRecord(new WalRecord(10, 10, WalRecordType.Insert, "users", 55, [7, 7]), currentTicks: 25);
        Assert.Equal(11L, buffer.NextLsn);

        GroupCommitFlushBatch? persisted = buffer.FlushToWal(wal, currentTicks: 30, force: true);
        Assert.NotNull(persisted);
        IReadOnlyList<WalRecord> walRecords = wal.ReadAllRecords();
        Assert.Single(walRecords);
        Assert.Equal("users", walRecords[0].TableName);

        Assert.False(buffer.TryAppendRecord(11, WalRecordType.Insert, "big", 1, new byte[3000], 35, out long rejectedLsn));
        Assert.Equal(0L, rejectedLsn);
        Assert.Equal(1L, buffer.GetStats().RejectedWrites);
        Assert.Throws<StrataStorageException>(() => buffer.AppendRecord(11, WalRecordType.Insert, "big", 1, new byte[3000], 35));
        Assert.Throws<InvalidOperationException>(() =>
            buffer.StageExistingRecord(new WalRecord(5, 11, WalRecordType.Insert, "t", 1, Array.Empty<byte>())));

        byte[] corruptedFrame = persisted.FrameBytes.ToArray();
        corruptedFrame[^1] ^= 0xFF;
        Assert.Throws<StrataStorageException>(() =>
            WalGroupCommitBuffer.DecodeBatchFrame(corruptedFrame, out _, out _, out _));

        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new WalGroupCommitBuffer(initialNextLsn: 0); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new WalGroupCommitBuffer(maxBufferBytes: 512); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new WalGroupCommitBuffer(maxBufferBytes: 2048, maxBatchBytes: 4096); });
    }

    [Fact]
    public void SyncCommitFencePolicy_EvaluatesAllLevelsAndQuorumModes()
    {
        SyncCommitFencePolicy policy = new(
            defaultLevel: SyncCommitLevel.RemoteFlush,
            selectionMode: SyncStandbySelectionMode.AnyN,
            requiredQuorumCount: 2,
            staleReplicaTimeoutTicks: 100);

        policy.RegisterOrUpdateReplica("rep-a", priority: 1, isSyncCandidate: true, currentTicks: 0);
        policy.RegisterOrUpdateReplica("rep-b", priority: 2, isSyncCandidate: true, currentTicks: 0);
        policy.RegisterOrUpdateReplica("rep-c", priority: 3, isSyncCandidate: true, currentTicks: 0);
        policy.RegisterOrUpdateReplica("async-d", priority: 4, isSyncCandidate: false, currentTicks: 0);

        policy.AdvanceLocalFlush(150);
        policy.ReportReplicaProgress("rep-a", writeLsn: 150, flushLsn: 140, applyLsn: 110, currentTicks: 20);
        policy.ReportReplicaProgress("rep-b", writeLsn: 150, flushLsn: 150, applyLsn: 120, currentTicks: 20);
        policy.ReportReplicaProgress("rep-c", writeLsn: 120, flushLsn: 100, applyLsn: 90, currentTicks: 20);
        policy.ReportReplicaProgress("async-d", writeLsn: 150, flushLsn: 150, applyLsn: 150, currentTicks: 20);

        Assert.True(policy.EvaluateFence(200, currentTicks: 25, SyncCommitLevel.Off).IsSatisfied);
        Assert.True(policy.EvaluateFence(150, currentTicks: 25, SyncCommitLevel.Local).IsSatisfied);
        Assert.False(policy.EvaluateFence(160, currentTicks: 25, SyncCommitLevel.Local).IsSatisfied);

        SyncFenceDecision remoteWrite = policy.EvaluateFence(150, currentTicks: 25, SyncCommitLevel.RemoteWrite);
        Assert.True(remoteWrite.IsSatisfied);
        Assert.Equal(150L, remoteWrite.EffectiveReplicaQuorumLsn);

        SyncFenceDecision remoteFlush = policy.EvaluateFence(145, currentTicks: 25);
        Assert.False(remoteFlush.IsSatisfied);
        Assert.Equal(140L, remoteFlush.EffectiveReplicaQuorumLsn);
        Assert.Contains("rep-a", remoteFlush.BlockingReplicas);
        Assert.Contains("rep-b", remoteFlush.SatisfyingReplicas);

        SyncFenceDecision remoteApply = policy.EvaluateFence(110, currentTicks: 25, SyncCommitLevel.RemoteApply);
        Assert.True(remoteApply.IsSatisfied);
        Assert.Equal(110L, remoteApply.EffectiveReplicaQuorumLsn);

        policy.UpdatePolicy(SyncCommitLevel.RemoteFlush, SyncStandbySelectionMode.FirstN, requiredQuorumCount: 2);
        policy.MarkReplicaDisconnected("rep-a");
        SyncFenceDecision firstN = policy.EvaluateFence(100, currentTicks: 25);
        Assert.True(firstN.IsSatisfied);
        Assert.Equal(100L, firstN.EffectiveReplicaQuorumLsn);

        policy.UpdatePolicy(SyncCommitLevel.RemoteFlush, SyncStandbySelectionMode.AllRequired, requiredQuorumCount: 1);
        SyncFenceDecision allReq = policy.EvaluateFence(100, currentTicks: 25);
        Assert.False(allReq.IsSatisfied);
        Assert.Contains("rep-a", allReq.BlockingReplicas);
    }

    [Fact]
    public void SyncCommitFencePolicy_ReleasesWaitersTracksTimeoutsDegradesAndRejectsViolations()
    {
        SyncCommitFencePolicy policy = new(
            defaultLevel: SyncCommitLevel.RemoteFlush,
            selectionMode: SyncStandbySelectionMode.FirstN,
            requiredQuorumCount: 1,
            staleReplicaTimeoutTicks: 50,
            allowLocalFallbackOnQuorumLoss: true);

        policy.RegisterOrUpdateReplica("rep-1", priority: 1, isSyncCandidate: true, currentTicks: 10);
        PendingSyncCommitWaiter w1 = policy.AwaitFence(transactionId: 10, commitLsn: 100, currentTicks: 10);
        PendingSyncCommitWaiter w2 = policy.AwaitFence(transactionId: 11, commitLsn: 200, currentTicks: 15);
        PendingSyncCommitWaiter w3 = policy.AwaitFence(transactionId: 12, commitLsn: 250, currentTicks: 18);
        Assert.True(policy.CancelWaiter(w3.TicketId));

        policy.AdvanceLocalFlush(150);
        Assert.Empty(policy.ReleaseSatisfiedCommits(currentTicks: 30));

        policy.ReportReplicaProgress("rep-1", writeLsn: 150, flushLsn: 120, applyLsn: 80, currentTicks: 35);
        IReadOnlyList<ReleasedSyncCommit> released = policy.ReleaseSatisfiedCommits(currentTicks: 40);
        Assert.Single(released);
        Assert.Equal(w1.TicketId, released[0].TicketId);
        Assert.Equal(30L, released[0].WaitTicks);
        Assert.False(released[0].DegradedToLocal);

        IReadOnlyList<PendingSyncCommitWaiter> timedOut = policy.FindTimedOutWaiters(currentTicks: 120, maxWaitTicks: 80);
        Assert.Single(timedOut);
        Assert.Equal(w2.TicketId, timedOut[0].TicketId);

        policy.AdvanceLocalFlush(200);
        IReadOnlyList<ReleasedSyncCommit> degraded = policy.ReleaseSatisfiedCommits(currentTicks: 120);
        Assert.Single(degraded);
        Assert.True(degraded[0].DegradedToLocal);
        Assert.Equal(200L, policy.ComputeSafeClusterSyncLsn(currentTicks: 120));

        SyncFencePolicyStats stats = policy.GetStats();
        Assert.Equal(2L, stats.TotalReleasedCommits);
        Assert.Equal(1L, stats.TotalDegradedCommits);
        Assert.Equal(105L, stats.MaxObservedWaitTicks);

        Assert.Throws<ArgumentException>(() =>
            policy.ReportReplicaProgress("rep-1", writeLsn: 100, flushLsn: 110, applyLsn: 50, currentTicks: 125));
        Assert.Throws<InvalidOperationException>(() =>
            policy.ReportReplicaProgress("rep-1", writeLsn: 140, flushLsn: 120, applyLsn: 80, currentTicks: 125));
        Assert.Throws<InvalidOperationException>(() =>
            policy.ReportReplicaProgress("unknown", writeLsn: 10, flushLsn: 10, applyLsn: 10, currentTicks: 125));
        Assert.Throws<InvalidOperationException>(() => policy.AdvanceLocalFlush(100));
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new SyncCommitFencePolicy(requiredQuorumCount: 0); });
    }

    [Fact]
    public void WalCompressionFilter_CompressesSparseAndStructuredPayloadsAndRestoresRecords()
    {
        WalCompressionFilter filter = new(
            preferredCodec: WalCompressionCodec.AutoBest,
            minPayloadBytes: 64,
            minSavingsRatio: 0.15);

        byte[] sparsePayload = new byte[512];
        sparsePayload[0] = 0xAB;
        sparsePayload[255] = 0xCD;
        sparsePayload[511] = 0xEF;

        WalFilteredPayload sparseEnvelope = filter.CompressToEnvelope(sparsePayload, WalRecordType.Insert);
        Assert.Equal(WalCompressionOutcome.Compressed, sparseEnvelope.Outcome);
        Assert.Equal(WalCompressionCodec.ZeroRunRle, sparseEnvelope.AppliedCodec);
        Assert.True(sparseEnvelope.EncodedSize < 64);
        Assert.Equal(sparsePayload, filter.DecompressEnvelope(sparseEnvelope.EnvelopeBytes));

        byte[] structuredPayload = Encoding.UTF8.GetBytes(
            string.Concat(Enumerable.Repeat("{\"table\":\"orders\",\"status\":\"CONFIRMED\",\"amount\":19950}", 8)));
        WalFilteredPayload lz4Envelope = filter.CompressToEnvelope(structuredPayload, WalRecordType.Insert);
        Assert.Equal(WalCompressionOutcome.Compressed, lz4Envelope.Outcome);
        Assert.Equal(WalCompressionCodec.Lz4Block, lz4Envelope.AppliedCodec);
        Assert.Equal(structuredPayload, filter.DecompressEnvelope(lz4Envelope.EnvelopeBytes));

        WalRecord rawRecord = new(42, 7, WalRecordType.Insert, "events", 99, structuredPayload);
        WalFilteredRecordResult filtered = filter.FilterRecord(rawRecord);
        Assert.Equal(WalCompressionOutcome.Compressed, filtered.Outcome);
        Assert.True(WalCompressionFilter.HasEnvelopeMagic(filtered.Record.Payload));
        WalRecord restored = filter.RestoreRecord(filtered.Record);
        Assert.Equal(structuredPayload, restored.Payload);

        WalRecord[] batch =
        [
            new(1, 1, WalRecordType.Begin, string.Empty, 0, sparsePayload),
            new(2, 1, WalRecordType.Insert, "pages", 10, sparsePayload),
            new(3, 1, WalRecordType.Insert, "pages", 11, Encoding.UTF8.GetBytes("tiny"))
        ];
        IReadOnlyList<WalFilteredRecordResult> filteredBatch = filter.FilterBatch(batch);
        Assert.Equal(WalCompressionOutcome.BypassedRecordType, filteredBatch[0].Outcome);
        Assert.Equal(WalCompressionOutcome.Compressed, filteredBatch[1].Outcome);
        Assert.Equal(WalCompressionOutcome.BypassedTooSmall, filteredBatch[2].Outcome);

        IReadOnlyList<WalRecord> restoredBatch = filter.RestoreBatch(filteredBatch.Select(static r => r.Record));
        Assert.Equal(sparsePayload, restoredBatch[1].Payload);
        Assert.Equal(Encoding.UTF8.GetBytes("tiny"), restoredBatch[2].Payload);
    }

    [Fact]
    public void WalCompressionFilter_HandlesIncompressibleDisabledAndCorruptEnvelopes()
    {
        WalCompressionFilter filter = new(
            preferredCodec: WalCompressionCodec.AutoBest,
            minPayloadBytes: 32,
            minSavingsRatio: 0.10);

        byte[] randomBytes = new byte[256];
        new Random(12345).NextBytes(randomBytes);

        WalFilteredPayload incompressible = filter.CompressToEnvelope(randomBytes, WalRecordType.Insert);
        Assert.Equal(WalCompressionOutcome.BypassedIncompressible, incompressible.Outcome);
        Assert.Equal(WalCompressionCodec.None, incompressible.AppliedCodec);
        Assert.Equal(randomBytes, filter.DecompressEnvelope(incompressible.EnvelopeBytes));

        WalCompressionFilter disabledFilter = new(preferredCodec: WalCompressionCodec.None);
        WalFilteredPayload disabled = disabledFilter.CompressToEnvelope(new byte[256], WalRecordType.Insert);
        Assert.Equal(WalCompressionOutcome.BypassedDisabled, disabled.Outcome);
        Assert.Equal(new byte[256], disabledFilter.DecompressEnvelope(disabled.EnvelopeBytes));

        WalCompressionStats stats = filter.GetStats();
        Assert.Equal(1L, stats.EvaluatedCount);
        Assert.Equal(1L, stats.BypassedIncompressibleCount);
        filter.ResetStats();
        Assert.Equal(0L, filter.GetStats().EvaluatedCount);

        byte[] valid = filter.CompressToEnvelope(new byte[128], WalRecordType.Insert).EnvelopeBytes;
        byte[] badCrc = valid.ToArray();
        badCrc[^1] ^= 0x01;
        Assert.Throws<StrataStorageException>(() => filter.DecompressEnvelope(badCrc));

        byte[] badMagic = valid.ToArray();
        badMagic[0] = 0x00;
        Assert.Throws<StrataStorageException>(() => filter.DecompressEnvelope(badMagic));
        Assert.Throws<StrataStorageException>(() => filter.DecompressEnvelope(new byte[4]));
        Assert.Throws<StrataStorageException>(() => WalCompressionFilter.DecodeZeroRunRle(new byte[] { 0x85, 0x01 }, 10));

        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new WalCompressionFilter(minSavingsRatio: 1.0); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new WalCompressionFilter(maxPayloadBytes: 1024); });
    }

    [Fact]
    public void CorruptFrameQuarantine_DetectsTornTailChecksumLsnRegressionAndResyncs()
    {
        CorruptFrameQuarantine quarantine = new(
            maxEntries: 16,
            maxTotalCapturedBytes: 16 * 1024,
            maxSnippetBytes: 256,
            checksumKind: WalFrameChecksumKind.Fnv1a);

        byte[] f1 = CorruptFrameQuarantine.BuildValidWalFrame(
            new WalRecord(1, 1, WalRecordType.Begin, string.Empty, 0, Array.Empty<byte>()));
        byte[] f2 = CorruptFrameQuarantine.BuildValidWalFrame(
            new WalRecord(2, 1, WalRecordType.Insert, "acct", 10, [1, 2, 3]));
        byte[] f3 = CorruptFrameQuarantine.BuildValidWalFrame(
            new WalRecord(3, 1, WalRecordType.Commit, string.Empty, 0, Array.Empty<byte>()));

        byte[] tornStream = f1.Concat(f2).Concat(f3.Take(12)).ToArray();
        StreamQuarantineScanResult tornResult = quarantine.ScanStreamAndQuarantine(
            tornStream,
            baseStreamOffset: 1024,
            expectedMinLsn: 1,
            currentTicks: 100,
            resyncMode: StreamResyncMode.StopAtFirstCorruption);

        Assert.Equal(2, tornResult.ValidRecordCount);
        Assert.Equal(1, tornResult.QuarantinedFrameCount);
        Assert.True(tornResult.StoppedOnTornTail);
        Assert.Equal(WalCorruptionReason.TruncatedPayload, tornResult.NewlyQuarantined[0].Reason);
        Assert.Equal(QuarantineSeverity.Warning, tornResult.NewlyQuarantined[0].Severity);
        Assert.Equal(1024L + f1.Length + f2.Length, tornResult.NewlyQuarantined[0].StreamOffset);

        byte[] badCrcF2 = f2.ToArray();
        badCrcF2[^2] ^= 0x7E;
        byte[] midCorruptStream = f1.Concat(badCrcF2).Concat(f3).ToArray();

        StreamQuarantineScanResult resyncResult = quarantine.ScanStreamAndQuarantine(
            midCorruptStream,
            baseStreamOffset: 0,
            expectedMinLsn: 1,
            currentTicks: 200,
            resyncMode: StreamResyncMode.ScanForwardToNextValidFrame);

        Assert.Equal(2, resyncResult.ValidRecordCount);
        Assert.Equal(1L, resyncResult.ValidRecords[0].Lsn);
        Assert.Equal(3L, resyncResult.ValidRecords[1].Lsn);
        Assert.Equal(1, resyncResult.ResyncSkips);
        Assert.Equal(WalCorruptionReason.ChecksumMismatch, resyncResult.NewlyQuarantined[0].Reason);

        byte[] regressedF3 = CorruptFrameQuarantine.BuildValidWalFrame(
            new WalRecord(1, 2, WalRecordType.Insert, "acct", 11, [5]));
        byte[] regressionStream = f1.Concat(f2).Concat(regressedF3).ToArray();
        StreamQuarantineScanResult regResult = quarantine.ScanStreamAndQuarantine(regressionStream, currentTicks: 300);
        Assert.Equal(WalCorruptionReason.LsnRegression, regResult.NewlyQuarantined[0].Reason);
        Assert.Equal(QuarantineSeverity.Critical, regResult.NewlyQuarantined[0].Severity);

        byte[] invalidLengthFrame = new byte[40];
        BinaryPrimitives.WriteInt32LittleEndian(invalidLengthFrame.AsSpan(0, 4), 4);
        StreamQuarantineScanResult invalidLenResult = quarantine.ScanStreamAndQuarantine(invalidLengthFrame, currentTicks: 310);
        Assert.Equal(WalCorruptionReason.InvalidLength, invalidLenResult.NewlyQuarantined[0].Reason);

        byte[] badUtf8Frame = CorruptFrameQuarantine.BuildValidWalFrame(
            new WalRecord(1, 1, WalRecordType.Insert, "ab", 9, Array.Empty<byte>()));
        badUtf8Frame[25] = 0xFF;
        badUtf8Frame[26] = 0xFE;
        uint fnv = 2166136261u;
        for (int i = 4; i < badUtf8Frame.Length - 4; i++)
        {
            fnv ^= badUtf8Frame[i];
            fnv *= 16777619u;
        }
        BinaryPrimitives.WriteUInt32LittleEndian(badUtf8Frame.AsSpan(badUtf8Frame.Length - 4, 4), fnv);
        StreamQuarantineScanResult badUtf8Result = quarantine.ScanStreamAndQuarantine(badUtf8Frame, currentTicks: 320);
        Assert.Equal(WalCorruptionReason.MalformedTableName, badUtf8Result.NewlyQuarantined[0].Reason);
    }

    [Fact]
    public void CorruptFrameQuarantine_EnforcesCapacityEvictionLifecycleAndCrc32C()
    {
        CorruptFrameQuarantine bounded = new(
            maxEntries: 2,
            maxTotalCapturedBytes: 256,
            maxSnippetBytes: 64,
            evictOldestWhenFull: true,
            checksumKind: WalFrameChecksumKind.Crc32Castagnoli);

        byte[] crc32Frame = CorruptFrameQuarantine.BuildValidWalFrame(
            new WalRecord(10, 5, WalRecordType.Insert, "items", 88, [10, 20, 30]),
            WalFrameChecksumKind.Crc32Castagnoli);
        StreamQuarantineScanResult clean = bounded.ScanStreamAndQuarantine(crc32Frame, expectedMinLsn: 10, currentTicks: 50);
        Assert.Equal(1, clean.ValidRecordCount);
        Assert.Equal(0, clean.QuarantinedFrameCount);

        QuarantinedWalFrame q1 = bounded.QuarantineFrame(
            new byte[32], 0, 100, WalCorruptionReason.ChecksumMismatch, QuarantineSeverity.Error, 10, "frame 1");
        QuarantinedWalFrame q2 = bounded.QuarantineFrame(
            new byte[32], 100, 100, WalCorruptionReason.InvalidLength, QuarantineSeverity.Error, 20, "frame 2");
        Assert.True(bounded.Acknowledge(q1.QuarantineId, "verified offline"));

        QuarantinedWalFrame q1Dup = bounded.QuarantineFrame(
            new byte[32], 0, 100, WalCorruptionReason.ChecksumMismatch, QuarantineSeverity.Error, 25, "frame 1 dup");
        Assert.Equal(q1.QuarantineId, q1Dup.QuarantineId);

        QuarantinedWalFrame q3 = bounded.QuarantineFrame(
            new byte[32], 200, 100, WalCorruptionReason.InvalidRecordType, QuarantineSeverity.Error, 30, "frame 3");

        Assert.False(bounded.TryGetEntry(q1.QuarantineId, out _));
        Assert.True(bounded.TryGetEntry(q2.QuarantineId, out _));
        Assert.True(bounded.TryGetEntry(q3.QuarantineId, out _));

        QuarantineSummary summary = bounded.GetSummary();
        Assert.Equal(2, summary.ActiveEntryCount);
        Assert.Equal(1L, summary.EvictedCount);

        string report = bounded.FormatForensicReport(q3.QuarantineId);
        Assert.Contains("InvalidRecordType", report);
        Assert.Contains("Hex Snippet", report);

        Assert.True(bounded.MarkPurged(q2.QuarantineId));
        Assert.Equal(1, bounded.PurgeResolved(olderThanOrEqualTicks: 25));

        CorruptFrameQuarantine strict = new(maxEntries: 1, maxTotalCapturedBytes: 64, maxSnippetBytes: 32, evictOldestWhenFull: false);
        _ = strict.QuarantineFrame(new byte[16], 0, 16, WalCorruptionReason.TruncatedHeader, QuarantineSeverity.Warning, 1, "first");
        Assert.Throws<StrataStorageException>(() =>
            strict.QuarantineFrame(new byte[16], 16, 16, WalCorruptionReason.TruncatedHeader, QuarantineSeverity.Warning, 2, "overflow"));
    }

    [Fact]
    public void WalRetentionPolicy_ComputesHorizonAcrossAllPinsAndReclaimsSafely()
    {
        WalRetentionPolicy policy = new(
            maxTotalWalBytes: 10_000,
            minKeepBytes: 2_000,
            minSegmentRetentionTicks: 50,
            highWatermarkRatio: 0.70,
            requireArchiveCompletion: true);

        policy.RegisterSegment(new WalSegmentDescriptor(1, 1, 100, 2_000, CreatedAtTicks: 0, IsSealed: true, IsArchived: true, ContainsCheckpoint: true));
        policy.RegisterSegment(new WalSegmentDescriptor(2, 101, 200, 2_000, CreatedAtTicks: 10, IsSealed: true, IsArchived: true, ContainsCheckpoint: false));
        policy.RegisterSegment(new WalSegmentDescriptor(3, 201, 300, 2_000, CreatedAtTicks: 20, IsSealed: true, IsArchived: false, ContainsCheckpoint: false));
        policy.RegisterSegment(new WalSegmentDescriptor(4, 301, 400, 2_000, CreatedAtTicks: 30, IsSealed: false, IsArchived: false, ContainsCheckpoint: false));

        policy.AdvanceCheckpointRedoLsn(350);
        policy.SetOldestActiveTransactionLsn(260);
        policy.RegisterOrAdvanceSlot("replica_1", restartLsn: 150, confirmedFlushLsn: 180, currentTicks: 100);
        policy.AddBackupPin("nightly_pitr", pinnedLsn: 120, currentTicks: 100, expiresAtTicks: 150);

        WalRetentionPlan pinLimited = policy.EvaluateRetention(currentTicks: 100);
        Assert.Equal(120L, pinLimited.Horizon.SafeTruncationLsn);
        Assert.Equal(RetentionPinSource.BackupPin, pinLimited.Horizon.LimitingSource);
        Assert.Single(pinLimited.ReclaimableSegments);
        Assert.Equal(1L, pinLimited.ReclaimableSegments[0].SegmentId);
        Assert.Equal(RetentionPressureLevel.Elevated, pinLimited.PressureLevel);

        Assert.Equal(1, policy.PruneExpiredPins(currentTicks: 160));
        WalTruncationHorizon slotLimited = policy.ComputeSafeTruncationLsn(currentTicks: 160);
        Assert.Equal(150L, slotLimited.SafeTruncationLsn);
        Assert.Equal(RetentionPinSource.ReplicationSlot, slotLimited.LimitingSource);

        policy.RegisterOrAdvanceSlot("replica_1", restartLsn: 280, confirmedFlushLsn: 280, currentTicks: 170);
        WalTruncationHorizon archiverLimited = policy.ComputeSafeTruncationLsn(currentTicks: 170);
        Assert.Equal(201L, archiverLimited.SafeTruncationLsn);
        Assert.Equal(RetentionPinSource.Archiver, archiverLimited.LimitingSource);

        Assert.Equal(1, policy.MarkArchivedThrough(300));
        WalTruncationHorizon txLimited = policy.ComputeSafeTruncationLsn(currentTicks: 170);
        Assert.Equal(260L, txLimited.SafeTruncationLsn);
        Assert.Equal(RetentionPinSource.ActiveTransaction, txLimited.LimitingSource);

        policy.SetOldestActiveTransactionLsn(null);
        policy.RegisterOrAdvanceSlot("replica_1", restartLsn: 350, confirmedFlushLsn: 350, currentTicks: 180);
        WalTruncationHorizon minKeepLimited = policy.ComputeSafeTruncationLsn(currentTicks: 180);
        Assert.Equal(301L, minKeepLimited.SafeTruncationLsn);
        Assert.Equal(RetentionPinSource.MinKeepSize, minKeepLimited.LimitingSource);

        WalReclamationResult partial = policy.ApplyReclamation(currentTicks: 180, targetFreeBytes: 2_000);
        Assert.Single(partial.ReclaimedSegments);
        Assert.Equal(2_000L, partial.FreedBytes);
        Assert.Equal(6_000L, partial.RemainingBytes);
        Assert.Equal(101L, partial.EarliestAvailableLsn);

        WalReclamationResult rest = policy.ApplyReclamation(currentTicks: 180);
        Assert.Equal(2, rest.ReclaimedSegments.Count);
        Assert.Equal(2_000L, rest.RemainingBytes);
        Assert.Equal(301L, rest.EarliestAvailableLsn);
    }

    [Fact]
    public void WalRetentionPolicy_DetectsStaleSlotsPressureDeficitAndValidationErrors()
    {
        WalRetentionPolicy strictPolicy = new(
            maxTotalWalBytes: 5_000,
            minKeepBytes: 0,
            requireArchiveCompletion: false,
            ignoreStaleSlotsInTruncation: true,
            maxSlotLagBytes: 3_000,
            maxInactiveSlotTicks: 100);

        strictPolicy.RegisterSegment(new WalSegmentDescriptor(1, 1, 100, 3_000, 0, IsSealed: true, IsArchived: false, ContainsCheckpoint: false));
        strictPolicy.RegisterSegment(new WalSegmentDescriptor(2, 101, 200, 3_000, 0, IsSealed: true, IsArchived: false, ContainsCheckpoint: false));
        strictPolicy.AdvanceCheckpointRedoLsn(150);
        strictPolicy.RegisterOrAdvanceSlot("lagging_slot", restartLsn: 50, confirmedFlushLsn: 60, currentTicks: 10, isActive: false);

        WalRetentionPlan plan = strictPolicy.EvaluateRetention(currentTicks: 200);
        Assert.Single(plan.StaleSlots);
        Assert.Equal("lagging_slot", plan.StaleSlots[0].SlotId);
        Assert.Equal(150L, plan.Horizon.SafeTruncationLsn);
        Assert.Single(plan.ReclaimableSegments);
        Assert.Equal(RetentionPressureLevel.Critical, plan.PressureLevel);
        Assert.Equal(0L, plan.SpaceDeficitBytes);

        Assert.True(strictPolicy.SealSegment(2, finalEndLsn: 220, finalSizeBytes: 3_200, containsCheckpoint: true));
        Assert.True(strictPolicy.SetSlotActivity("lagging_slot", isActive: true, currentTicks: 210));
        Assert.True(strictPolicy.DropSlot("lagging_slot"));

        Assert.Throws<InvalidOperationException>(() =>
            strictPolicy.RegisterSegment(new WalSegmentDescriptor(3, 90, 150, 1000, 0, true, true, false)));
        Assert.Throws<InvalidOperationException>(() => strictPolicy.AdvanceCheckpointRedoLsn(100));
        strictPolicy.RegisterOrAdvanceSlot("s1", 100, 100, 10);
        Assert.Throws<InvalidOperationException>(() =>
            strictPolicy.RegisterOrAdvanceSlot("s1", 50, 100, 20));
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new WalRetentionPolicy(maxTotalWalBytes: 512); });
    }
}
