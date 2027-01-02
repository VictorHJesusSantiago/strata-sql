using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Storage;
using Strata.Core.Storage.Checksums;
using Strata.Core.Storage.Forensics;
using Xunit;

namespace Strata.Core.Tests.Storage.Forensics;

public sealed class ForensicsTests
{
    private static byte[] CreateHealthySlottedPage(int pageSize = 4096)
    {
        byte[] buffer = new byte[pageSize];
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(0, 4), PageId.Invalid.Value);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(4, 2), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(6, 2), 24);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(8, 2), 3996);

        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(16, 2), 4046);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(18, 2), 50);

        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(20, 2), 3996);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(22, 2), 50);
        return buffer;
    }

    private static DatabaseHeaderSnapshot CreateValidHeader(
        Guid dbId,
        long totalPages = 128,
        long checkpointLsn = 500,
        ushort version = 2,
        int pageSize = 4096,
        uint flags = 1,
        uint encryptionEpoch = 1,
        long createdTicks = 638700000000000000L)
    {
        DatabaseHeaderSnapshot draft = new(
            HeaderBackupComparator.ExpectedMagic,
            version,
            pageSize,
            totalPages,
            checkpointLsn,
            checkpointLsn - 50,
            flags,
            dbId,
            encryptionEpoch,
            createdTicks,
            0u);
        uint crc = HeaderBackupComparator.ComputeSnapshotChecksum(draft);
        return draft with { Checksum = crc };
    }

    [Fact]
    public void CorruptSlotScanner_HealthyPageAndOverlappingSlots_DetectedProperly()
    {
        CorruptSlotScanner scanner = new();
        byte[] healthy = CreateHealthySlottedPage();
        SlotScanReport healthyReport = scanner.ScanPage(healthy, pageId: 7);

        Assert.True(healthyReport.IsHealthy);
        Assert.Equal(2, healthyReport.ActiveSlotCount);
        Assert.Equal(100, healthyReport.LivePayloadBytes);
        Assert.Equal(0.0, scanner.ComputeFragmentationRatio(healthy), precision: 4);

        byte[] corrupt = CreateHealthySlottedPage();
        BinaryPrimitives.WriteUInt16LittleEndian(corrupt.AsSpan(20, 2), 4030);
        BinaryPrimitives.WriteUInt16LittleEndian(corrupt.AsSpan(22, 2), 30);
        SlotScanReport corruptReport = scanner.ScanPage(corrupt, pageId: 8);

        Assert.False(corruptReport.IsHealthy);
        Assert.Contains(corruptReport.Anomalies, static a => a.Kind == SlotAnomalyKind.PayloadOverlapsAnotherSlot);
        Assert.Contains("CORRUPT", CorruptSlotScanner.FormatSummary(corruptReport));
    }

    [Fact]
    public void CorruptSlotScanner_InvalidArgumentsAndHeaderBounds_Handled()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new CorruptSlotScanner(pageSize: 16));
        CorruptSlotScanner scanner = new();
        Assert.Throws<ArgumentException>(() => scanner.ScanPage(new byte[128]));

        byte[] badHeader = new byte[4096];
        BinaryPrimitives.WriteUInt16LittleEndian(badHeader.AsSpan(4, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(badHeader.AsSpan(6, 2), 3000);
        BinaryPrimitives.WriteUInt16LittleEndian(badHeader.AsSpan(8, 2), 2000);
        BinaryPrimitives.WriteUInt16LittleEndian(badHeader.AsSpan(16, 2), 5000);
        BinaryPrimitives.WriteUInt16LittleEndian(badHeader.AsSpan(18, 2), 20);

        SlotScanReport report = scanner.ScanPage(badHeader, pageId: 1);
        Assert.False(report.IsHealthy);
        Assert.Contains(report.Anomalies, static a => a.Kind == SlotAnomalyKind.InvalidHeaderBounds);
        Assert.Contains(report.Anomalies, static a => a.Kind == SlotAnomalyKind.OffsetOutOfBounds);
    }

    [Fact]
    public void PageLinkChainRepairer_DetectsAndRepairsCycleAndPrevMismatch()
    {
        PageLinkChainRepairer repairer = new();
        Dictionary<int, PageLinkNode> nodes = new()
        {
            [1] = new PageLinkNode(1, 2, PrevPageId: 99),
            [2] = new PageLinkNode(2, 3, PrevPageId: 1),
            [3] = new PageLinkNode(3, 2, PrevPageId: 2)
        };

        ChainDiagnosticReport before = repairer.AnalyzeChain(nodes, headPageId: 1);
        Assert.False(before.IsHealthy);
        Assert.NotNull(before.Cycle);
        Assert.Equal(2, before.Cycle.EntryPageId);
        Assert.Contains(before.Anomalies, static a => a.Kind == ChainAnomalyKind.CycleDetected);
        Assert.Contains(before.Anomalies, static a => a.Kind == ChainAnomalyKind.HeadHasPrevPointer);

        ChainRepairResult repaired = repairer.RepairChain(nodes, headPageId: 1);
        Assert.True(repaired.PostRepairReport.IsHealthy);
        Assert.Equal(new[] { 1, 2, 3 }, repaired.RepairedOrder);
        Assert.Equal(-1, nodes[1].PrevPageId);
        Assert.Equal(-1, nodes[3].NextPageId);
        Assert.True(repaired.Actions.Count >= 2);
    }

    [Fact]
    public void PageLinkChainRepairer_MissingHeadAndDanglingLink_Handled()
    {
        PageLinkChainRepairer repairer = new();
        Dictionary<int, PageLinkNode> nodes = new()
        {
            [10] = new PageLinkNode(10, 404, PrevPageId: -1)
        };

        ChainDiagnosticReport missingHead = repairer.AnalyzeChain(nodes, headPageId: 999);
        Assert.False(missingHead.IsHealthy);
        Assert.Contains(missingHead.Anomalies, static a => a.Kind == ChainAnomalyKind.MissingHead);

        ChainRepairResult repaired = repairer.RepairChain(nodes, headPageId: 10);
        Assert.True(repaired.PostRepairReport.IsHealthy);
        Assert.Equal(-1, nodes[10].NextPageId);
    }

    [Fact]
    public void OrphanPageFinder_IdentifiesOrphansComponentsAndFreeConflicts()
    {
        OrphanPageFinder finder = new();
        int[] allocated = { 1, 2, 3, 10, 11, 12, 20 };
        int[] roots = { 1 };
        int[] freeList = { 3, 99 };
        Dictionary<int, IReadOnlyList<int>> adjacency = new()
        {
            [1] = new[] { 2, 3, 777 },
            [10] = new[] { 11 },
            [11] = new[] { 12 }
        };

        OrphanAnalysisReport report = finder.Analyze(allocated, roots, adjacency, freeList);
        Assert.False(report.IsClean);
        Assert.Equal(new[] { 1, 2, 3 }, report.ReachablePages);
        Assert.Equal(new[] { 10, 11, 12, 20 }, report.OrphanPages);
        Assert.Equal(new[] { 3 }, report.FreeListConflicts);
        Assert.Equal(new[] { 99 }, report.UnallocatedFreeEntries);
        Assert.Contains(report.MissingReferences, static r => r.SourcePageId == 1 && r.MissingTargetPageId == 777);
        Assert.Equal(2, report.OrphanComponents.Count);
        Assert.Equal(16384L, OrphanPageFinder.ComputeReclaimableBytes(report, 4096));
        Assert.Equal(new[] { 10, 11, 12, 20 }, OrphanPageFinder.SuggestSafeReclaimSet(report));
    }

    [Fact]
    public void ChecksumMismatchLocator_LocatesCorruptSectorsAndClassifiesPatterns()
    {
        ChecksumMismatchLocator locator = new(sectorSize: 512);
        byte[] reference = new byte[2048];
        for (int i = 0; i < reference.Length; i++)
        {
            reference[i] = (byte)((i * 13 + 7) & 0xFF);
        }

        uint fullChecksum = Crc32CastagnoliChecksum.Compute(reference);
        uint[] expectedSectors = locator.ComputeSectorChecksums(reference);
        Assert.True(locator.VerifyPage(reference, fullChecksum, pageId: 4).IsValid);

        byte[] bitFlipped = (byte[])reference.Clone();
        bitFlipped[600] ^= 0x04;
        SectorMismatchReport sectorReport = locator.LocateCorruptSectors(bitFlipped, expectedSectors, pageId: 4);
        Assert.False(sectorReport.IsIntact);
        Assert.Single(sectorReport.CorruptSectors);
        Assert.Equal(1, sectorReport.CorruptSectors[0].SectorIndex);
        Assert.Equal(600, ChecksumMismatchLocator.FindFirstMismatchOffset(bitFlipped, reference));

        IReadOnlyList<ByteDiffRange> bitRanges = ChecksumMismatchLocator.LocateByteDiffRanges(bitFlipped, reference);
        Assert.Equal(CorruptionPatternKind.SingleBitFlip, ChecksumMismatchLocator.ClassifyCorruptionPattern(bitRanges, reference.Length));

        byte[] zeroed = (byte[])reference.Clone();
        Array.Clear(zeroed, 1024, 64);
        IReadOnlyList<ByteDiffRange> zeroRanges = ChecksumMismatchLocator.LocateByteDiffRanges(zeroed, reference);
        Assert.Equal(CorruptionPatternKind.ZeroedRegion, ChecksumMismatchLocator.ClassifyCorruptionPattern(zeroRanges, reference.Length));
        Assert.Throws<ArgumentException>(() => locator.LocateCorruptSectors(bitFlipped, new uint[2]));
    }

    [Fact]
    public void HeaderBackupComparator_ComparesSnapshotsBuffersAndRestorability()
    {
        HeaderBackupComparator comparator = new();
        Guid dbId = Guid.NewGuid();
        DatabaseHeaderSnapshot primary = CreateValidHeader(dbId, totalPages: 256, checkpointLsn: 900);
        DatabaseHeaderSnapshot identicalBackup = CreateValidHeader(dbId, totalPages: 256, checkpointLsn: 900);

        byte[] primaryBuf = new byte[HeaderBackupComparator.SerializedHeaderSize];
        byte[] backupBuf = new byte[HeaderBackupComparator.SerializedHeaderSize];
        HeaderBackupComparator.SerializeHeader(primary, primaryBuf);
        HeaderBackupComparator.SerializeHeader(identicalBackup, backupBuf);

        HeaderComparisonReport exact = comparator.CompareBuffers(primaryBuf, backupBuf);
        Assert.True(exact.AreIdentical);
        Assert.Equal(HeaderRestorabilityStatus.ExactMatch, HeaderBackupComparator.EvaluateRestorability(exact));

        DatabaseHeaderSnapshot olderBackup = CreateValidHeader(dbId, totalPages: 200, checkpointLsn: 700, version: 1);
        HeaderComparisonReport migration = comparator.CompareSnapshots(primary, olderBackup);
        Assert.Equal(HeaderRestorabilityStatus.RequiresMigration, migration.Restorability);
        Assert.Equal(200L, migration.LsnDelta);

        DatabaseHeaderSnapshot wrongDb = CreateValidHeader(Guid.NewGuid(), totalPages: 256, checkpointLsn: 900);
        HeaderComparisonReport incompatible = comparator.CompareSnapshots(primary, wrongDb);
        Assert.Equal(HeaderRestorabilityStatus.Incompatible, incompatible.Restorability);

        DatabaseHeaderSnapshot corruptedBackup = identicalBackup with { Checksum = identicalBackup.Checksum ^ 0xFFu };
        HeaderComparisonReport corrupted = comparator.CompareSnapshots(primary, corruptedBackup);
        Assert.Equal(HeaderRestorabilityStatus.Corrupted, corrupted.Restorability);
        Assert.Throws<ArgumentException>(() => HeaderBackupComparator.DeserializeHeader(new byte[16]));
    }
}
