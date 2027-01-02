using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using Strata.Core.Storage;
using Strata.Core.Storage.Checksums;

namespace Strata.Core.Verification.StorageSuite;

public sealed record OverflowStressConfig(
    IReadOnlyList<int> PayloadSizes,
    bool ReopenBeforeVerify = true,
    int Seed = 202);

public sealed record OverflowStressReport(
    int ChainsWritten,
    int ChainsVerified,
    int TotalChainPages,
    long TotalBytesRoundTripped,
    int MismatchCount,
    bool Passed,
    IReadOnlyList<string> Diagnostics);

public sealed record OverflowCorruptionProbeResult(
    bool CycleDetected,
    bool BadMagicDetected,
    bool TruncatedPayloadDetected,
    bool AllDetected);

public sealed class OverflowChainStressRunner
{
    public static void ValidateConfig(OverflowStressConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (config.PayloadSizes is null || config.PayloadSizes.Count == 0)
        {
            throw new ArgumentException("At least one payload size must be provided.", nameof(config));
        }
        foreach (int size in config.PayloadSizes)
        {
            if (size <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(config), $"Payload size must be positive: {size}.");
            }
        }
    }

    public static OverflowStressConfig CreateBoundaryConfig(int seed = 202)
    {
        int maxPerPage = OverflowPageChain.MaxPayloadPerPage;
        int[] sizes = new[]
        {
            1,
            64,
            maxPerPage - 1,
            maxPerPage,
            maxPerPage + 1,
            maxPerPage * 2 + 137,
            maxPerPage * 4 + 19
        };
        return new OverflowStressConfig(sizes, ReopenBeforeVerify: true, Seed: seed);
    }

    public OverflowStressReport Run(string databaseFilePath, OverflowStressConfig config)
    {
        ValidateConfig(config);
        if (string.IsNullOrWhiteSpace(databaseFilePath))
        {
            throw new ArgumentException("Database file path must not be empty.", nameof(databaseFilePath));
        }

        Random rng = new(config.Seed);
        List<(PageId Head, int ExpectedLength, int ExpectedPages, ulong ExpectedHash)> records = new();
        List<string> diagnostics = new();
        int totalPages = 0;
        long totalBytes = 0;
        int verified = 0;
        int mismatches = 0;

        PageManager manager = PageManager.OpenOrCreate(databaseFilePath);
        try
        {
            foreach (int size in config.PayloadSizes)
            {
                byte[] payload = new byte[size];
                rng.NextBytes(payload);
                ulong hash = XxHash64Verifier.Compute(payload);
                int expectedPages = (size + OverflowPageChain.MaxPayloadPerPage - 1) / OverflowPageChain.MaxPayloadPerPage;

                PageId head = OverflowPageChain.WriteLargePayload(manager, payload);
                records.Add((head, size, expectedPages, hash));
                totalPages += expectedPages;
                totalBytes += size;
            }

            if (config.ReopenBeforeVerify)
            {
                manager.Flush();
                manager.Dispose();
                manager = PageManager.OpenOrCreate(databaseFilePath);
            }

            foreach ((PageId head, int expectedLen, int expectedPages, ulong expectedHash) in records)
            {
                int observedPages = OverflowPageChain.CountChainPages(manager, head);
                byte[] readBack = OverflowPageChain.ReadLargePayload(manager, head);
                ulong observedHash = XxHash64Verifier.Compute(readBack);
                verified++;

                if (observedPages != expectedPages)
                {
                    mismatches++;
                    diagnostics.Add($"Chain at {head} page count mismatch: expected {expectedPages}, got {observedPages}.");
                }
                if (readBack.Length != expectedLen || observedHash != expectedHash)
                {
                    mismatches++;
                    diagnostics.Add($"Chain at {head} payload mismatch: len={readBack.Length}/{expectedLen}, hash=0x{observedHash:X16}/0x{expectedHash:X16}.");
                }
            }
        }
        finally
        {
            manager.Dispose();
        }

        return new OverflowStressReport(
            records.Count,
            verified,
            totalPages,
            totalBytes,
            mismatches,
            mismatches == 0,
            diagnostics);
    }

    public OverflowStressReport RunWithCleanup(OverflowStressConfig config)
    {
        ValidateConfig(config);
        string tempDir = Path.Combine(Path.GetTempPath(), $"strata_overflow_{Guid.NewGuid():N}");
        string dbPath = Path.Combine(tempDir, "overflow.db");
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

    public OverflowCorruptionProbeResult ProbeCorruptionDetection()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"strata_ovprobe_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            bool cycleDetected = ProbeCycle(Path.Combine(tempDir, "cycle.db"));
            bool badMagicDetected = ProbeBadMagic(Path.Combine(tempDir, "magic.db"));
            bool truncatedDetected = ProbeTruncated(Path.Combine(tempDir, "trunc.db"));
            return new OverflowCorruptionProbeResult(
                cycleDetected,
                badMagicDetected,
                truncatedDetected,
                cycleDetected && badMagicDetected && truncatedDetected);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static bool ProbeCycle(string path)
    {
        using PageManager manager = PageManager.OpenOrCreate(path);
        byte[] payload = new byte[OverflowPageChain.MaxPayloadPerPage + 32];
        PageId head = OverflowPageChain.WriteLargePayload(manager, payload);
        byte[] pageBuf = new byte[PageManager.PageSize];
        manager.ReadPage(head, pageBuf);
        BinaryPrimitives.WriteInt32LittleEndian(pageBuf.AsSpan(0, 4), head.Value);
        manager.WritePage(head, pageBuf);
        return ExpectStorageCode(() => OverflowPageChain.ReadLargePayload(manager, head), "ST1203");
    }

    private static bool ProbeBadMagic(string path)
    {
        using PageManager manager = PageManager.OpenOrCreate(path);
        PageId head = OverflowPageChain.WriteLargePayload(manager, new byte[128]);
        byte[] pageBuf = new byte[PageManager.PageSize];
        manager.ReadPage(head, pageBuf);
        BinaryPrimitives.WriteUInt16LittleEndian(pageBuf.AsSpan(6, 2), 0xBEEF);
        manager.WritePage(head, pageBuf);
        return ExpectStorageCode(() => OverflowPageChain.ReadLargePayload(manager, head), "ST1204");
    }

    private static bool ProbeTruncated(string path)
    {
        using PageManager manager = PageManager.OpenOrCreate(path);
        PageId head = OverflowPageChain.WriteLargePayload(manager, new byte[OverflowPageChain.MaxPayloadPerPage + 64]);
        byte[] pageBuf = new byte[PageManager.PageSize];
        manager.ReadPage(head, pageBuf);
        BinaryPrimitives.WriteInt32LittleEndian(pageBuf.AsSpan(0, 4), PageId.Invalid.Value);
        manager.WritePage(head, pageBuf);
        return ExpectStorageCode(() => OverflowPageChain.ReadLargePayload(manager, head), "ST1205");
    }

    private static bool ExpectStorageCode(Action action, string expectedCode)
    {
        try
        {
            action();
            return false;
        }
        catch (StrataStorageException ex)
        {
            return ex.Code == expectedCode;
        }
    }
}
