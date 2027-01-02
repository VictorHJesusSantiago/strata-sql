using System;
using System.Collections.Generic;
using Strata.Core.Storage;

namespace Strata.Core.Verification.StorageSuite;

public sealed record SlottedFragmentationConfig(
    int RecordCount,
    int MinRecordSize,
    int MaxRecordSize,
    double DeleteRatio = 0.5,
    int Seed = 101);

public sealed record SlottedFragmentationReport(
    int InsertedCount,
    int DeletedCount,
    int LiveCountAfterCompaction,
    int FreeBytesBeforeCompaction,
    int FreeBytesAfterCompaction,
    int ReclaimedBytes,
    int ReplaceSucceeded,
    int ReplaceRejected,
    int MismatchCount,
    double FragmentationRatioBefore,
    bool SlotIdsPreserved,
    bool Passed,
    IReadOnlyList<string> Diagnostics);

public sealed class SlottedFragmentationHarness
{
    public static void ValidateConfig(SlottedFragmentationConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (config.RecordCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(config), "RecordCount must be positive.");
        }
        if (config.MinRecordSize <= 0 || config.MaxRecordSize < config.MinRecordSize)
        {
            throw new ArgumentOutOfRangeException(nameof(config), "Invalid record size bounds.");
        }
        if (config.MaxRecordSize > PageManager.PageSize - SlottedPage.HeaderSize - SlottedPage.SlotEntrySize)
        {
            throw new ArgumentOutOfRangeException(nameof(config), "MaxRecordSize exceeds single page capacity.");
        }
        if (config.DeleteRatio < 0.0 || config.DeleteRatio > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(config), "DeleteRatio must be between 0.0 and 1.0.");
        }
    }

    public SlottedFragmentationReport Run(SlottedFragmentationConfig config)
    {
        ValidateConfig(config);
        Random rng = new(config.Seed);
        SlottedPage page = SlottedPage.InitializeNew();
        page.NextPageId = new PageId(77);

        Dictionary<int, byte[]> expectedRecords = new();
        List<string> diagnostics = new();
        int inserted = 0;

        for (int i = 0; i < config.RecordCount; i++)
        {
            int size = rng.Next(config.MinRecordSize, config.MaxRecordSize + 1);
            byte[] payload = CreatePatternPayload(size, i, rng);
            if (!page.TryInsert(payload, out int slotIndex))
            {
                break;
            }
            expectedRecords[slotIndex] = payload;
            inserted++;
        }

        List<int> allSlots = new(expectedRecords.Keys);
        int targetDeletes = (int)Math.Round(allSlots.Count * config.DeleteRatio);
        int deleted = 0;
        for (int i = 0; i < allSlots.Count && deleted < targetDeletes; i++)
        {
            int slotId = allSlots[(i * 2) % allSlots.Count];
            if (!expectedRecords.ContainsKey(slotId))
            {
                continue;
            }
            if (page.DeleteRecord(slotId))
            {
                expectedRecords.Remove(slotId);
                deleted++;
            }
            else
            {
                diagnostics.Add($"Failed to delete live slot {slotId}.");
            }
        }

        double fragBefore = MeasureFragmentation(page);
        CompactionResult compaction = SlottedPageCompactor.CompactPreservingSlotIds(page);

        bool slotIdsPreserved = page.NextPageId == new PageId(77);
        int mismatches = 0;
        if (compaction.LiveRecordsCount != expectedRecords.Count)
        {
            mismatches++;
            diagnostics.Add($"Live count mismatch: compactor={compaction.LiveRecordsCount}, expected={expectedRecords.Count}.");
        }

        foreach (KeyValuePair<int, byte[]> entry in expectedRecords)
        {
            if (!page.TryGetRecord(entry.Key, out ReadOnlySpan<byte> actual))
            {
                slotIdsPreserved = false;
                mismatches++;
                diagnostics.Add($"Slot {entry.Key} disappeared after compaction.");
                continue;
            }
            if (!actual.SequenceEqual(entry.Value))
            {
                mismatches++;
                diagnostics.Add($"Payload corruption detected in slot {entry.Key}.");
            }
        }

        int replaceOk = 0;
        int replaceRejected = 0;
        List<int> liveSlots = new(expectedRecords.Keys);
        for (int i = 0; i < Math.Min(liveSlots.Count, 8); i++)
        {
            int slotId = liveSlots[i];
            byte[] current = expectedRecords[slotId];
            int newSize = i % 2 == 0
                ? Math.Max(1, current.Length / 2)
                : Math.Min(PageManager.PageSize, current.Length + 16);
            byte[] updated = CreatePatternPayload(newSize, 1000 + i, rng);

            if (SlottedPageCompactor.TryReplaceRecordInPage(page, slotId, updated))
            {
                expectedRecords[slotId] = updated;
                replaceOk++;
            }
            else
            {
                replaceRejected++;
            }
        }

        foreach (KeyValuePair<int, byte[]> entry in expectedRecords)
        {
            if (!page.TryGetRecord(entry.Key, out ReadOnlySpan<byte> actual) || !actual.SequenceEqual(entry.Value))
            {
                mismatches++;
                diagnostics.Add($"Post-replace verification failed for slot {entry.Key}.");
            }
        }

        bool passed = mismatches == 0 && slotIdsPreserved && page.NextPageId == new PageId(77);
        return new SlottedFragmentationReport(
            inserted,
            deleted,
            compaction.LiveRecordsCount,
            compaction.FreeBytesBefore,
            compaction.FreeBytesAfter,
            compaction.ReclaimedBytes,
            replaceOk,
            replaceRejected,
            mismatches,
            fragBefore,
            slotIdsPreserved,
            passed,
            diagnostics);
    }

    public static double MeasureFragmentation(SlottedPage page)
    {
        ArgumentNullException.ThrowIfNull(page);
        int slotDirectoryBytes = SlottedPage.HeaderSize + page.SlotCount * SlottedPage.SlotEntrySize;
        int usableTotal = PageManager.PageSize - slotDirectoryBytes;
        if (usableTotal <= 0)
        {
            return 0.0;
        }

        int liveBytes = 0;
        IReadOnlyList<(int SlotIndex, byte[] Data)> live = page.EnumerateLiveRecords();
        foreach ((int _, byte[] data) in live)
        {
            liveBytes += data.Length;
        }

        int deadBytes = usableTotal - page.FreeSpaceBytes - liveBytes;
        if (deadBytes <= 0)
        {
            return 0.0;
        }
        return Math.Clamp((double)deadBytes / usableTotal, 0.0, 1.0);
    }

    private static byte[] CreatePatternPayload(int size, int tag, Random rng)
    {
        byte[] data = new byte[size];
        rng.NextBytes(data);
        data[0] = (byte)(tag & 0xFF);
        if (size > 1)
        {
            data[size - 1] = (byte)((tag >> 8) & 0xFF);
        }
        return data;
    }
}
