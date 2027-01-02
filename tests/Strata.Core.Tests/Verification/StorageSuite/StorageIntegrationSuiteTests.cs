using System;
using System.Collections.Generic;
using System.IO;
using Strata.Core.Storage;
using Strata.Core.Storage.Checksums;
using Strata.Core.Verification.StorageSuite;
using Xunit;

namespace Strata.Core.Tests.Verification.StorageSuite;

public sealed class StorageIntegrationSuiteTests
{
    [Fact]
    public void PageChurnScenarioDriver_PersistsAndVerifiesAcrossReopens()
    {
        PageChurnScenarioDriver driver = new();
        PageChurnConfig config = new(
            InitialPages: 4,
            ChurnIterations: 20,
            ReopenInterval: 5,
            Seed: 123,
            VerifyAfterEveryReopen: true);

        PageChurnReport report = driver.RunWithCleanup(config);

        Assert.True(report.Passed);
        Assert.Equal(0, report.MismatchCount);
        Assert.Equal(8, report.TotalPagesAllocated);
        Assert.Equal(24, report.TotalWritesPerformed);
        Assert.Equal(4, report.ReopenCount);
        Assert.True(report.CatalogRootRotations >= 5);
        Assert.True(report.TotalReadsVerified >= 8);
        Assert.Empty(report.Diagnostics);
    }

    [Fact]
    public void PageChurnScenarioDriver_RejectsInvalidConfigAndDetectsMismatch()
    {
        PageChurnScenarioDriver driver = new();
        Assert.Throws<ArgumentNullException>(() => PageChurnScenarioDriver.ValidateConfig(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => driver.RunWithCleanup(new PageChurnConfig(0, 5, 2)));
        Assert.Throws<ArgumentOutOfRangeException>(() => driver.RunWithCleanup(new PageChurnConfig(2, -1, 1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => driver.RunWithCleanup(new PageChurnConfig(2, 5, -1)));
        Assert.Throws<ArgumentException>(() => driver.Run("   ", new PageChurnConfig(1, 1, 1)));

        string tempDir = Path.Combine(Path.GetTempPath(), $"strata_churn_bad_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string dbPath = Path.Combine(tempDir, "bad.db");
            using (PageManager pm = PageManager.OpenOrCreate(dbPath))
            {
                PageId pid = pm.AllocatePage();
                byte[] buf = new byte[PageManager.PageSize];
                buf[0] = 0x42;
                pm.WritePage(pid, buf);
            }

            Dictionary<int, uint> wrong = new()
            {
                [1] = 0xDEADBEEFu,
                [99] = 0x12345678u
            };
            int mismatches = driver.VerifyExistingFile(dbPath, wrong);
            Assert.Equal(2, mismatches);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void SlottedFragmentationHarness_CompactsAndPreservesSlotIds()
    {
        SlottedFragmentationHarness harness = new();
        SlottedFragmentationConfig config = new(
            RecordCount: 40,
            MinRecordSize: 48,
            MaxRecordSize: 120,
            DeleteRatio: 0.5,
            Seed: 77);

        SlottedFragmentationReport report = harness.Run(config);

        Assert.True(report.Passed);
        Assert.True(report.SlotIdsPreserved);
        Assert.Equal(0, report.MismatchCount);
        Assert.True(report.InsertedCount > 10);
        Assert.True(report.DeletedCount > 0);
        Assert.Equal(report.InsertedCount - report.DeletedCount, report.LiveCountAfterCompaction);
        Assert.True(report.FreeBytesAfterCompaction >= report.FreeBytesBeforeCompaction);
        Assert.True(report.ReclaimedBytes >= 0);
        Assert.Empty(report.Diagnostics);
    }

    [Fact]
    public void SlottedFragmentationHarness_RejectsInvalidConfigs()
    {
        SlottedFragmentationHarness harness = new();
        Assert.Throws<ArgumentNullException>(() => SlottedFragmentationHarness.ValidateConfig(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => harness.Run(new SlottedFragmentationConfig(0, 8, 16)));
        Assert.Throws<ArgumentOutOfRangeException>(() => harness.Run(new SlottedFragmentationConfig(5, 32, 16)));
        Assert.Throws<ArgumentOutOfRangeException>(() => harness.Run(new SlottedFragmentationConfig(5, 8, 5000)));
        Assert.Throws<ArgumentOutOfRangeException>(() => harness.Run(new SlottedFragmentationConfig(5, 8, 16, DeleteRatio: 1.5)));
        Assert.Throws<ArgumentNullException>(() => SlottedFragmentationHarness.MeasureFragmentation(null!));
    }

    [Fact]
    public void OverflowChainStressRunner_RoundTripsBoundarySizesAndDetectsCorruption()
    {
        OverflowChainStressRunner runner = new();
        OverflowStressConfig boundaryConfig = OverflowChainStressRunner.CreateBoundaryConfig(seed: 555);
        OverflowStressReport report = runner.RunWithCleanup(boundaryConfig);

        Assert.True(report.Passed);
        Assert.Equal(boundaryConfig.PayloadSizes.Count, report.ChainsWritten);
        Assert.Equal(boundaryConfig.PayloadSizes.Count, report.ChainsVerified);
        Assert.Equal(0, report.MismatchCount);
        Assert.True(report.TotalChainPages >= boundaryConfig.PayloadSizes.Count);
        Assert.True(report.TotalBytesRoundTripped > OverflowPageChain.MaxPayloadPerPage * 8L);
        Assert.Empty(report.Diagnostics);

        OverflowCorruptionProbeResult probe = runner.ProbeCorruptionDetection();
        Assert.True(probe.CycleDetected);
        Assert.True(probe.BadMagicDetected);
        Assert.True(probe.TruncatedPayloadDetected);
        Assert.True(probe.AllDetected);
    }

    [Fact]
    public void OverflowChainStressRunner_RejectsInvalidConfig()
    {
        OverflowChainStressRunner runner = new();
        Assert.Throws<ArgumentNullException>(() => OverflowChainStressRunner.ValidateConfig(null!));
        Assert.Throws<ArgumentException>(() => runner.RunWithCleanup(new OverflowStressConfig(Array.Empty<int>())));
        Assert.Throws<ArgumentOutOfRangeException>(() => runner.RunWithCleanup(new OverflowStressConfig(new[] { 16, 0 })));
        Assert.Throws<ArgumentException>(() => runner.Run("", new OverflowStressConfig(new[] { 16 })));
    }

    [Fact]
    public void ChecksumTamperSimulator_DetectsAllTamperModesAndRecoversDualCopy()
    {
        ChecksumTamperSimulator simulator = new();
        TamperSuiteReport suite = simulator.RunAllModes(seed: 909);

        Assert.True(suite.Passed);
        Assert.True(suite.MaskRoundTripOk);
        Assert.Equal(6, suite.TotalTrials);
        Assert.Equal(suite.TotalTrials, suite.CrcDetections);
        Assert.Equal(suite.TotalTrials, suite.XxHashDetections);
        Assert.Equal(suite.TotalTrials, suite.TornDetections);
        Assert.Equal(suite.TotalTrials, suite.DualCopyRecoveries);

        TamperTrialResult lsnDrift = simulator.RunTrial(TamperMode.FooterLsnDrift, pageIdValue: 3, writeLsn: 2048);
        Assert.Equal(TornWriteStatus.HeaderFooterLsnMismatch, lsnDrift.ReportedStatus);

        TamperTrialResult sectorFlip = simulator.RunTrial(TamperMode.SectorTailFlip, pageIdValue: 3, writeLsn: 2048);
        Assert.Equal(TornWriteStatus.TornSectorTag, sectorFlip.ReportedStatus);

        TamperTrialResult invalidModeTest = simulator.RunTrial(TamperMode.PageIdSwap, pageIdValue: 3, writeLsn: 2048);
        Assert.Equal(TornWriteStatus.PageIdMismatch, invalidModeTest.ReportedStatus);
        Assert.Throws<ArgumentOutOfRangeException>(() => simulator.RunTrial((TamperMode)99));
    }

    [Fact]
    public void FreeSpaceChurnProbe_ValidatesBestFitBucketsAndSummary()
    {
        FreeSpaceChurnProbe probe = new();
        FreeSpaceChurnConfig config = new(
            PageCount: 25,
            Operations: 120,
            CompactionThreshold: 512,
            Seed: 808);

        FreeSpaceChurnReport report = probe.Run(config);

        Assert.True(report.Passed);
        Assert.Equal(25, report.TrackedPages);
        Assert.Equal(0, report.BestFitViolations);
        Assert.Equal(0, report.BucketViolations);
        Assert.Equal(0, report.SummaryViolations);
        Assert.True(report.SearchHits + report.SearchMisses > 0);
        Assert.True(report.FinalEstimatedFreeBytes >= 0);
        Assert.Empty(report.Diagnostics);

        Assert.Throws<ArgumentNullException>(() => FreeSpaceChurnProbe.ValidateConfig(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => probe.Run(new FreeSpaceChurnConfig(0, 10)));
        Assert.Throws<ArgumentOutOfRangeException>(() => probe.Run(new FreeSpaceChurnConfig(5, -1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => probe.Run(new FreeSpaceChurnConfig(5, 10, PageManager.PageSize + 1)));
    }
}
