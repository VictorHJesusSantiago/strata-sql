using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace Strata.Core.Maintenance.Health;

public enum CorruptionKind
{
    None = 0,
    InvalidLength = 1,
    BadMagic = 2,
    PageIdMismatch = 3,
    TornWrite = 4,
    FreeSpaceInversion = 5,
    SlotOutOfBounds = 6,
    SlotOverlap = 7,
    ChecksumMismatch = 8,
    UnexpectedZeroPage = 9
}

public sealed record PageScanFinding(
    long PageId,
    CorruptionKind Kind,
    string Detail,
    long ByteOffset);

public sealed record PageScanReport(
    int PagesScanned,
    int CorruptPages,
    IReadOnlyList<PageScanFinding> Findings,
    DateTimeOffset ScannedAtUtc);

public sealed class CorruptionScrubbingScanner
{
    public const int HeaderSizeBytes = 28;
    public const int TrailerSizeBytes = 8;
    public const int SlotEntrySizeBytes = 4;
    public const uint DefaultMagic = 0x53545241u;

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private readonly uint _expectedMagic;
    private readonly int _expectedPageSize;
    private readonly bool _flagAllZeroPages;

    public CorruptionScrubbingScanner(
        int expectedPageSize = 4096,
        uint expectedMagic = DefaultMagic,
        bool flagAllZeroPages = true)
    {
        if (expectedPageSize < HeaderSizeBytes + TrailerSizeBytes + SlotEntrySizeBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(expectedPageSize),
                $"Page size must be at least {HeaderSizeBytes + TrailerSizeBytes + SlotEntrySizeBytes} bytes.");
        }

        _expectedPageSize = expectedPageSize;
        _expectedMagic = expectedMagic;
        _flagAllZeroPages = flagAllZeroPages;
    }

    public int ExpectedPageSize => _expectedPageSize;

    public uint ExpectedMagic => _expectedMagic;

    public PageScanReport ScanPages(IEnumerable<KeyValuePair<long, byte[]>> pages)
    {
        ArgumentNullException.ThrowIfNull(pages);

        var findings = new List<PageScanFinding>();
        int pagesScanned = 0;
        var corruptPageIds = new HashSet<long>();

        foreach (KeyValuePair<long, byte[]> entry in pages)
        {
            pagesScanned++;
            if (entry.Value is null)
            {
                findings.Add(new PageScanFinding(
                    entry.Key,
                    CorruptionKind.InvalidLength,
                    "Page buffer is null.",
                    0));
                corruptPageIds.Add(entry.Key);
                continue;
            }

            IReadOnlyList<PageScanFinding> pageFindings = ScanSinglePage(entry.Key, entry.Value);
            if (pageFindings.Count > 0)
            {
                corruptPageIds.Add(entry.Key);
                findings.AddRange(pageFindings);
            }
        }

        return new PageScanReport(pagesScanned, corruptPageIds.Count, findings, DateTimeOffset.UtcNow);
    }

    public IReadOnlyList<PageScanFinding> ScanSinglePage(long expectedPageId, ReadOnlySpan<byte> pageData)
    {
        var findings = new List<PageScanFinding>();

        if (pageData.Length != _expectedPageSize)
        {
            findings.Add(new PageScanFinding(
                expectedPageId,
                CorruptionKind.InvalidLength,
                $"Expected {_expectedPageSize} bytes but found {pageData.Length} bytes.",
                0));
            return findings;
        }

        if (IsAllZero(pageData))
        {
            if (_flagAllZeroPages)
            {
                findings.Add(new PageScanFinding(
                    expectedPageId,
                    CorruptionKind.UnexpectedZeroPage,
                    "Page contains exclusively zero bytes.",
                    0));
            }

            return findings;
        }

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(pageData.Slice(0, 4));
        if (magic != _expectedMagic)
        {
            findings.Add(new PageScanFinding(
                expectedPageId,
                CorruptionKind.BadMagic,
                $"Expected magic 0x{_expectedMagic:X8} but found 0x{magic:X8}.",
                0));
        }

        long storedPageId = BinaryPrimitives.ReadInt64LittleEndian(pageData.Slice(4, 8));
        if (storedPageId != expectedPageId)
        {
            findings.Add(new PageScanFinding(
                expectedPageId,
                CorruptionKind.PageIdMismatch,
                $"Expected page ID {expectedPageId} but header reports {storedPageId}.",
                4));
        }

        uint headerEpoch = BinaryPrimitives.ReadUInt32LittleEndian(pageData.Slice(12, 4));
        int trailerOffset = pageData.Length - TrailerSizeBytes;
        uint trailerEpoch = BinaryPrimitives.ReadUInt32LittleEndian(pageData.Slice(trailerOffset, 4));
        if (headerEpoch != trailerEpoch)
        {
            findings.Add(new PageScanFinding(
                expectedPageId,
                CorruptionKind.TornWrite,
                $"Header epoch {headerEpoch} does not match trailer epoch {trailerEpoch}.",
                trailerOffset));
        }

        ushort freeStart = BinaryPrimitives.ReadUInt16LittleEndian(pageData.Slice(16, 2));
        ushort freeEnd = BinaryPrimitives.ReadUInt16LittleEndian(pageData.Slice(18, 2));
        ushort slotCount = BinaryPrimitives.ReadUInt16LittleEndian(pageData.Slice(20, 2));

        int slotAreaEnd = HeaderSizeBytes + (slotCount * SlotEntrySizeBytes);
        if (freeStart > freeEnd || freeEnd > trailerOffset || freeStart < HeaderSizeBytes)
        {
            findings.Add(new PageScanFinding(
                expectedPageId,
                CorruptionKind.FreeSpaceInversion,
                $"Invalid free-space bounds: freeStart={freeStart}, freeEnd={freeEnd}, trailerOffset={trailerOffset}.",
                16));
        }
        else if (slotAreaEnd > freeStart)
        {
            findings.Add(new PageScanFinding(
                expectedPageId,
                CorruptionKind.SlotOutOfBounds,
                $"Slot directory ({slotCount} slots ending at {slotAreaEnd}) overlaps freeStart={freeStart}.",
                20));
        }
        else
        {
            ValidateSlotDirectory(expectedPageId, pageData, slotCount, freeEnd, trailerOffset, findings);
        }

        uint storedChecksum = BinaryPrimitives.ReadUInt32LittleEndian(pageData.Slice(trailerOffset + 4, 4));
        uint computedChecksum = ComputeChecksum(pageData.Slice(0, trailerOffset + 4));
        if (storedChecksum != computedChecksum)
        {
            findings.Add(new PageScanFinding(
                expectedPageId,
                CorruptionKind.ChecksumMismatch,
                $"Stored checksum 0x{storedChecksum:X8} does not match computed 0x{computedChecksum:X8}.",
                trailerOffset + 4));
        }

        return findings;
    }

    public static void StampPageHeaderAndTrailer(
        byte[] page,
        uint magic,
        long pageId,
        uint epoch,
        ushort freeStart,
        ushort freeEnd,
        ushort slotCount)
    {
        ArgumentNullException.ThrowIfNull(page);
        if (page.Length < HeaderSizeBytes + TrailerSizeBytes)
        {
            throw new ArgumentException("Page buffer is too small for header and trailer.", nameof(page));
        }

        int trailerOffset = page.Length - TrailerSizeBytes;
        Span<byte> span = page.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(0, 4), magic);
        BinaryPrimitives.WriteInt64LittleEndian(span.Slice(4, 8), pageId);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(12, 4), epoch);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(16, 2), freeStart);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(18, 2), freeEnd);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(20, 2), slotCount);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(trailerOffset, 4), epoch);

        uint checksum = ComputeChecksum(span.Slice(0, trailerOffset + 4));
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(trailerOffset + 4, 4), checksum);
    }

    public static uint ComputeChecksum(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        for (int i = 0; i < data.Length; i++)
        {
            byte tableIndex = (byte)((crc ^ data[i]) & 0xFFu);
            crc = (crc >> 8) ^ Crc32Table[tableIndex];
        }

        return ~crc;
    }

    private static void ValidateSlotDirectory(
        long pageId,
        ReadOnlySpan<byte> pageData,
        ushort slotCount,
        ushort freeEnd,
        int trailerOffset,
        List<PageScanFinding> findings)
    {
        if (slotCount == 0)
        {
            return;
        }

        var ranges = new List<(int Start, int End, int SlotIndex)>(slotCount);
        for (int i = 0; i < slotCount; i++)
        {
            int entryOffset = HeaderSizeBytes + (i * SlotEntrySizeBytes);
            ushort tupleOffset = BinaryPrimitives.ReadUInt16LittleEndian(pageData.Slice(entryOffset, 2));
            ushort tupleLength = BinaryPrimitives.ReadUInt16LittleEndian(pageData.Slice(entryOffset + 2, 2));

            if (tupleLength == 0)
            {
                continue;
            }

            int tupleEnd = tupleOffset + tupleLength;
            if (tupleOffset < freeEnd || tupleEnd > trailerOffset)
            {
                findings.Add(new PageScanFinding(
                    pageId,
                    CorruptionKind.SlotOutOfBounds,
                    $"Slot {i} range [{tupleOffset}, {tupleEnd}) falls outside tuple area [{freeEnd}, {trailerOffset}).",
                    entryOffset));
                continue;
            }

            ranges.Add((tupleOffset, tupleEnd, i));
        }

        ranges.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        for (int i = 1; i < ranges.Count; i++)
        {
            if (ranges[i].Start < ranges[i - 1].End)
            {
                findings.Add(new PageScanFinding(
                    pageId,
                    CorruptionKind.SlotOverlap,
                    $"Slot {ranges[i].SlotIndex} overlaps slot {ranges[i - 1].SlotIndex} at offset {ranges[i].Start}.",
                    ranges[i].Start));
            }
        }
    }

    private static bool IsAllZero(ReadOnlySpan<byte> data)
    {
        for (int i = 0; i < data.Length; i++)
        {
            if (data[i] != 0)
            {
                return false;
            }
        }

        return true;
    }

    private static uint[] BuildCrc32Table()
    {
        const uint polynomial = 0xEDB88320u;
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint value = i;
            for (int bit = 0; bit < 8; bit++)
            {
                value = (value & 1u) != 0 ? (value >> 1) ^ polynomial : value >> 1;
            }

            table[i] = value;
        }

        return table;
    }
}
