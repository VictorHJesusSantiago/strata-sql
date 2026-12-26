using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Strata.Core.Storage;

namespace Strata.Core.Storage.Extents;

public enum SegmentKind : byte
{
    Heap = 0,
    Index = 1,
    Overflow = 2,
    Temp = 3
}

public sealed record ExtentDescriptor(
    int ExtentId,
    int SegmentId,
    int LogicalStartPage,
    int PhysicalStartPage,
    int PageCount,
    SegmentKind Kind,
    long SequenceNumber);

public readonly record struct PhysicalExtentSlice(int PhysicalStartPage, int PageCount);

public sealed record SegmentExtentSummary(
    int SegmentId,
    SegmentKind Kind,
    int ExtentCount,
    int TotalPages,
    double AverageExtentPages);

public sealed class ExtentDirectoryManager
{
    private const uint SerializationMagic = 0x53544544u;
    private const int SerializationVersion = 1;
    private const int HeaderBytes = 20;
    private const int DescriptorBytes = 29;
    private const int ChecksumBytes = 4;

    private readonly Dictionary<int, ExtentDescriptor> _extentsById = new();
    private readonly Dictionary<int, List<ExtentDescriptor>> _segments = new();
    private readonly Dictionary<int, SegmentKind> _segmentKinds = new();
    private readonly List<ExtentDescriptor> _physicalOrder = new();
    private long _nextSequence = 1;
    private long _totalAllocatedPages;

    public int ExtentCount => _extentsById.Count;
    public int SegmentCount => _segments.Count;
    public long TotalAllocatedPages => _totalAllocatedPages;

    public bool ContainsSegment(int segmentId) => _segments.ContainsKey(segmentId);

    public ExtentDescriptor RegisterExtent(
        int extentId,
        int segmentId,
        int physicalStartPage,
        int pageCount,
        SegmentKind kind = SegmentKind.Heap,
        int? logicalStartPage = null)
    {
        if (extentId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(extentId), "ExtentId cannot be negative.");
        }
        if (segmentId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(segmentId), "SegmentId cannot be negative.");
        }
        if (physicalStartPage < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(physicalStartPage), "Physical start page cannot be negative.");
        }
        if (pageCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pageCount), "Page count must be positive.");
        }
        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), "Unknown segment kind.");
        }
        if (_extentsById.ContainsKey(extentId))
        {
            throw new StrataStorageException("ST1210", $"Duplicate extent id {extentId} in directory.");
        }

        if (_segmentKinds.TryGetValue(segmentId, out SegmentKind existingKind) && existingKind != kind)
        {
            throw new StrataStorageException(
                "ST1211",
                $"Segment {segmentId} kind mismatch: expected {existingKind}, got {kind}.");
        }

        EnsureNoPhysicalOverlap(physicalStartPage, pageCount);

        if (!_segments.TryGetValue(segmentId, out List<ExtentDescriptor>? segList))
        {
            segList = new List<ExtentDescriptor>();
            _segments[segmentId] = segList;
            _segmentKinds[segmentId] = kind;
        }

        int resolvedLogicalStart = logicalStartPage ?? ComputeNextLogicalStart(segList);
        if (resolvedLogicalStart < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(logicalStartPage), "Logical start page cannot be negative.");
        }

        EnsureNoLogicalOverlap(segList, resolvedLogicalStart, pageCount);

        ExtentDescriptor descriptor = new(
            extentId,
            segmentId,
            resolvedLogicalStart,
            physicalStartPage,
            pageCount,
            kind,
            _nextSequence++);

        InsertDescriptorInternal(descriptor, segList);
        return descriptor;
    }

    public int CoalesceSegmentExtents(int segmentId)
    {
        if (!_segments.TryGetValue(segmentId, out List<ExtentDescriptor>? segList))
        {
            throw new StrataStorageException("ST1214", $"Segment {segmentId} is not registered in directory.");
        }
        if (segList.Count < 2)
        {
            return 0;
        }

        int merges = 0;
        int idx = 0;
        while (idx < segList.Count - 1)
        {
            ExtentDescriptor current = segList[idx];
            ExtentDescriptor next = segList[idx + 1];

            bool logicallyAdjacent = current.LogicalStartPage + current.PageCount == next.LogicalStartPage;
            bool physicallyAdjacent = current.PhysicalStartPage + current.PageCount == next.PhysicalStartPage;

            if (logicallyAdjacent && physicallyAdjacent)
            {
                ExtentDescriptor merged = current with { PageCount = current.PageCount + next.PageCount };
                segList[idx] = merged;
                segList.RemoveAt(idx + 1);
                _extentsById[merged.ExtentId] = merged;
                _extentsById.Remove(next.ExtentId);

                int curPhysIdx = FindPhysicalInsertionIndex(current.PhysicalStartPage);
                _physicalOrder[curPhysIdx] = merged;
                int nextPhysIdx = FindPhysicalInsertionIndex(next.PhysicalStartPage);
                _physicalOrder.RemoveAt(nextPhysIdx);

                merges += 1;
            }
            else
            {
                idx += 1;
            }
        }
        return merges;
    }

    public PageId TranslateLogicalPage(int segmentId, int logicalPage)
    {
        if (!TryTranslateLogicalPage(segmentId, logicalPage, out PageId physicalPage))
        {
            throw new StrataStorageException(
                "ST1216",
                $"Logical page {logicalPage} is not mapped for segment {segmentId}.");
        }
        return physicalPage;
    }

    public bool TryTranslateLogicalPage(int segmentId, int logicalPage, out PageId physicalPage)
    {
        if (logicalPage < 0 || !_segments.TryGetValue(segmentId, out List<ExtentDescriptor>? segList))
        {
            physicalPage = PageId.Invalid;
            return false;
        }

        int lo = 0;
        int hi = segList.Count - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            ExtentDescriptor candidate = segList[mid];
            if (logicalPage < candidate.LogicalStartPage)
            {
                hi = mid - 1;
            }
            else if ((long)logicalPage >= (long)candidate.LogicalStartPage + candidate.PageCount)
            {
                lo = mid + 1;
            }
            else
            {
                int offset = logicalPage - candidate.LogicalStartPage;
                physicalPage = new PageId(candidate.PhysicalStartPage + offset);
                return true;
            }
        }

        physicalPage = PageId.Invalid;
        return false;
    }

    public bool TryFindOwnerByPhysicalPage(PageId physicalPage, [NotNullWhen(true)] out ExtentDescriptor? owner)
    {
        if (!physicalPage.IsValid || _physicalOrder.Count == 0)
        {
            owner = null;
            return false;
        }

        int target = physicalPage.Value;
        int lo = 0;
        int hi = _physicalOrder.Count - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            ExtentDescriptor candidate = _physicalOrder[mid];
            if (target < candidate.PhysicalStartPage)
            {
                hi = mid - 1;
            }
            else if ((long)target >= (long)candidate.PhysicalStartPage + candidate.PageCount)
            {
                lo = mid + 1;
            }
            else
            {
                owner = candidate;
                return true;
            }
        }

        owner = null;
        return false;
    }

    public PhysicalExtentSlice UnregisterExtent(int extentId)
    {
        if (!_extentsById.TryGetValue(extentId, out ExtentDescriptor? existing))
        {
            throw new StrataStorageException("ST1215", $"Extent {extentId} does not exist in directory.");
        }

        RemoveDescriptorInternal(existing);
        return new PhysicalExtentSlice(existing.PhysicalStartPage, existing.PageCount);
    }

    public IReadOnlyList<PhysicalExtentSlice> TruncateSegment(int segmentId, int retainedLogicalPages)
    {
        if (retainedLogicalPages < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(retainedLogicalPages), "Retained pages cannot be negative.");
        }
        if (!_segments.TryGetValue(segmentId, out List<ExtentDescriptor>? segList))
        {
            throw new StrataStorageException("ST1214", $"Segment {segmentId} is not registered in directory.");
        }

        List<PhysicalExtentSlice> released = new();
        for (int i = segList.Count - 1; i >= 0; i--)
        {
            ExtentDescriptor desc = segList[i];
            long extentEnd = (long)desc.LogicalStartPage + desc.PageCount;
            if (extentEnd <= retainedLogicalPages)
            {
                break;
            }

            if (desc.LogicalStartPage >= retainedLogicalPages)
            {
                RemoveDescriptorInternal(desc);
                released.Add(new PhysicalExtentSlice(desc.PhysicalStartPage, desc.PageCount));
            }
            else
            {
                int keepPages = retainedLogicalPages - desc.LogicalStartPage;
                int dropPages = desc.PageCount - keepPages;
                ExtentDescriptor trimmed = desc with { PageCount = keepPages };

                segList[i] = trimmed;
                _extentsById[trimmed.ExtentId] = trimmed;
                int physIdx = FindPhysicalInsertionIndex(desc.PhysicalStartPage);
                _physicalOrder[physIdx] = trimmed;
                _totalAllocatedPages -= dropPages;

                released.Add(new PhysicalExtentSlice(desc.PhysicalStartPage + keepPages, dropPages));
            }
        }

        released.Reverse();
        return released;
    }

    public IReadOnlyList<PhysicalExtentSlice> DropSegment(int segmentId)
    {
        if (!_segments.TryGetValue(segmentId, out List<ExtentDescriptor>? segList))
        {
            return Array.Empty<PhysicalExtentSlice>();
        }

        List<ExtentDescriptor> snapshot = new(segList);
        List<PhysicalExtentSlice> slices = new(snapshot.Count);
        foreach (ExtentDescriptor desc in snapshot)
        {
            RemoveDescriptorInternal(desc);
            slices.Add(new PhysicalExtentSlice(desc.PhysicalStartPage, desc.PageCount));
        }
        return slices;
    }

    public IReadOnlyList<ExtentDescriptor> GetSegmentExtents(int segmentId)
    {
        if (!_segments.TryGetValue(segmentId, out List<ExtentDescriptor>? segList))
        {
            return Array.Empty<ExtentDescriptor>();
        }
        return segList.ToArray();
    }

    public SegmentExtentSummary GetSegmentSummary(int segmentId)
    {
        if (!_segments.TryGetValue(segmentId, out List<ExtentDescriptor>? segList))
        {
            throw new StrataStorageException("ST1214", $"Segment {segmentId} is not registered in directory.");
        }
        int totalPages = segList.Sum(static e => e.PageCount);
        double avg = segList.Count == 0 ? 0.0 : (double)totalPages / segList.Count;
        return new SegmentExtentSummary(segmentId, _segmentKinds[segmentId], segList.Count, totalPages, avg);
    }

    public byte[] Serialize()
    {
        List<ExtentDescriptor> ordered = _extentsById.Values
            .OrderBy(static e => e.SegmentId)
            .ThenBy(static e => e.LogicalStartPage)
            .ToList();

        int payloadBytes = HeaderBytes + ordered.Count * DescriptorBytes;
        byte[] buffer = new byte[payloadBytes + ChecksumBytes];
        Span<byte> span = buffer;

        BinaryPrimitives.WriteUInt32LittleEndian(span[0..4], SerializationMagic);
        BinaryPrimitives.WriteInt32LittleEndian(span[4..8], SerializationVersion);
        BinaryPrimitives.WriteInt64LittleEndian(span[8..16], _nextSequence);
        BinaryPrimitives.WriteInt32LittleEndian(span[16..20], ordered.Count);

        int offset = HeaderBytes;
        foreach (ExtentDescriptor desc in ordered)
        {
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(offset, 4), desc.ExtentId);
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(offset + 4, 4), desc.SegmentId);
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(offset + 8, 4), desc.LogicalStartPage);
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(offset + 12, 4), desc.PhysicalStartPage);
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(offset + 16, 4), desc.PageCount);
            span[offset + 20] = (byte)desc.Kind;
            BinaryPrimitives.WriteInt64LittleEndian(span.Slice(offset + 21, 8), desc.SequenceNumber);
            offset += DescriptorBytes;
        }

        uint checksum = ComputeFnv1a(span[..payloadBytes]);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(payloadBytes, ChecksumBytes), checksum);
        return buffer;
    }

    public static ExtentDirectoryManager Deserialize(ReadOnlySpan<byte> data)
    {
        if (data.Length < HeaderBytes + ChecksumBytes)
        {
            throw new StrataStorageException("ST1217", "Serialized extent directory payload is truncated.");
        }

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(data[0..4]);
        int version = BinaryPrimitives.ReadInt32LittleEndian(data[4..8]);
        if (magic != SerializationMagic || version != SerializationVersion)
        {
            throw new StrataStorageException("ST1218", "Invalid extent directory header magic or version.");
        }

        int payloadBytes = data.Length - ChecksumBytes;
        uint storedChecksum = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(payloadBytes, ChecksumBytes));
        if (storedChecksum != ComputeFnv1a(data[..payloadBytes]))
        {
            throw new StrataStorageException("ST1219", "Extent directory checksum mismatch.");
        }

        long nextSeq = BinaryPrimitives.ReadInt64LittleEndian(data[8..16]);
        int count = BinaryPrimitives.ReadInt32LittleEndian(data[16..20]);
        if (count < 0 || payloadBytes != HeaderBytes + count * DescriptorBytes)
        {
            throw new StrataStorageException("ST1217", "Extent directory record count does not match payload size.");
        }

        ExtentDirectoryManager manager = new();
        int offset = HeaderBytes;
        long maxSeq = 0;
        for (int i = 0; i < count; i++)
        {
            int extentId = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset, 4));
            int segmentId = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset + 4, 4));
            int logicalStart = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset + 8, 4));
            int physicalStart = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset + 12, 4));
            int pageCount = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset + 16, 4));
            SegmentKind kind = (SegmentKind)data[offset + 20];
            long seq = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(offset + 21, 8));

            ExtentDescriptor registered = manager.RegisterExtent(
                extentId,
                segmentId,
                physicalStart,
                pageCount,
                kind,
                logicalStart);
            if (seq > 0)
            {
                ExtentDescriptor restored = registered with { SequenceNumber = seq };
                manager._extentsById[extentId] = restored;
                List<ExtentDescriptor> segList = manager._segments[segmentId];
                int logicalIdx = segList.FindIndex(e => e.ExtentId == extentId);
                segList[logicalIdx] = restored;
                int physIdx = manager.FindPhysicalInsertionIndex(physicalStart);
                manager._physicalOrder[physIdx] = restored;
                if (seq > maxSeq)
                {
                    maxSeq = seq;
                }
            }
            offset += DescriptorBytes;
        }

        manager._nextSequence = Math.Max(nextSeq, maxSeq + 1);
        return manager;
    }

    private void InsertDescriptorInternal(ExtentDescriptor descriptor, List<ExtentDescriptor> segList)
    {
        _extentsById[descriptor.ExtentId] = descriptor;

        int logicalIdx = FindLogicalInsertionIndex(segList, descriptor.LogicalStartPage);
        segList.Insert(logicalIdx, descriptor);

        int physIdx = FindPhysicalInsertionIndex(descriptor.PhysicalStartPage);
        _physicalOrder.Insert(physIdx, descriptor);

        _totalAllocatedPages += descriptor.PageCount;
    }

    private void RemoveDescriptorInternal(ExtentDescriptor desc)
    {
        _extentsById.Remove(desc.ExtentId);

        List<ExtentDescriptor> segList = _segments[desc.SegmentId];
        int logicalIdx = FindLogicalInsertionIndex(segList, desc.LogicalStartPage);
        if (logicalIdx < segList.Count && segList[logicalIdx].ExtentId == desc.ExtentId)
        {
            segList.RemoveAt(logicalIdx);
        }
        if (segList.Count == 0)
        {
            _segments.Remove(desc.SegmentId);
            _segmentKinds.Remove(desc.SegmentId);
        }

        int physIdx = FindPhysicalInsertionIndex(desc.PhysicalStartPage);
        if (physIdx < _physicalOrder.Count && _physicalOrder[physIdx].ExtentId == desc.ExtentId)
        {
            _physicalOrder.RemoveAt(physIdx);
        }

        _totalAllocatedPages -= desc.PageCount;
    }

    private static int ComputeNextLogicalStart(List<ExtentDescriptor> segList)
    {
        if (segList.Count == 0)
        {
            return 0;
        }
        ExtentDescriptor tail = segList[^1];
        long next = (long)tail.LogicalStartPage + tail.PageCount;
        if (next > int.MaxValue)
        {
            throw new StrataStorageException("ST1213", "Segment logical page address space exhausted.");
        }
        return (int)next;
    }

    private void EnsureNoPhysicalOverlap(int physicalStartPage, int pageCount)
    {
        int idx = FindPhysicalInsertionIndex(physicalStartPage);
        long candidateEnd = (long)physicalStartPage + pageCount;
        if (idx > 0)
        {
            ExtentDescriptor left = _physicalOrder[idx - 1];
            if ((long)left.PhysicalStartPage + left.PageCount > physicalStartPage)
            {
                throw new StrataStorageException(
                    "ST1212",
                    $"Physical range [{physicalStartPage}, {candidateEnd}) overlaps extent {left.ExtentId}.");
            }
        }
        if (idx < _physicalOrder.Count)
        {
            ExtentDescriptor right = _physicalOrder[idx];
            if (candidateEnd > right.PhysicalStartPage)
            {
                throw new StrataStorageException(
                    "ST1212",
                    $"Physical range [{physicalStartPage}, {candidateEnd}) overlaps extent {right.ExtentId}.");
            }
        }
    }

    private static void EnsureNoLogicalOverlap(List<ExtentDescriptor> segList, int logicalStart, int pageCount)
    {
        int idx = FindLogicalInsertionIndex(segList, logicalStart);
        long candidateEnd = (long)logicalStart + pageCount;
        if (idx > 0)
        {
            ExtentDescriptor left = segList[idx - 1];
            if ((long)left.LogicalStartPage + left.PageCount > logicalStart)
            {
                throw new StrataStorageException(
                    "ST1213",
                    $"Logical range [{logicalStart}, {candidateEnd}) overlaps extent {left.ExtentId}.");
            }
        }
        if (idx < segList.Count)
        {
            ExtentDescriptor right = segList[idx];
            if (candidateEnd > right.LogicalStartPage)
            {
                throw new StrataStorageException(
                    "ST1213",
                    $"Logical range [{logicalStart}, {candidateEnd}) overlaps extent {right.ExtentId}.");
            }
        }
    }

    private int FindPhysicalInsertionIndex(int physicalStart)
    {
        int lo = 0;
        int hi = _physicalOrder.Count;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (_physicalOrder[mid].PhysicalStartPage < physicalStart)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }
        return lo;
    }

    private static int FindLogicalInsertionIndex(List<ExtentDescriptor> segList, int logicalStart)
    {
        int lo = 0;
        int hi = segList.Count;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (segList[mid].LogicalStartPage < logicalStart)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }
        return lo;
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
