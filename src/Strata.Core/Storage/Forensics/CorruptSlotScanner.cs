using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Strata.Core.Storage.Forensics;

public enum SlotAnomalyKind
{
    InvalidHeaderBounds = 0,
    ExcessiveSlotCount = 1,
    SlotDirectoryOverlapsFreeSpace = 2,
    ZeroLengthActiveSlot = 3,
    OffsetOutOfBounds = 4,
    LengthExceedsPage = 5,
    PayloadOverlapsSlotDirectory = 6,
    OffsetInFreeSpaceGap = 7,
    PayloadOverlapsAnotherSlot = 8
}

public sealed record SlotAnomaly(
    int PageId,
    int SlotIndex,
    SlotAnomalyKind Kind,
    int Offset,
    int Length,
    string Detail);

public sealed record ActiveSlotExtent(
    int SlotIndex,
    int Offset,
    int Length)
{
    public int EndOffset => Offset + Length;
}

public sealed record SlotScanReport(
    int PageId,
    bool IsHealthy,
    int SlotCount,
    int ActiveSlotCount,
    int DeletedSlotCount,
    int FreeSpaceStart,
    int FreeSpaceEnd,
    int LivePayloadBytes,
    int ContiguousFreeBytes,
    IReadOnlyList<SlotAnomaly> Anomalies);

public sealed class CorruptSlotScanner
{
    public const int DefaultPageSize = PageManager.PageSize;
    public const int DefaultHeaderSize = SlottedPage.HeaderSize;
    public const int SlotEntrySize = SlottedPage.SlotEntrySize;
    public const ushort DeletedSlotMarker = 0xFFFF;
    private const int SlotCountOffset = 4;
    private const int FreeStartOffset = 6;
    private const int FreeEndOffset = 8;

    private readonly int _pageSize;
    private readonly int _headerSize;

    public CorruptSlotScanner(int pageSize = DefaultPageSize, int headerSize = DefaultHeaderSize)
    {
        if (pageSize < 64 || pageSize > 65536)
        {
            throw new ArgumentOutOfRangeException(nameof(pageSize), pageSize, "Page size must be between 64 and 65536 bytes.");
        }
        if (headerSize < 12 || headerSize >= pageSize - SlotEntrySize)
        {
            throw new ArgumentOutOfRangeException(nameof(headerSize), headerSize, "Header size is invalid for the specified page size.");
        }

        _pageSize = pageSize;
        _headerSize = headerSize;
    }

    public int PageSize => _pageSize;

    public int HeaderSize => _headerSize;

    public SlotScanReport ScanPage(ReadOnlySpan<byte> pageBuffer, int pageId = -1)
    {
        if (pageBuffer.Length != _pageSize)
        {
            throw new ArgumentException($"Expected page buffer of {_pageSize} bytes, received {pageBuffer.Length}.", nameof(pageBuffer));
        }

        int slotCount = BinaryPrimitives.ReadUInt16LittleEndian(pageBuffer.Slice(SlotCountOffset, 2));
        int freeStart = BinaryPrimitives.ReadUInt16LittleEndian(pageBuffer.Slice(FreeStartOffset, 2));
        int freeEnd = BinaryPrimitives.ReadUInt16LittleEndian(pageBuffer.Slice(FreeEndOffset, 2));

        List<SlotAnomaly> anomalies = new();
        int maxSlots = (_pageSize - _headerSize) / SlotEntrySize;
        if (slotCount > maxSlots)
        {
            anomalies.Add(new SlotAnomaly(
                pageId,
                -1,
                SlotAnomalyKind.ExcessiveSlotCount,
                SlotCountOffset,
                2,
                $"Declared slot count {slotCount} exceeds maximum {maxSlots} for a {_pageSize}-byte page."));
        }

        if (freeStart < _headerSize || freeEnd > _pageSize || freeStart > freeEnd)
        {
            anomalies.Add(new SlotAnomaly(
                pageId,
                -1,
                SlotAnomalyKind.InvalidHeaderBounds,
                FreeStartOffset,
                4,
                $"Header bounds invalid: FreeSpaceStart={freeStart}, FreeSpaceEnd={freeEnd}, HeaderSize={_headerSize}, PageSize={_pageSize}."));
        }

        int effectiveSlots = Math.Min(slotCount, maxSlots);
        int directoryEnd = _headerSize + (effectiveSlots * SlotEntrySize);
        if (directoryEnd > freeStart)
        {
            anomalies.Add(new SlotAnomaly(
                pageId,
                -1,
                SlotAnomalyKind.SlotDirectoryOverlapsFreeSpace,
                _headerSize,
                directoryEnd - _headerSize,
                $"Slot directory end ({directoryEnd}) extends past FreeSpaceStart ({freeStart})."));
        }

        List<ActiveSlotExtent> activeExtents = new(effectiveSlots);
        int deletedCount = 0;
        int liveBytes = 0;
        int effectiveBoundary = Math.Max(directoryEnd, freeStart);

        for (int i = 0; i < effectiveSlots; i++)
        {
            int entryPos = _headerSize + (i * SlotEntrySize);
            ushort offset = BinaryPrimitives.ReadUInt16LittleEndian(pageBuffer.Slice(entryPos, 2));
            ushort length = BinaryPrimitives.ReadUInt16LittleEndian(pageBuffer.Slice(entryPos + 2, 2));

            if (offset == DeletedSlotMarker)
            {
                deletedCount++;
                continue;
            }

            if (length == 0)
            {
                anomalies.Add(new SlotAnomaly(pageId, i, SlotAnomalyKind.ZeroLengthActiveSlot, offset, 0, $"Active slot {i} has zero length."));
                continue;
            }

            if (offset >= _pageSize)
            {
                anomalies.Add(new SlotAnomaly(pageId, i, SlotAnomalyKind.OffsetOutOfBounds, offset, length, $"Slot {i} offset {offset} is out of page bounds ({_pageSize})."));
                continue;
            }

            int endOffset = offset + length;
            if (endOffset > _pageSize)
            {
                anomalies.Add(new SlotAnomaly(pageId, i, SlotAnomalyKind.LengthExceedsPage, offset, length, $"Slot {i} range [{offset}, {endOffset}) exceeds page size {_pageSize}."));
                continue;
            }

            if (offset < directoryEnd)
            {
                anomalies.Add(new SlotAnomaly(pageId, i, SlotAnomalyKind.PayloadOverlapsSlotDirectory, offset, length, $"Slot {i} payload overlaps slot directory ending at {directoryEnd}."));
            }
            else if (offset < freeEnd && endOffset > effectiveBoundary)
            {
                anomalies.Add(new SlotAnomaly(pageId, i, SlotAnomalyKind.OffsetInFreeSpaceGap, offset, length, $"Slot {i} payload [{offset}, {endOffset}) intrudes into free-space gap [{effectiveBoundary}, {freeEnd})."));
            }

            activeExtents.Add(new ActiveSlotExtent(i, offset, length));
            liveBytes += length;
        }

        List<ActiveSlotExtent> sorted = activeExtents.OrderBy(static e => e.Offset).ThenBy(static e => e.SlotIndex).ToList();
        foreach ((ActiveSlotExtent left, ActiveSlotExtent right) in FindOverlappingPairs(sorted))
        {
            anomalies.Add(new SlotAnomaly(
                pageId,
                right.SlotIndex,
                SlotAnomalyKind.PayloadOverlapsAnotherSlot,
                right.Offset,
                right.Length,
                $"Slot {right.SlotIndex} [{right.Offset}, {right.EndOffset}) overlaps slot {left.SlotIndex} [{left.Offset}, {left.EndOffset})."));
        }

        int contiguousFree = freeEnd >= freeStart ? freeEnd - freeStart : 0;
        return new SlotScanReport(
            pageId,
            anomalies.Count == 0,
            slotCount,
            activeExtents.Count,
            deletedCount,
            freeStart,
            freeEnd,
            liveBytes,
            contiguousFree,
            anomalies);
    }

    public IReadOnlyList<SlotScanReport> ScanPages(IReadOnlyDictionary<int, byte[]> pages)
    {
        ArgumentNullException.ThrowIfNull(pages);

        List<SlotScanReport> reports = new(pages.Count);
        foreach (KeyValuePair<int, byte[]> entry in pages.OrderBy(static kv => kv.Key))
        {
            if (entry.Value is null)
            {
                throw new ArgumentException($"Page buffer for page {entry.Key} is null.", nameof(pages));
            }
            reports.Add(ScanPage(entry.Value, entry.Key));
        }
        return reports;
    }

    public double ComputeFragmentationRatio(ReadOnlySpan<byte> pageBuffer)
    {
        SlotScanReport report = ScanPage(pageBuffer);
        int usableCapacity = _pageSize - _headerSize - (Math.Min(report.SlotCount, (_pageSize - _headerSize) / SlotEntrySize) * SlotEntrySize);
        if (usableCapacity <= 0)
        {
            return 0.0;
        }

        int unallocatedTotal = Math.Max(0, usableCapacity - report.LivePayloadBytes);
        if (unallocatedTotal == 0)
        {
            return 0.0;
        }

        int fragmentedBytes = Math.Max(0, unallocatedTotal - report.ContiguousFreeBytes);
        return Math.Clamp((double)fragmentedBytes / unallocatedTotal, 0.0, 1.0);
    }

    public static IReadOnlyList<(ActiveSlotExtent Left, ActiveSlotExtent Right)> FindOverlappingPairs(
        IReadOnlyList<ActiveSlotExtent> sortedExtents)
    {
        ArgumentNullException.ThrowIfNull(sortedExtents);

        List<(ActiveSlotExtent, ActiveSlotExtent)> overlaps = new();
        for (int i = 0; i < sortedExtents.Count; i++)
        {
            ActiveSlotExtent current = sortedExtents[i];
            for (int j = i + 1; j < sortedExtents.Count; j++)
            {
                ActiveSlotExtent candidate = sortedExtents[j];
                if (candidate.Offset >= current.EndOffset)
                {
                    break;
                }
                overlaps.Add((current, candidate));
            }
        }
        return overlaps;
    }

    public static string FormatSummary(SlotScanReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        StringBuilder sb = new();
        sb.Append($"Page {report.PageId}: ");
        sb.Append(report.IsHealthy ? "HEALTHY" : $"CORRUPT ({report.Anomalies.Count} anomalies)");
        sb.Append($" | slots={report.SlotCount} (active={report.ActiveSlotCount}, deleted={report.DeletedSlotCount})");
        sb.Append($" | live={report.LivePayloadBytes}B free={report.ContiguousFreeBytes}B");
        foreach (SlotAnomaly anomaly in report.Anomalies)
        {
            sb.AppendLine();
            sb.Append($"  - [{anomaly.Kind}] slot={anomaly.SlotIndex}: {anomaly.Detail}");
        }
        return sb.ToString();
    }
}
