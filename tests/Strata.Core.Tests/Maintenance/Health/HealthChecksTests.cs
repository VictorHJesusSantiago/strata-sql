using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Maintenance.Health;
using Xunit;

namespace Strata.Core.Tests.Maintenance.Health;

public sealed class HealthChecksTests
{
    private static byte[] CreateValidPage(long pageId, uint epoch = 1, int size = 256, ushort slotCount = 0)
    {
        var page = new byte[size];
        ushort freeStart = (ushort)(CorruptionScrubbingScanner.HeaderSizeBytes + (slotCount * CorruptionScrubbingScanner.SlotEntrySizeBytes));
        ushort freeEnd = (ushort)(size - CorruptionScrubbingScanner.TrailerSizeBytes);
        CorruptionScrubbingScanner.StampPageHeaderAndTrailer(
            page,
            CorruptionScrubbingScanner.DefaultMagic,
            pageId,
            epoch,
            freeStart,
            freeEnd,
            slotCount);
        return page;
    }

    private static byte[] CreateScrubberPage(int size, bool corruptChecksum = false)
    {
        var page = new byte[size];
        for (int i = 0; i < size - 4; i++)
        {
            page[i] = (byte)((i * 31 + 7) & 0xFF);
        }

        uint checksum = CorruptionScrubbingScanner.ComputeChecksum(page.AsSpan(0, size - 4));
        if (corruptChecksum)
        {
            checksum ^= 0x00FF00FFu;
        }

        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(size - 4, 4), checksum);
        return page;
    }

    [Fact]
    public void CorruptionScanner_AcceptsValidPageAndDetectsMultipleCorruptionKinds()
    {
        var scanner = new CorruptionScrubbingScanner(expectedPageSize: 256);
        byte[] validPage = CreateValidPage(pageId: 10, epoch: 7, size: 256);
        Assert.Empty(scanner.ScanSinglePage(10, validPage));

        byte[] tornPage = CreateValidPage(pageId: 11, epoch: 3, size: 256);
        BinaryPrimitives.WriteUInt32LittleEndian(tornPage.AsSpan(256 - 8, 4), 4u);
        IReadOnlyList<PageScanFinding> tornFindings = scanner.ScanSinglePage(11, tornPage);
        Assert.Contains(tornFindings, static f => f.Kind == CorruptionKind.TornWrite);
        Assert.Contains(tornFindings, static f => f.Kind == CorruptionKind.ChecksumMismatch);

        var zeroPage = new byte[256];
        IReadOnlyList<PageScanFinding> zeroFindings = scanner.ScanSinglePage(12, zeroPage);
        Assert.Single(zeroFindings);
        Assert.Equal(CorruptionKind.UnexpectedZeroPage, zeroFindings[0].Kind);

        var wrongLength = new byte[128];
        Assert.Equal(CorruptionKind.InvalidLength, scanner.ScanSinglePage(13, wrongLength)[0].Kind);
    }

    [Fact]
    public void CorruptionScanner_DetectsOverlappingSlotsAndBadFreeSpace()
    {
        var scanner = new CorruptionScrubbingScanner(expectedPageSize: 256);
        byte[] page = CreateValidPage(pageId: 2, epoch: 1, size: 256, slotCount: 2);
        ushort tupleStart = 180;
        BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(18, 2), tupleStart);
        BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(28, 2), 190);
        BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(30, 2), 20);
        BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(32, 2), 200);
        BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(34, 2), 16);
        CorruptionScrubbingScanner.StampPageHeaderAndTrailer(page, CorruptionScrubbingScanner.DefaultMagic, 2, 1, 36, tupleStart, 2);

        IReadOnlyList<PageScanFinding> findings = scanner.ScanSinglePage(2, page);
        Assert.Contains(findings, static f => f.Kind == CorruptionKind.SlotOverlap);

        PageScanReport report = scanner.ScanPages(new[]
        {
            new KeyValuePair<long, byte[]>(1, CreateValidPage(1, 1, 256)),
            new KeyValuePair<long, byte[]>(2, page),
            new KeyValuePair<long, byte[]>(3, null!)
        });
        Assert.Equal(3, report.PagesScanned);
        Assert.Equal(2, report.CorruptPages);
    }

    [Fact]
    public void ChecksumScrubberWorker_RunsBatchesQuarantinesMismatchesAndSupportsPauseResume()
    {
        byte[][] pages =
        {
            CreateScrubberPage(64, false),
            CreateScrubberPage(64, true),
            CreateScrubberPage(64, false),
            CreateScrubberPage(64, false)
        };

        var worker = new ChecksumScrubberWorker(id => pages[id], totalPages: 4, batchSize: 2);
        worker.Start();
        Assert.Equal(2, worker.RunBatch());
        worker.Pause();
        Assert.Equal(0, worker.RunBatch());
        worker.Resume();
        Assert.Equal(2, worker.RunBatch());

        ScrubberProgress progress = worker.GetProgress();
        Assert.Equal(ScrubberState.Completed, progress.State);
        Assert.Equal(4, progress.PagesScrubbed);
        Assert.Equal(1, progress.MismatchesFound);
        Assert.Equal(1.0, progress.CompletionRatio);
        Assert.Contains(1L, worker.GetQuarantinedPages());
        Assert.True(worker.AcknowledgeAndClearQuarantine(1L));
        Assert.Empty(worker.GetQuarantinedPages());
    }

    [Fact]
    public void ChecksumScrubberWorker_HaltsAfterConsecutiveErrorBatches()
    {
        var worker = new ChecksumScrubberWorker(_ => null, totalPages: 10, batchSize: 2, maxConsecutiveErrorBatches: 2);
        ScrubberProgress progress = worker.RunToCompletion();

        Assert.Equal(ScrubberState.Halted, progress.State);
        Assert.Equal(4, progress.ErrorsEncountered);
        Assert.Equal(2, progress.ConsecutiveErrorBatches);
        Assert.Throws<InvalidOperationException>(() => worker.Start());
        worker.Reset(0);
        Assert.Equal(ScrubberState.Idle, worker.GetProgress().State);
    }

    [Fact]
    public void CatalogConsistencyVerifier_ValidatesCleanAndBrokenSchemas()
    {
        var verifier = new CatalogConsistencyVerifier();
        var validSnapshot = new CatalogSnapshot(
            new[] { new CatalogTable(1, "Users"), new CatalogTable(2, "Orders") },
            new[]
            {
                new CatalogColumn(1, 0, "Id", "INT", false, true),
                new CatalogColumn(2, 0, "Id", "INT", false, true),
                new CatalogColumn(2, 1, "UserId", "INT", false, false)
            },
            new[] { new CatalogIndex(10, 2, "IX_Orders_UserId", new[] { "UserId" }, false) },
            new[] { new CatalogForeignKey("FK_Orders_Users", 2, new[] { "UserId" }, 1, new[] { "Id" }) });

        CatalogVerificationResult okResult = verifier.Verify(validSnapshot);
        Assert.True(okResult.IsConsistent);
        Assert.Equal(0, okResult.ErrorCount);

        var brokenSnapshot = new CatalogSnapshot(
            new[] { new CatalogTable(1, "Users"), new CatalogTable(2, "Orders") },
            new[]
            {
                new CatalogColumn(1, 0, "Id", "INT", true, true),
                new CatalogColumn(2, 0, "UserId", "BIGINT", false, false),
                new CatalogColumn(99, 0, "Ghost", "TEXT", true, false)
            },
            new[] { new CatalogIndex(10, 2, "IX_Bad", new[] { "MissingCol" }, false) },
            new[]
            {
                new CatalogForeignKey("FK_TypeMismatch", 2, new[] { "UserId" }, 1, new[] { "Id" }),
                new CatalogForeignKey("FK_CycleA", 1, new[] { "Id" }, 2, new[] { "UserId" })
            });

        CatalogVerificationResult badResult = verifier.Verify(brokenSnapshot);
        Assert.False(badResult.IsConsistent);
        Assert.Contains(badResult.Issues, static i => i.Code == "CAT015");
        Assert.Contains(badResult.Issues, static i => i.Code == "CAT010");
        Assert.Contains(badResult.Issues, static i => i.Code == "CAT024");
        Assert.Contains(badResult.Issues, static i => i.Code == "CAT033");
        Assert.Contains(badResult.Issues, static i => i.Code == "CAT034");
    }

    [Fact]
    public void WalHoleDetector_DetectsGapsDuplicatesAndComputesWatermark()
    {
        var detector = new WalHoleDetector(expectedStartLsn: 100);
        var stream = new[]
        {
            new WalRecordHeader(100, 0, 50, 1, 11, IsCheckpoint: true),
            new WalRecordHeader(150, 100, 50, 1, 22),
            new WalRecordHeader(260, 150, 40, 1, 33),
            new WalRecordHeader(260, 150, 40, 1, 33)
        };

        WalGapAnalysisResult result = detector.Analyze(stream);
        Assert.False(result.IsContiguous);
        Assert.Equal(200, result.ContiguousWatermarkLsn);
        Assert.Equal(300, result.HighestObservedLsn);
        Assert.Equal(100, result.LatestCheckpointLsn);
        Assert.Single(result.Holes);
        Assert.Equal(60, result.Holes[0].MissingByteSpan);
        Assert.Contains(result.Anomalies, static a => a.Code == "WAL003");
        Assert.True(detector.CanSafelyRecoverTo(result, 200));
        Assert.False(detector.CanSafelyRecoverTo(result, 260));
        Assert.Equal(new[] { 260L }, detector.GetOrphanedLsns(result, stream));
    }

    [Fact]
    public void DiagnosticAutoTriage_ScoresHealthyAndEmergencyReports()
    {
        var triage = new DiagnosticAutoTriage();
        var cleanCatalog = new CatalogVerificationResult(true, 0, 0, Array.Empty<CatalogIssue>());
        var cleanWal = new WalGapAnalysisResult(true, 0, 100, 100, 2, Array.Empty<WalHole>(), Array.Empty<WalAnomaly>(), 0);
        var cleanScan = new PageScanReport(4, 0, Array.Empty<PageScanFinding>(), DateTimeOffset.UtcNow);
        var cleanScrub = new ScrubberProgress(ScrubberState.Completed, 4, 4, 4, 0, 0, 1.0, 0);

        TriageReport healthy = triage.EvaluateAll(cleanScan, cleanScrub, cleanCatalog, cleanWal);
        Assert.Equal(TriageSeverity.Healthy, healthy.OverallSeverity);
        Assert.Equal(100, healthy.HealthScore);
        Assert.False(healthy.ShouldFenceWrites);
        Assert.Equal(RemediationActionKind.NoAction, healthy.RecommendedActions.Single().Kind);

        var walWithHole = cleanWal with
        {
            IsContiguous = false,
            Holes = new[] { new WalHole(100, 200, 100, "Missing WAL segment.") }
        };
        var haltedScrub = cleanScrub with { State = ScrubberState.Halted, ConsecutiveErrorBatches = 3, MismatchesFound = 2 };

        TriageReport emergency = triage.Evaluate(cleanScan, haltedScrub, cleanCatalog, walWithHole);
        Assert.Equal(TriageSeverity.Emergency, emergency.OverallSeverity);
        Assert.True(emergency.ShouldFenceWrites);
        Assert.Contains(emergency.RecommendedActions, static a => a.Kind == RemediationActionKind.FenceWritesAndFailover);
        Assert.Contains(emergency.RecommendedActions, static a => a.Kind == RemediationActionKind.TruncateWalToWatermark);
        Assert.Contains(emergency.RecommendedActions, static a => a.Kind == RemediationActionKind.QuarantineCorruptPages);
        Assert.Contains("Emergency", triage.FormatSummary(emergency));
    }
}
