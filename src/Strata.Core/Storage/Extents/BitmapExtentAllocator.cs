using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Numerics;
using Strata.Core.Storage;

namespace Strata.Core.Storage.Extents;

public readonly record struct ExtentAllocation(
    int ExtentId,
    int StartPageId,
    int PageCount,
    bool IsFullExtent);

public readonly record struct FreePageRun(int StartPageId, int PageCount);

public readonly record struct BitmapAllocatorStats(
    int TotalPages,
    int AllocatedPages,
    int FreePages,
    int PagesPerExtent,
    int TotalExtents,
    int FullyAllocatedExtents,
    int PartiallyAllocatedExtents,
    int FreeExtents,
    int LargestFreeRunPages,
    double FragmentationRatio);

public sealed class BitmapExtentAllocator
{
    public const int DefaultPagesPerExtent = 8;
    private const uint SerializationMagic = 0x5354424Du;
    private const int SerializationVersion = 1;
    private const int HeaderByteCount = 24;
    private const int TrailerChecksumBytes = 4;

    private readonly int _totalPages;
    private readonly int _pagesPerExtent;
    private readonly ulong[] _pageBitmap;
    private int _allocatedPages;
    private int _nextSearchPage;

    public BitmapExtentAllocator(int totalPages, int pagesPerExtent = DefaultPagesPerExtent)
    {
        if (totalPages <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(totalPages), "Total pages must be positive.");
        }
        if (pagesPerExtent <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pagesPerExtent), "Pages per extent must be positive.");
        }

        _totalPages = totalPages;
        _pagesPerExtent = pagesPerExtent;
        _pageBitmap = new ulong[(totalPages + 63) / 64];
    }

    private BitmapExtentAllocator(
        int totalPages,
        int pagesPerExtent,
        ulong[] pageBitmap,
        int allocatedPages,
        int nextSearchPage)
    {
        _totalPages = totalPages;
        _pagesPerExtent = pagesPerExtent;
        _pageBitmap = pageBitmap;
        _allocatedPages = allocatedPages;
        _nextSearchPage = nextSearchPage;
    }

    public int TotalPages => _totalPages;
    public int PagesPerExtent => _pagesPerExtent;
    public int ExtentCount => (_totalPages + _pagesPerExtent - 1) / _pagesPerExtent;
    public int AllocatedPages => _allocatedPages;
    public int FreePages => _totalPages - _allocatedPages;
    public int NextSearchPage => _nextSearchPage;

    public ExtentAllocation AllocateExtent()
    {
        if (!TryAllocateExtent(out ExtentAllocation allocation))
        {
            throw new StrataStorageException("ST1201", "No free extent available in bitmap allocator.");
        }
        return allocation;
    }

    public bool TryAllocateExtent(out ExtentAllocation allocation)
    {
        int extentCount = ExtentCount;
        int startExtent = _nextSearchPage / _pagesPerExtent;
        for (int offset = 0; offset < extentCount; offset++)
        {
            int extentId = (startExtent + offset) % extentCount;
            int startPage = extentId * _pagesPerExtent;
            int pageCount = Math.Min(_pagesPerExtent, _totalPages - startPage);
            if (IsRangeFree(startPage, pageCount))
            {
                SetRangeBits(startPage, pageCount);
                _nextSearchPage = (startPage + pageCount) % _totalPages;
                allocation = new ExtentAllocation(
                    extentId,
                    startPage,
                    pageCount,
                    pageCount == _pagesPerExtent);
                return true;
            }
        }

        allocation = default;
        return false;
    }

    public ExtentAllocation AllocateContiguousPages(int pageCount)
    {
        if (!TryAllocateContiguousPages(pageCount, out ExtentAllocation allocation))
        {
            throw new StrataStorageException(
                "ST1202",
                $"Unable to allocate {pageCount} contiguous pages (free: {FreePages}).");
        }
        return allocation;
    }

    public bool TryAllocateContiguousPages(int pageCount, out ExtentAllocation allocation)
    {
        if (pageCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pageCount), "Requested page count must be positive.");
        }
        if (pageCount > FreePages)
        {
            allocation = default;
            return false;
        }

        int foundStart = FindContiguousRunInRange(_nextSearchPage, _totalPages, pageCount);
        if (foundStart < 0 && _nextSearchPage > 0)
        {
            int wrapLimit = Math.Min(_totalPages, _nextSearchPage + pageCount - 1);
            foundStart = FindContiguousRunInRange(0, wrapLimit, pageCount);
        }

        if (foundStart < 0)
        {
            allocation = default;
            return false;
        }

        SetRangeBits(foundStart, pageCount);
        _nextSearchPage = (foundStart + pageCount) % _totalPages;
        allocation = new ExtentAllocation(
            foundStart / _pagesPerExtent,
            foundStart,
            pageCount,
            (foundStart % _pagesPerExtent) == 0 && pageCount == _pagesPerExtent);
        return true;
    }

    public void ReserveRange(int startPageId, int pageCount)
    {
        ValidateRange(startPageId, pageCount);
        if (!IsRangeFree(startPageId, pageCount))
        {
            throw new StrataStorageException(
                "ST1203",
                $"Cannot reserve range [{startPageId}, {startPageId + pageCount}): pages already allocated.");
        }
        SetRangeBits(startPageId, pageCount);
    }

    public void FreePageRange(int startPageId, int pageCount)
    {
        ValidateRange(startPageId, pageCount);
        if (!AreAllBitsSet(startPageId, pageCount))
        {
            throw new StrataStorageException(
                "ST1204",
                $"Cannot free range [{startPageId}, {startPageId + pageCount}): contains unallocated pages.");
        }
        ClearRangeBits(startPageId, pageCount);
        if (startPageId < _nextSearchPage)
        {
            _nextSearchPage = startPageId;
        }
    }

    public void FreeExtent(int extentId)
    {
        if (extentId < 0 || extentId >= ExtentCount)
        {
            throw new ArgumentOutOfRangeException(nameof(extentId), $"Extent {extentId} out of bounds.");
        }
        int startPage = extentId * _pagesPerExtent;
        int pageCount = Math.Min(_pagesPerExtent, _totalPages - startPage);
        FreePageRange(startPage, pageCount);
    }

    public bool IsPageAllocated(int pageId)
    {
        if (pageId < 0 || pageId >= _totalPages)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), $"Page {pageId} out of bounds.");
        }
        return ((_pageBitmap[pageId >> 6] >> (pageId & 63)) & 1UL) != 0UL;
    }

    public bool IsRangeFree(int startPageId, int pageCount)
    {
        ValidateRange(startPageId, pageCount);
        int endPage = startPageId + pageCount;
        int page = startPageId;
        while (page < endPage)
        {
            if ((page & 63) == 0 && page + 64 <= endPage)
            {
                if (_pageBitmap[page >> 6] != 0UL)
                {
                    return false;
                }
                page += 64;
                continue;
            }
            if (((_pageBitmap[page >> 6] >> (page & 63)) & 1UL) != 0UL)
            {
                return false;
            }
            page += 1;
        }
        return true;
    }

    public int GetLargestFreeRunPages()
    {
        int best = 0;
        int current = 0;
        int page = 0;
        while (page < _totalPages)
        {
            if ((page & 63) == 0 && page + 64 <= _totalPages)
            {
                ulong word = _pageBitmap[page >> 6];
                if (word == 0UL)
                {
                    current += 64;
                    if (current > best)
                    {
                        best = current;
                    }
                    page += 64;
                    continue;
                }
                if (word == ulong.MaxValue)
                {
                    current = 0;
                    page += 64;
                    continue;
                }
            }

            if (((_pageBitmap[page >> 6] >> (page & 63)) & 1UL) == 0UL)
            {
                current += 1;
                if (current > best)
                {
                    best = current;
                }
            }
            else
            {
                current = 0;
            }
            page += 1;
        }
        return best;
    }

    public IReadOnlyList<FreePageRun> ListFreeRuns()
    {
        List<FreePageRun> runs = new();
        int runStart = -1;
        for (int page = 0; page < _totalPages; page++)
        {
            bool free = ((_pageBitmap[page >> 6] >> (page & 63)) & 1UL) == 0UL;
            if (free && runStart < 0)
            {
                runStart = page;
            }
            else if (!free && runStart >= 0)
            {
                runs.Add(new FreePageRun(runStart, page - runStart));
                runStart = -1;
            }
        }
        if (runStart >= 0)
        {
            runs.Add(new FreePageRun(runStart, _totalPages - runStart));
        }
        return runs;
    }

    public BitmapAllocatorStats GetStats()
    {
        int fullExtents = 0;
        int partialExtents = 0;
        int freeExtents = 0;
        int extentCount = ExtentCount;

        for (int e = 0; e < extentCount; e++)
        {
            int start = e * _pagesPerExtent;
            int len = Math.Min(_pagesPerExtent, _totalPages - start);
            int used = CountAllocatedInRange(start, len);
            if (used == 0)
            {
                freeExtents += 1;
            }
            else if (used == len)
            {
                fullExtents += 1;
            }
            else
            {
                partialExtents += 1;
            }
        }

        int largestFreeRun = GetLargestFreeRunPages();
        int freePages = FreePages;
        double fragRatio = freePages == 0 ? 0.0 : 1.0 - (double)largestFreeRun / freePages;

        return new BitmapAllocatorStats(
            _totalPages,
            _allocatedPages,
            freePages,
            _pagesPerExtent,
            extentCount,
            fullExtents,
            partialExtents,
            freeExtents,
            largestFreeRun,
            fragRatio);
    }

    public byte[] Serialize()
    {
        int payloadBytes = HeaderByteCount + _pageBitmap.Length * sizeof(ulong);
        byte[] buffer = new byte[payloadBytes + TrailerChecksumBytes];
        Span<byte> span = buffer;

        BinaryPrimitives.WriteUInt32LittleEndian(span[0..4], SerializationMagic);
        BinaryPrimitives.WriteInt32LittleEndian(span[4..8], SerializationVersion);
        BinaryPrimitives.WriteInt32LittleEndian(span[8..12], _totalPages);
        BinaryPrimitives.WriteInt32LittleEndian(span[12..16], _pagesPerExtent);
        BinaryPrimitives.WriteInt32LittleEndian(span[16..20], _allocatedPages);
        BinaryPrimitives.WriteInt32LittleEndian(span[20..24], _nextSearchPage);

        for (int i = 0; i < _pageBitmap.Length; i++)
        {
            int offset = HeaderByteCount + i * sizeof(ulong);
            BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(offset, sizeof(ulong)), _pageBitmap[i]);
        }

        uint checksum = ComputeFnv1a(span[..payloadBytes]);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(payloadBytes, TrailerChecksumBytes), checksum);
        return buffer;
    }

    public static BitmapExtentAllocator Deserialize(ReadOnlySpan<byte> data)
    {
        if (data.Length < HeaderByteCount + TrailerChecksumBytes)
        {
            throw new StrataStorageException("ST1205", "Serialized extent bitmap payload is truncated.");
        }

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(data[0..4]);
        int version = BinaryPrimitives.ReadInt32LittleEndian(data[4..8]);
        if (magic != SerializationMagic || version != SerializationVersion)
        {
            throw new StrataStorageException("ST1206", "Invalid extent bitmap header magic or version.");
        }

        int payloadBytes = data.Length - TrailerChecksumBytes;
        uint storedChecksum = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(payloadBytes, TrailerChecksumBytes));
        uint computedChecksum = ComputeFnv1a(data[..payloadBytes]);
        if (storedChecksum != computedChecksum)
        {
            throw new StrataStorageException("ST1207", "Extent bitmap checksum mismatch.");
        }

        int totalPages = BinaryPrimitives.ReadInt32LittleEndian(data[8..12]);
        int pagesPerExtent = BinaryPrimitives.ReadInt32LittleEndian(data[12..16]);
        int storedAllocated = BinaryPrimitives.ReadInt32LittleEndian(data[16..20]);
        int nextSearchPage = BinaryPrimitives.ReadInt32LittleEndian(data[20..24]);

        if (totalPages <= 0 || pagesPerExtent <= 0 || nextSearchPage < 0 || nextSearchPage >= totalPages)
        {
            throw new StrataStorageException("ST1208", "Extent bitmap metadata contains out-of-range values.");
        }

        int expectedWords = (totalPages + 63) / 64;
        if (payloadBytes != HeaderByteCount + expectedWords * sizeof(ulong))
        {
            throw new StrataStorageException("ST1209", "Extent bitmap word count does not match totalPages.");
        }

        ulong[] bitmap = new ulong[expectedWords];
        int actualAllocated = 0;
        for (int i = 0; i < expectedWords; i++)
        {
            ulong word = BinaryPrimitives.ReadUInt64LittleEndian(
                data.Slice(HeaderByteCount + i * sizeof(ulong), sizeof(ulong)));
            bitmap[i] = word;
            actualAllocated += BitOperations.PopCount(word);
        }

        int tailBits = totalPages & 63;
        if (tailBits != 0 && (bitmap[^1] >> tailBits) != 0UL)
        {
            throw new StrataStorageException("ST1208", "Extent bitmap contains invalid trailing padding bits.");
        }
        if (actualAllocated != storedAllocated)
        {
            throw new StrataStorageException("ST1208", "Extent bitmap allocated page count mismatch.");
        }

        return new BitmapExtentAllocator(totalPages, pagesPerExtent, bitmap, actualAllocated, nextSearchPage);
    }

    private int FindContiguousRunInRange(int scanStart, int scanLimit, int requiredPages)
    {
        int runStart = scanStart;
        int runLen = 0;
        int page = scanStart;
        while (page < scanLimit)
        {
            if ((page & 63) == 0 && page + 64 <= scanLimit)
            {
                ulong word = _pageBitmap[page >> 6];
                if (word == 0UL)
                {
                    if (runLen == 0)
                    {
                        runStart = page;
                    }
                    runLen += 64;
                    if (runLen >= requiredPages)
                    {
                        return runStart;
                    }
                    page += 64;
                    continue;
                }
                if (word == ulong.MaxValue)
                {
                    runLen = 0;
                    page += 64;
                    runStart = page;
                    continue;
                }
            }

            if (((_pageBitmap[page >> 6] >> (page & 63)) & 1UL) == 0UL)
            {
                if (runLen == 0)
                {
                    runStart = page;
                }
                runLen += 1;
                if (runLen == requiredPages)
                {
                    return runStart;
                }
            }
            else
            {
                runLen = 0;
            }
            page += 1;
        }
        return -1;
    }

    private bool AreAllBitsSet(int startPageId, int pageCount)
    {
        int endPage = startPageId + pageCount;
        for (int page = startPageId; page < endPage; page++)
        {
            if (((_pageBitmap[page >> 6] >> (page & 63)) & 1UL) == 0UL)
            {
                return false;
            }
        }
        return true;
    }

    private int CountAllocatedInRange(int startPageId, int pageCount)
    {
        int count = 0;
        int endPage = startPageId + pageCount;
        for (int page = startPageId; page < endPage; page++)
        {
            if (((_pageBitmap[page >> 6] >> (page & 63)) & 1UL) != 0UL)
            {
                count += 1;
            }
        }
        return count;
    }

    private void SetRangeBits(int startPageId, int pageCount)
    {
        int endPage = startPageId + pageCount;
        for (int page = startPageId; page < endPage; page++)
        {
            _pageBitmap[page >> 6] |= 1UL << (page & 63);
        }
        _allocatedPages += pageCount;
    }

    private void ClearRangeBits(int startPageId, int pageCount)
    {
        int endPage = startPageId + pageCount;
        for (int page = startPageId; page < endPage; page++)
        {
            _pageBitmap[page >> 6] &= ~(1UL << (page & 63));
        }
        _allocatedPages -= pageCount;
    }

    private void ValidateRange(int startPageId, int pageCount)
    {
        if (pageCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pageCount), "Page count must be positive.");
        }
        if (startPageId < 0 || (long)startPageId + pageCount > _totalPages)
        {
            throw new ArgumentOutOfRangeException(
                nameof(startPageId),
                $"Page range [{startPageId}, {(long)startPageId + pageCount}) exceeds capacity {_totalPages}.");
        }
    }

    private static uint ComputeFnv1a(ReadOnlySpan<byte> bytes)
    {
        uint hash = 2166136261u;
        for (int i = 0; i < bytes.Length; i++)
        {
            hash ^= bytes[i];
            hash *= 16777619u;
        }
        return hash;
    }
}
