using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Strata.Core.Transactions.Undo;
using Xunit;

namespace Strata.Core.Tests.Transactions.Undo;

public sealed class UndoManagementTests
{
    [Fact]
    public void Allocator_AllocatesRecyclesAndTracksGenerations()
    {
        var allocator = new UndoSegmentPageAllocator(pageSizeBytes: 4096, extentSizePages: 4, maxPages: 8);

        UndoPageAllocation p0 = allocator.AllocatePage(segmentId: 1, ownerTxId: 100);
        UndoPageAllocation p1 = allocator.AllocatePage(segmentId: 1, ownerTxId: 101);
        Assert.Equal(0, p0.PageId);
        Assert.Equal(4096, p1.PageOffsetBytes);
        Assert.Equal(4, allocator.TotalCapacityPages);
        Assert.Equal(2, allocator.FreePageCount);
        Assert.Equal(2, allocator.AllocatedPageCount);

        allocator.FreePage(p0.PageId);
        UndoPageAllocation reused = allocator.AllocatePage(segmentId: 2, ownerTxId: 200);
        Assert.Equal(p0.PageId, reused.PageId);
        Assert.True(reused.Generation > p0.Generation);
        Assert.True(allocator.TryGetAllocation(reused.PageId, out UndoPageAllocation fetched));
        Assert.Equal(2, fetched.SegmentId);
        Assert.Equal(0.25, allocator.ComputeUtilization(), precision: 6);
    }

    [Fact]
    public void Allocator_ContiguousRunQuarantineAndCapacityExhaustion()
    {
        var allocator = new UndoSegmentPageAllocator(pageSizeBytes: 1024, extentSizePages: 2, maxPages: 6);
        IReadOnlyList<UndoPageAllocation> run = allocator.AllocateContiguousPages(segmentId: 3, ownerTxId: 50, count: 3);

        Assert.Equal(3, run.Count);
        Assert.Equal(new[] { 0, 1, 2 }, run.Select(static r => r.PageId).ToArray());

        allocator.QuarantinePage(run[1].PageId);
        Assert.False(allocator.TryGetAllocation(run[1].PageId, out _));
        Assert.Throws<InvalidOperationException>(() => allocator.FreePage(run[1].PageId));

        int freed = allocator.ReleaseSegmentPages(3);
        Assert.Equal(2, freed);
        Assert.Empty(allocator.GetSegmentPages(3));

        Assert.Throws<InvalidOperationException>(() => allocator.AllocateContiguousPages(segmentId: 4, ownerTxId: 99, count: 6));
    }

    [Fact]
    public void RollbackSegmentHeader_SlotLifecycleAndSerializationRoundTrip()
    {
        var header = new RollbackSegmentHeader(segmentId: 7, maxSlots: 8);
        Assert.True(header.TryAcquireFreeSlot(txId: 10, firstPageId: 100, out int slot0));
        header.BindSlot(slotIndex: 3, txId: 20, firstPageId: 200);
        header.AdvanceSlotTail(slot0, newLastPageId: 105, addedRecords: 12);
        header.ReleaseSlot(slot0, enqueueToHistory: true);
        header.UpdateCheckpointLsn(4096);

        byte[] bytes = header.Serialize();
        RollbackSegmentHeader restored = RollbackSegmentHeader.Deserialize(bytes);

        Assert.Equal(7, restored.SegmentId);
        Assert.Equal(8, restored.MaxSlots);
        Assert.Equal(1, restored.ActiveSlotCount);
        Assert.Equal(1, restored.HistoryLength);
        Assert.Equal(100, restored.HistoryHeadPageId);
        Assert.Equal(105, restored.HistoryTailPageId);
        Assert.Equal(4096, restored.LastCheckpointLsn);
        Assert.Equal(20, restored.GetSlot(3).TxId);
        Assert.False(restored.GetSlot(slot0).IsActive);
    }

    [Fact]
    public void RollbackSegmentHeader_EnforcesTransitionsAndChecksum()
    {
        var header = new RollbackSegmentHeader(segmentId: 2, maxSlots: 4);
        header.BindSlot(0, txId: 15, firstPageId: 10);
        header.TransitionState(RollbackSegmentState.Draining);

        Assert.Throws<InvalidOperationException>(() => header.BindSlot(1, txId: 16, firstPageId: 11));
        Assert.Throws<InvalidOperationException>(() => header.TransitionState(RollbackSegmentState.Truncating));

        header.ReleaseSlot(0, enqueueToHistory: true);
        header.TransitionState(RollbackSegmentState.Truncating);
        Assert.Throws<InvalidOperationException>(() => header.TransitionState(RollbackSegmentState.Offline));

        header.RecordPurgeProgress(purgedTxId: 15, reclaimedHistoryEntries: 1, newHeadPageId: -1);
        header.TransitionState(RollbackSegmentState.Offline);
        Assert.Equal(RollbackSegmentState.Offline, header.State);

        byte[] payload = header.Serialize();
        payload[20] ^= 0xFF;
        Assert.Throws<InvalidDataException>(() => RollbackSegmentHeader.Deserialize(payload));
    }

    [Fact]
    public void UndoRecordBinaryCodec_EncodesDecodesAndChainsRecords()
    {
        var codec = new UndoRecordBinaryCodec();
        var rec1 = new UndoRecord(
            UndoRecordKind.Update,
            TxId: 123456,
            RowId: 9876,
            TableId: 42,
            PrevPageId: -1,
            PrevOffset: -1,
            new[]
            {
                new UndoColumnDelta(0, false, new byte[] { 1, 2, 3, 4 }),
                new UndoColumnDelta(2, true, Array.Empty<byte>())
            });
        var rec2 = new UndoRecord(
            UndoRecordKind.DeleteMark,
            TxId: 123457,
            RowId: 9876,
            TableId: 42,
            PrevPageId: 12,
            PrevOffset: 512,
            Array.Empty<UndoColumnDelta>());

        byte[] enc1 = codec.Encode(rec1);
        byte[] enc2 = codec.Encode(rec2);
        Assert.Equal(codec.EstimateEncodedSize(rec1), enc1.Length);

        byte[] combined = new byte[enc1.Length + enc2.Length];
        enc1.CopyTo(combined, 0);
        enc2.CopyTo(combined, enc1.Length);

        IReadOnlyList<UndoRecord> chain = codec.DecodeChain(combined);
        Assert.Equal(2, chain.Count);
        Assert.Equal(123456, chain[0].TxId);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, chain[0].Columns[0].OldValue);
        Assert.True(chain[0].Columns[1].IsNull);
        Assert.Equal(UndoRecordKind.DeleteMark, chain[1].Kind);
        Assert.Equal(12, chain[1].PrevPageId);
    }

    [Fact]
    public void UndoRecordBinaryCodec_DetectsCorruptionAndTruncation()
    {
        var codec = new UndoRecordBinaryCodec();
        var rec = new UndoRecord(UndoRecordKind.Insert, TxId: 1, RowId: 5, TableId: 1, -1, -1, Array.Empty<UndoColumnDelta>());
        byte[] encoded = codec.Encode(rec);

        Assert.False(codec.TryDecode(encoded.AsSpan(0, encoded.Length - 2), out _, out _));

        byte[] corrupted = encoded.ToArray();
        corrupted[^1] ^= 0x55;
        Assert.Throws<InvalidDataException>(() => codec.Decode(corrupted));
    }

    [Fact]
    public void PurgeWorkerCoordinator_RespectsWatermarkExclusivityAndStaleReclaim()
    {
        var coordinator = new PurgeWorkerCoordinator(maxConcurrentWorkers: 2, exclusivePerSegment: true);
        coordinator.EnqueueHistory(new PurgeWorkItem(1, 10, 0, 1, 5, 1));
        coordinator.EnqueueHistory(new PurgeWorkItem(1, 20, 2, 3, 8, 2));
        coordinator.EnqueueHistory(new PurgeWorkItem(2, 25, 4, 5, 6, 3));
        coordinator.EnqueueHistory(new PurgeWorkItem(3, 50, 6, 7, 4, 4));
        coordinator.UpdateReadViewWatermark(30);

        DateTimeOffset t0 = new(2026, 12, 30, 10, 0, 0, TimeSpan.Zero);
        Assert.True(coordinator.TryClaimNextBatch("w1", 2, t0, out IReadOnlyList<PurgeClaim> w1Claims));
        Assert.Equal(2, w1Claims.Count);
        Assert.All(w1Claims, static c => Assert.Equal(1, c.Item.SegmentId));

        Assert.True(coordinator.TryClaimNextBatch("w2", 5, t0, out IReadOnlyList<PurgeClaim> w2Claims));
        Assert.Single(w2Claims);
        Assert.Equal(2, w2Claims[0].Item.SegmentId);

        Assert.False(coordinator.TryClaimNextBatch("w3", 1, t0, out _));

        coordinator.CompleteBatch("w1", w1Claims, reclaimedBytes: 8192, reclaimedRecords: 13);
        int reclaimed = coordinator.ReclaimStaleClaims(TimeSpan.FromSeconds(30), t0.AddSeconds(45));
        Assert.Equal(1, reclaimed);

        PurgeWorkerStats stats = coordinator.GetStats();
        Assert.Equal(2, stats.TotalCompleted);
        Assert.Equal(1, stats.TotalStaleReclaimed);
        Assert.Equal(2, stats.PendingItems);
        Assert.Equal(8192, stats.ReclaimedBytes);
        Assert.Equal(13, stats.ReclaimedRecords);
    }

    [Fact]
    public void LongUndoChainCompactor_PinsReadViewSnapshotsAndRelinks()
    {
        var compactor = new LongUndoChainCompactor(triggerThreshold: 4, minRetainedVersions: 1);
        UndoChainNode[] chain =
        {
            new(106, 60, "row-A", new byte[100], false, 105),
            new(105, 50, "row-A", new byte[100], false, 104),
            new(104, 40, "row-A", new byte[100], false, 103),
            new(103, 30, "row-A", new byte[100], false, 102),
            new(102, 20, "row-A", new byte[100], false, 101),
            new(101, 10, "row-A", new byte[100], false, -1)
        };

        Assert.True(compactor.ShouldCompact(chain));
        CompactionResult result = compactor.Compact(chain, new long[] { 35, 55 });

        Assert.Equal(new long[] { 106, 105, 104, 103 }, result.Chain.Select(static n => n.VersionId).ToArray());
        Assert.Equal(105, result.Chain[0].PrevVersionId);
        Assert.Equal(-1, result.Chain[^1].PrevVersionId);
        Assert.Equal(2, result.Report.DroppedVersions);
        Assert.Equal(200, result.Report.BytesReclaimed);
    }

    [Fact]
    public void LongUndoChainCompactor_RejectsBrokenLinkAndCycle()
    {
        var compactor = new LongUndoChainCompactor(triggerThreshold: 3, minRetainedVersions: 1);
        UndoChainNode[] broken =
        {
            new(10, 5, "k", new byte[] { 1 }, false, 999),
            new(9, 4, "k", new byte[] { 1 }, false, -1)
        };
        Assert.Throws<InvalidOperationException>(() => compactor.ValidateChain(broken));

        UndoChainNode[] duplicate =
        {
            new(10, 5, "k", new byte[] { 1 }, false, 10),
            new(10, 4, "k", new byte[] { 1 }, false, -1)
        };
        Assert.Throws<InvalidOperationException>(() => compactor.ValidateChain(duplicate));
    }
}
