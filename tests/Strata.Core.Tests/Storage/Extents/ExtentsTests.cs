using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Strata.Core.Storage;
using Strata.Core.Storage.Extents;
using Xunit;

namespace Strata.Core.Tests.Storage.Extents;

public sealed class ExtentsTests : IDisposable
{
    private readonly string _tempDir;

    public ExtentsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"strata_b12_ext_{Guid.NewGuid():N}");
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
    public void BitmapExtentAllocator_AllocatesAcrossWordBoundariesAndCoalescesOnFree()
    {
        BitmapExtentAllocator allocator = new(totalPages: 140, pagesPerExtent: 8);
        Assert.Equal(18, allocator.ExtentCount);
        Assert.Equal(140, allocator.FreePages);

        allocator.ReserveRange(0, 4);
        Assert.True(allocator.IsPageAllocated(0));
        Assert.False(allocator.IsPageAllocated(4));

        ExtentAllocation ext1 = allocator.AllocateExtent();
        Assert.Equal(1, ext1.ExtentId);
        Assert.Equal(8, ext1.StartPageId);
        Assert.Equal(8, ext1.PageCount);
        Assert.True(ext1.IsFullExtent);

        ExtentAllocation bigRun = allocator.AllocateContiguousPages(70);
        Assert.Equal(16, bigRun.StartPageId);
        Assert.Equal(70, bigRun.PageCount);
        Assert.True(allocator.IsPageAllocated(63));
        Assert.True(allocator.IsPageAllocated(64));
        Assert.True(allocator.IsPageAllocated(85));

        allocator.FreePageRange(20, 10);
        allocator.FreePageRange(30, 10);
        Assert.Contains(allocator.ListFreeRuns(), static r => r.StartPageId == 20 && r.PageCount == 20);

        BitmapAllocatorStats stats = allocator.GetStats();
        Assert.Equal(140, stats.TotalPages);
        Assert.Equal(62, stats.AllocatedPages);
        Assert.Equal(78, stats.FreePages);
        Assert.Equal(54, stats.LargestFreeRunPages);
        Assert.True(stats.FragmentationRatio > 0.0);
    }

    [Fact]
    public void BitmapExtentAllocator_SerializesRoundTripAndRejectsInvalidOps()
    {
        BitmapExtentAllocator original = new(totalPages: 72, pagesPerExtent: 8);
        original.AllocateExtent();
        original.AllocateContiguousPages(12);
        original.FreePageRange(2, 4);

        byte[] snapshot = original.Serialize();
        BitmapExtentAllocator restored = BitmapExtentAllocator.Deserialize(snapshot);
        Assert.Equal(original.AllocatedPages, restored.AllocatedPages);
        Assert.Equal(original.FreePages, restored.FreePages);
        Assert.False(restored.IsPageAllocated(3));
        Assert.True(restored.IsPageAllocated(19));

        byte[] tampered = (byte[])snapshot.Clone();
        tampered[^1] ^= 0xFF;
        Assert.Throws<StrataStorageException>(() => { _ = BitmapExtentAllocator.Deserialize(tampered); });

        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new BitmapExtentAllocator(0, 8); });
        Assert.Throws<StrataStorageException>(() => restored.ReserveRange(0, 4));
        Assert.Throws<StrataStorageException>(() => restored.FreePageRange(2, 2));
        Assert.False(restored.TryAllocateContiguousPages(100, out _));
        Assert.Throws<StrataStorageException>(() => { _ = restored.AllocateContiguousPages(100); });
    }

    [Fact]
    public void ExtentDirectoryManager_TranslatesCoalescesTruncatesAndSerializes()
    {
        ExtentDirectoryManager directory = new();
        directory.RegisterExtent(extentId: 10, segmentId: 1, physicalStartPage: 100, pageCount: 8, SegmentKind.Heap);
        directory.RegisterExtent(extentId: 11, segmentId: 1, physicalStartPage: 108, pageCount: 8, SegmentKind.Heap);
        directory.RegisterExtent(extentId: 12, segmentId: 1, physicalStartPage: 200, pageCount: 4, SegmentKind.Heap);
        directory.RegisterExtent(extentId: 20, segmentId: 2, physicalStartPage: 300, pageCount: 8, SegmentKind.Index);

        Assert.Equal(105, directory.TranslateLogicalPage(1, 5).Value);
        Assert.Equal(202, directory.TranslateLogicalPage(1, 18).Value);

        Assert.True(directory.TryFindOwnerByPhysicalPage(new PageId(112), out ExtentDescriptor? owner));
        Assert.NotNull(owner);
        Assert.Equal(11, owner.ExtentId);
        Assert.Equal(1, owner.SegmentId);

        int merged = directory.CoalesceSegmentExtents(1);
        Assert.Equal(1, merged);
        Assert.Equal(2, directory.GetSegmentExtents(1).Count);
        Assert.Equal(16, directory.GetSegmentExtents(1)[0].PageCount);

        IReadOnlyList<PhysicalExtentSlice> truncated = directory.TruncateSegment(1, retainedLogicalPages: 12);
        Assert.Equal(2, truncated.Count);
        Assert.Equal(new PhysicalExtentSlice(112, 4), truncated[0]);
        Assert.Equal(new PhysicalExtentSlice(200, 4), truncated[1]);
        Assert.Equal(12, directory.GetSegmentSummary(1).TotalPages);

        byte[] bytes = directory.Serialize();
        ExtentDirectoryManager reloaded = ExtentDirectoryManager.Deserialize(bytes);
        Assert.Equal(directory.ExtentCount, reloaded.ExtentCount);
        Assert.Equal(303, reloaded.TranslateLogicalPage(2, 3).Value);

        Assert.Throws<StrataStorageException>(() =>
            { _ = reloaded.RegisterExtent(99, 1, physicalStartPage: 105, pageCount: 4, SegmentKind.Heap); });
        Assert.Throws<StrataStorageException>(() =>
            { _ = reloaded.RegisterExtent(98, 1, physicalStartPage: 400, pageCount: 4, SegmentKind.Index); });
        Assert.Throws<StrataStorageException>(() => { _ = reloaded.TranslateLogicalPage(1, 99); });
    }

    [Fact]
    public void TempSpillFileManager_ManagesQuotaIntegrityReadbackAndCleanup()
    {
        string spillDir = Path.Combine(_tempDir, "spills");
        string orphanPath = Path.Combine(spillDir, "strata_spill_orphan_old.tmp");

        using (TempSpillFileManager mgr = new(spillDir, maxTotalSpillBytes: 512, ioBufferBytes: 4096))
        {
            long run1 = mgr.CreateRun("sort_run_1", SpillPurpose.ExternalSort);
            byte[] blockA = Enumerable.Range(0, 120).Select(static i => (byte)(i & 0xFF)).ToArray();
            byte[] blockB = Enumerable.Range(50, 180).Select(static i => (byte)((i * 3) & 0xFF)).ToArray();

            mgr.AppendBlock(run1, blockA);
            mgr.AppendBlock(run1, blockB);
            mgr.FlushRun(run1);

            Assert.Throws<StrataStorageException>(() => { _ = mgr.AppendBlock(run1, new byte[250]); });
            Assert.Equal(blockB, mgr.ReadBlock(run1, 1));
            Assert.Equal(2, mgr.ReadAllBlocks(run1).Count);

            SpillRunInfo info = mgr.GetRunInfo(run1);
            Assert.Equal(2, info.BlockCount);

            File.WriteAllBytes(orphanPath, new byte[] { 1, 2, 3 });
            File.SetLastWriteTimeUtc(orphanPath, DateTime.UtcNow.AddMinutes(-10));
            int cleaned = mgr.CleanupOrphanedFiles(TimeSpan.FromMinutes(1));
            Assert.Equal(1, cleaned);
            Assert.False(File.Exists(orphanPath));
            Assert.True(File.Exists(info.FilePath));

            mgr.ReleaseRun(run1);
            Assert.False(File.Exists(info.FilePath));
            Assert.Equal(0, mgr.GetUsage().ActiveBytes);
            Assert.Throws<StrataStorageException>(() => { _ = mgr.ReadBlock(run1, 0); });

            long run2 = mgr.CreateRun("hash_part_0", SpillPurpose.HashJoinPartition);
            byte[] payload2 = new byte[] { 9, 8, 7, 6 };
            mgr.AppendBlock(run2, payload2);
            string snapshotPath = Path.Combine(_tempDir, "spill_snapshot.tmp");
            mgr.ExportRunSnapshot(run2, snapshotPath);

            IReadOnlyList<byte[]> snapshotBlocks = TempSpillFileManager.ReadSpillFileBlocks(snapshotPath);
            Assert.Single(snapshotBlocks);
            Assert.Equal(payload2, snapshotBlocks[0]);

            using (FileStream corruptStream = new(snapshotPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                corruptStream.Seek(12, SeekOrigin.Begin);
                int b = corruptStream.ReadByte();
                corruptStream.Seek(12, SeekOrigin.Begin);
                corruptStream.WriteByte((byte)(b ^ 0xFF));
            }
            Assert.Throws<StrataStorageException>(() => { _ = TempSpillFileManager.ReadSpillFileBlocks(snapshotPath); });
        }

        Assert.Empty(Directory.GetFiles(spillDir, "strata_spill_*.tmp"));
    }

    [Fact]
    public void ReadAheadPrefetchPlanner_DetectsForwardBackwardStridedAndThrottles()
    {
        ReadAheadPrefetchPlanner planner = new(
            minSequentialStreak: 3,
            initialPrefetchDepth: 4,
            maxPrefetchDepth: 16,
            pagesPerExtent: 8);

        Assert.Empty(planner.ObserveRead(1, new PageId(10), 200, 64).PagesToPrefetch);
        Assert.Empty(planner.ObserveRead(1, new PageId(11), 200, 64).PagesToPrefetch);

        PrefetchPlan fwd1 = planner.ObserveRead(1, new PageId(12), 200, 64);
        Assert.Equal(AccessPatternKind.SequentialForward, fwd1.Pattern);
        Assert.Equal(new[] { 13, 14, 15, 16 }, fwd1.PagesToPrefetch.Select(static p => p.Value).ToArray());

        PrefetchPlan fwd2 = planner.ObserveRead(1, new PageId(13), 200, 64);
        Assert.Equal(8, fwd2.EffectiveDepth);
        Assert.Equal(17, fwd2.PagesToPrefetch[0].Value);
        Assert.Equal(23, fwd2.PagesToPrefetch[^1].Value);

        PrefetchPlan throttled = planner.ObserveRead(1, new PageId(14), 200, freeBufferFrames: 4);
        Assert.True(throttled.ThrottledByPressure);
        Assert.Equal(2, throttled.EffectiveDepth);

        planner.ObserveRead(2, new PageId(50), 200, 64);
        planner.ObserveRead(2, new PageId(49), 200, 64);
        PrefetchPlan bwd = planner.ObserveRead(2, new PageId(48), 200, 64);
        Assert.Equal(AccessPatternKind.SequentialBackward, bwd.Pattern);
        Assert.Equal(new[] { 44, 45, 46, 47 }, bwd.PagesToPrefetch.Select(static p => p.Value).ToArray());

        planner.ObserveRead(3, new PageId(5), 200, 64);
        planner.ObserveRead(3, new PageId(10), 200, 64);
        PrefetchPlan strided = planner.ObserveRead(3, new PageId(15), 200, 64);
        Assert.Equal(AccessPatternKind.Strided, strided.Pattern);
        Assert.Equal(5, strided.Stride);
        Assert.Equal(new[] { 20, 25, 30, 35 }, strided.PagesToPrefetch.Select(static p => p.Value).ToArray());

        IReadOnlyList<PageRangeRun> merged = ReadAheadPrefetchPlanner.MergeAdjacentRanges(
            new[] { new PageId(5), new PageId(3), new PageId(4), new PageId(9), new PageId(10) },
            maxGapPages: 0);
        Assert.Equal(2, merged.Count);
        Assert.Equal(new PageRangeRun(3, 3), merged[0]);
        Assert.Equal(new PageRangeRun(9, 2), merged[1]);

        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = planner.ObserveRead(1, PageId.Invalid, 100, 8); });
        Assert.Throws<StrataStorageException>(() => { _ = planner.GetStreamStats(999); });

        foreach (PageId page in strided.PagesToPrefetch)
        {
            planner.NotifyBufferEviction(3, page);
        }
        PrefetchStreamStats stridedStats = planner.GetStreamStats(3);
        Assert.Equal(4, stridedStats.PrefetchWaste);
        Assert.Equal(0.0, stridedStats.AccuracyRatio);
    }

    [Fact]
    public void DirectIoBufferAligner_AlignsMemoryHandlesRmwAndValidatesArguments()
    {
        DirectIoBufferAligner aligner = new(sectorSize: 512);
        Assert.Equal(512L, aligner.AlignDown(700));
        Assert.Equal(1024L, aligner.AlignUp(700));

        AlignedTransferPlan plan = aligner.PlanTransfer(fileOffset: 600, byteLength: 500);
        Assert.Equal(512L, plan.AlignedOffset);
        Assert.Equal(1024, plan.AlignedLength);
        Assert.Equal(88, plan.LeadingPadBytes);
        Assert.Equal(436, plan.TrailingPadBytes);
        Assert.True(plan.RequiresBounceBuffer);

        using (AlignedIoBuffer buf = aligner.AllocateAlignedBuffer(700))
        {
            Assert.Equal(1024, buf.Length);
            Assert.True(buf.IsAddressAligned);
            Assert.Equal(0UL, buf.AlignedAddress % 512UL);
        }

        IReadOnlyList<AlignedTransferPlan> chunks = aligner.SplitIntoAlignedChunks(100, 1400, 512);
        Assert.Equal(1400, chunks.Sum(static c => c.RequestedLength));
        Assert.All(chunks, static c => Assert.True(c.AlignedLength <= 512));

        string filePath = Path.Combine(_tempDir, "directio.bin");
        byte[] initial = Enumerable.Repeat((byte)0xA5, 2048).ToArray();
        File.WriteAllBytes(filePath, initial);

        using FileStream fs = new(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        byte[] patch = Enumerable.Range(0, 300).Select(static i => (byte)(i & 0x7F)).ToArray();
        aligner.WriteAligned(fs, fileOffset: 600, patch);

        byte[] readBack = new byte[300];
        aligner.ReadExactAligned(fs, fileOffset: 600, readBack);
        Assert.Equal(patch, readBack);

        byte[] prefix = new byte[88];
        aligner.ReadExactAligned(fs, fileOffset: 512, prefix);
        Assert.All(prefix, static b => Assert.Equal((byte)0xA5, b));

        byte[] suffix = new byte[124];
        aligner.ReadExactAligned(fs, fileOffset: 900, suffix);
        Assert.All(suffix, static b => Assert.Equal((byte)0xA5, b));

        AlignedIoBuffer disposableBuf = aligner.AllocateAlignedBuffer(512);
        disposableBuf.Dispose();
        Assert.Throws<ObjectDisposedException>(() => { _ = disposableBuf.Span.Length; });
        Assert.Throws<EndOfStreamException>(() => aligner.ReadExactAligned(fs, 1900, new byte[512]));
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new DirectIoBufferAligner(1000); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = aligner.AlignDown(-1); });
    }
}
