using System;
using System.Collections.Generic;
using System.IO;
using Strata.Core.Storage;
using Strata.Core.Storage.Checksums;

namespace Strata.Core.Verification.StorageSuite;

public sealed record PageChurnConfig(
    int InitialPages,
    int ChurnIterations,
    int ReopenInterval,
    int Seed = 42,
    bool VerifyAfterEveryReopen = true);

public sealed record PageChurnReport(
    int TotalPagesAllocated,
    int TotalWritesPerformed,
    int TotalReadsVerified,
    int ReopenCount,
    int CatalogRootRotations,
    int MismatchCount,
    bool Passed,
    IReadOnlyList<string> Diagnostics);

public sealed class PageChurnScenarioDriver
{
    private const int PayloadHeaderBytes = 8;

    public static void ValidateConfig(PageChurnConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (config.InitialPages <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(config), "InitialPages must be positive.");
        }
        if (config.ChurnIterations < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(config), "ChurnIterations cannot be negative.");
        }
        if (config.ReopenInterval < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(config), "ReopenInterval cannot be negative.");
        }
    }

    public PageChurnReport Run(string databaseFilePath, PageChurnConfig config)
    {
        ValidateConfig(config);
        if (string.IsNullOrWhiteSpace(databaseFilePath))
        {
            throw new ArgumentException("Database file path must not be empty.", nameof(databaseFilePath));
        }

        Random rng = new(config.Seed);
        Dictionary<int, uint> expectedCrcs = new();
        Dictionary<int, int> expectedVersions = new();
        List<PageId> allocatedPages = new();
        List<string> diagnostics = new();

        int writes = 0;
        int readsVerified = 0;
        int reopens = 0;
        int catalogRotations = 0;
        int mismatches = 0;
        PageId expectedCatalogRoot = PageId.Invalid;

        PageManager manager = PageManager.OpenOrCreate(databaseFilePath);
        try
        {
            for (int i = 0; i < config.InitialPages; i++)
            {
                PageId pageId = manager.AllocatePage();
                allocatedPages.Add(pageId);
                byte[] buffer = BuildStampedPage(pageId, version: 1, rng, out uint crc);
                manager.WritePage(pageId, buffer);
                expectedCrcs[pageId.Value] = crc;
                expectedVersions[pageId.Value] = 1;
                writes++;
            }

            if (allocatedPages.Count > 0)
            {
                expectedCatalogRoot = allocatedPages[0];
                manager.SetCatalogRootPage(expectedCatalogRoot);
                catalogRotations++;
            }

            for (int step = 1; step <= config.ChurnIterations; step++)
            {
                bool shouldAllocate = step % 5 == 0;
                PageId targetPage;
                int nextVersion;

                if (shouldAllocate)
                {
                    targetPage = manager.AllocatePage();
                    allocatedPages.Add(targetPage);
                    nextVersion = 1;
                }
                else
                {
                    targetPage = allocatedPages[rng.Next(allocatedPages.Count)];
                    nextVersion = expectedVersions[targetPage.Value] + 1;
                }

                byte[] payload = BuildStampedPage(targetPage, nextVersion, rng, out uint crc);
                manager.WritePage(targetPage, payload);
                expectedCrcs[targetPage.Value] = crc;
                expectedVersions[targetPage.Value] = nextVersion;
                writes++;

                if (step % 4 == 0)
                {
                    expectedCatalogRoot = targetPage;
                    manager.SetCatalogRootPage(expectedCatalogRoot);
                    catalogRotations++;
                }

                if (config.ReopenInterval > 0 && step % config.ReopenInterval == 0)
                {
                    manager.Flush();
                    manager.Dispose();
                    manager = PageManager.OpenOrCreate(databaseFilePath);
                    reopens++;

                    if (manager.CatalogRootPage != expectedCatalogRoot)
                    {
                        mismatches++;
                        diagnostics.Add($"Catalog root mismatch after reopen #{reopens}: expected {expectedCatalogRoot}, got {manager.CatalogRootPage}.");
                    }

                    if (config.VerifyAfterEveryReopen)
                    {
                        (int verifiedNow, int badNow) = VerifyAllPages(manager, allocatedPages, expectedCrcs, expectedVersions, diagnostics);
                        readsVerified += verifiedNow;
                        mismatches += badNow;
                    }
                }
            }

            manager.Flush();
            (int finalVerified, int finalBad) = VerifyAllPages(manager, allocatedPages, expectedCrcs, expectedVersions, diagnostics);
            readsVerified += finalVerified;
            mismatches += finalBad;

            if (manager.CatalogRootPage != expectedCatalogRoot)
            {
                mismatches++;
                diagnostics.Add($"Final catalog root mismatch: expected {expectedCatalogRoot}, got {manager.CatalogRootPage}.");
            }
        }
        finally
        {
            manager.Dispose();
        }

        return new PageChurnReport(
            allocatedPages.Count,
            writes,
            readsVerified,
            reopens,
            catalogRotations,
            mismatches,
            mismatches == 0,
            diagnostics);
    }

    public PageChurnReport RunWithCleanup(PageChurnConfig config)
    {
        ValidateConfig(config);
        string tempDir = Path.Combine(Path.GetTempPath(), $"strata_churn_{Guid.NewGuid():N}");
        string dbPath = Path.Combine(tempDir, "churn.db");
        Directory.CreateDirectory(tempDir);
        try
        {
            return Run(dbPath, config);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    public int VerifyExistingFile(string databaseFilePath, IReadOnlyDictionary<int, uint> expectedCrcs)
    {
        ArgumentNullException.ThrowIfNull(expectedCrcs);
        if (string.IsNullOrWhiteSpace(databaseFilePath))
        {
            throw new ArgumentException("Database file path must not be empty.", nameof(databaseFilePath));
        }

        int mismatches = 0;
        byte[] buffer = new byte[PageManager.PageSize];
        using PageManager manager = PageManager.OpenOrCreate(databaseFilePath);
        foreach (KeyValuePair<int, uint> entry in expectedCrcs)
        {
            PageId pageId = new(entry.Key);
            if (!pageId.IsValid || pageId.Value >= manager.PageCount)
            {
                mismatches++;
                continue;
            }
            manager.ReadPage(pageId, buffer);
            uint actual = Crc32CastagnoliChecksum.Compute(buffer);
            if (actual != entry.Value)
            {
                mismatches++;
            }
        }
        return mismatches;
    }

    private static (int Verified, int Mismatches) VerifyAllPages(
        PageManager manager,
        List<PageId> pages,
        Dictionary<int, uint> expectedCrcs,
        Dictionary<int, int> expectedVersions,
        List<string> diagnostics)
    {
        int verified = 0;
        int mismatches = 0;
        byte[] buffer = new byte[PageManager.PageSize];

        foreach (PageId pageId in pages)
        {
            manager.ReadPage(pageId, buffer);
            verified++;
            uint actualCrc = Crc32CastagnoliChecksum.Compute(buffer);
            int actualPageTag = BitConverter.ToInt32(buffer, 0);
            int actualVersion = BitConverter.ToInt32(buffer, 4);

            if (actualCrc != expectedCrcs[pageId.Value]
                || actualPageTag != pageId.Value
                || actualVersion != expectedVersions[pageId.Value])
            {
                mismatches++;
                diagnostics.Add(
                    $"Page {pageId} failed verification: tag={actualPageTag}, ver={actualVersion}/{expectedVersions[pageId.Value]}, crc=0x{actualCrc:X8}/0x{expectedCrcs[pageId.Value]:X8}.");
            }
        }

        return (verified, mismatches);
    }

    private static byte[] BuildStampedPage(PageId pageId, int version, Random rng, out uint crc)
    {
        byte[] page = new byte[PageManager.PageSize];
        rng.NextBytes(page.AsSpan(PayloadHeaderBytes));
        BitConverter.TryWriteBytes(page.AsSpan(0, 4), pageId.Value);
        BitConverter.TryWriteBytes(page.AsSpan(4, 4), version);
        crc = Crc32CastagnoliChecksum.Compute(page);
        return page;
    }
}
