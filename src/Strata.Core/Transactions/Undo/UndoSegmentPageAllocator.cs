using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Strata.Core.Transactions.Undo;

public enum UndoPageState
{
    Free = 0,
    Allocated = 1,
    Quarantined = 2
}

public readonly record struct UndoPageAllocation(
    int PageId,
    int SegmentId,
    long PageOffsetBytes,
    long OwnerTxId,
    int Generation);

public sealed class UndoSegmentPageAllocator
{
    private readonly Lock _sync = new();
    private readonly int _pageSizeBytes;
    private readonly int _extentSizePages;
    private readonly int _maxPages;
    private readonly SortedSet<int> _freePages = new();
    private readonly Dictionary<int, PageMetadata> _pages = new();
    private readonly Dictionary<int, HashSet<int>> _segmentPages = new();
    private int _nextPageId;
    private long _totalAllocations;
    private long _totalFrees;

    private sealed class PageMetadata
    {
        public UndoPageState State { get; set; }
        public int SegmentId { get; set; }
        public long OwnerTxId { get; set; }
        public int Generation { get; set; }
    }

    public UndoSegmentPageAllocator(int pageSizeBytes = 16384, int extentSizePages = 8, int maxPages = 1024)
    {
        if (pageSizeBytes < 512 || (pageSizeBytes & (pageSizeBytes - 1)) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pageSizeBytes), "Page size must be a power of two and at least 512 bytes.");
        }

        if (extentSizePages <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(extentSizePages), "Extent size must be positive.");
        }

        if (maxPages < extentSizePages)
        {
            throw new ArgumentOutOfRangeException(nameof(maxPages), "Max pages must be at least one extent.");
        }

        _pageSizeBytes = pageSizeBytes;
        _extentSizePages = extentSizePages;
        _maxPages = maxPages;
    }

    public int PageSizeBytes => _pageSizeBytes;

    public int ExtentSizePages => _extentSizePages;

    public int MaxPages => _maxPages;

    public int TotalCapacityPages
    {
        get
        {
            lock (_sync)
            {
                return _nextPageId;
            }
        }
    }

    public int FreePageCount
    {
        get
        {
            lock (_sync)
            {
                return _freePages.Count;
            }
        }
    }

    public int AllocatedPageCount
    {
        get
        {
            lock (_sync)
            {
                return _pages.Count(static kv => kv.Value.State == UndoPageState.Allocated);
            }
        }
    }

    public UndoPageAllocation AllocatePage(int segmentId, long ownerTxId)
    {
        ValidateSegmentAndTx(segmentId, ownerTxId);

        lock (_sync)
        {
            if (_freePages.Count == 0)
            {
                GrowExtentCore(1);
            }

            int pageId = _freePages.Min;
            _freePages.Remove(pageId);
            return MarkAllocatedCore(pageId, segmentId, ownerTxId);
        }
    }

    public IReadOnlyList<UndoPageAllocation> AllocateContiguousPages(int segmentId, long ownerTxId, int count)
    {
        ValidateSegmentAndTx(segmentId, ownerTxId);
        if (count <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(count), "Requested page count must be positive.");
        }

        lock (_sync)
        {
            int startPageId = FindContiguousRunCore(count);
            if (startPageId < 0)
            {
                int pagesNeeded = Math.Max(count, _extentSizePages);
                int grownStart = GrowExtentCore(pagesNeeded);
                startPageId = FindContiguousRunCore(count);
                if (startPageId < 0)
                {
                    startPageId = grownStart;
                }
            }

            var result = new List<UndoPageAllocation>(count);
            for (int offset = 0; offset < count; offset++)
            {
                int pageId = startPageId + offset;
                _freePages.Remove(pageId);
                result.Add(MarkAllocatedCore(pageId, segmentId, ownerTxId));
            }

            return result;
        }
    }

    public void FreePage(int pageId)
    {
        lock (_sync)
        {
            if (!_pages.TryGetValue(pageId, out PageMetadata? meta))
            {
                throw new KeyNotFoundException($"Undo page {pageId} is not tracked by this allocator.");
            }

            if (meta.State != UndoPageState.Allocated)
            {
                throw new InvalidOperationException($"Undo page {pageId} cannot be freed from state {meta.State}.");
            }

            ReleasePageCore(pageId, meta);
        }
    }

    public void QuarantinePage(int pageId)
    {
        lock (_sync)
        {
            if (!_pages.TryGetValue(pageId, out PageMetadata? meta))
            {
                throw new KeyNotFoundException($"Undo page {pageId} is not tracked by this allocator.");
            }

            if (meta.State == UndoPageState.Allocated && _segmentPages.TryGetValue(meta.SegmentId, out HashSet<int>? set))
            {
                set.Remove(pageId);
                if (set.Count == 0)
                {
                    _segmentPages.Remove(meta.SegmentId);
                }
            }

            _freePages.Remove(pageId);
            meta.State = UndoPageState.Quarantined;
            meta.OwnerTxId = 0;
            meta.SegmentId = -1;
            meta.Generation++;
        }
    }

    public int ReleaseSegmentPages(int segmentId)
    {
        if (segmentId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(segmentId), "Segment ID must be non-negative.");
        }

        lock (_sync)
        {
            if (!_segmentPages.TryGetValue(segmentId, out HashSet<int>? pageSet) || pageSet.Count == 0)
            {
                return 0;
            }

            int[] snapshot = pageSet.ToArray();
            foreach (int pageId in snapshot)
            {
                ReleasePageCore(pageId, _pages[pageId]);
            }

            return snapshot.Length;
        }
    }

    public bool TryGetAllocation(int pageId, out UndoPageAllocation allocation)
    {
        lock (_sync)
        {
            if (_pages.TryGetValue(pageId, out PageMetadata? meta) && meta.State == UndoPageState.Allocated)
            {
                allocation = ToAllocation(pageId, meta);
                return true;
            }

            allocation = default;
            return false;
        }
    }

    public IReadOnlyList<UndoPageAllocation> GetSegmentPages(int segmentId)
    {
        lock (_sync)
        {
            if (!_segmentPages.TryGetValue(segmentId, out HashSet<int>? pageSet))
            {
                return Array.Empty<UndoPageAllocation>();
            }

            return pageSet
                .OrderBy(static id => id)
                .Select(id => ToAllocation(id, _pages[id]))
                .ToArray();
        }
    }

    public double ComputeUtilization()
    {
        lock (_sync)
        {
            int allocated = _pages.Count(static kv => kv.Value.State == UndoPageState.Allocated);
            return (double)allocated / _maxPages;
        }
    }

    public (long TotalAllocations, long TotalFrees) GetCounters()
    {
        lock (_sync)
        {
            return (_totalAllocations, _totalFrees);
        }
    }

    private int GrowExtentCore(int minRequiredPages)
    {
        int remaining = _maxPages - _nextPageId;
        if (remaining < minRequiredPages)
        {
            throw new InvalidOperationException(
                $"Undo tablespace capacity exhausted: need {minRequiredPages} page(s), only {remaining} remain.");
        }

        int growth = Math.Min(remaining, Math.Max(_extentSizePages, minRequiredPages));
        int startId = _nextPageId;
        for (int i = 0; i < growth; i++)
        {
            int pageId = _nextPageId++;
            _pages[pageId] = new PageMetadata
            {
                State = UndoPageState.Free,
                SegmentId = -1,
                OwnerTxId = 0,
                Generation = 0
            };
            _freePages.Add(pageId);
        }

        return startId;
    }

    private int FindContiguousRunCore(int count)
    {
        int runStart = -1;
        int runLength = 0;
        int previous = -2;

        foreach (int pageId in _freePages)
        {
            if (pageId == previous + 1)
            {
                runLength++;
            }
            else
            {
                runStart = pageId;
                runLength = 1;
            }

            if (runLength == count)
            {
                return runStart;
            }

            previous = pageId;
        }

        return -1;
    }

    private UndoPageAllocation MarkAllocatedCore(int pageId, int segmentId, long ownerTxId)
    {
        PageMetadata meta = _pages[pageId];
        meta.State = UndoPageState.Allocated;
        meta.SegmentId = segmentId;
        meta.OwnerTxId = ownerTxId;
        meta.Generation++;

        if (!_segmentPages.TryGetValue(segmentId, out HashSet<int>? set))
        {
            set = new HashSet<int>();
            _segmentPages[segmentId] = set;
        }

        set.Add(pageId);
        _totalAllocations++;
        return ToAllocation(pageId, meta);
    }

    private void ReleasePageCore(int pageId, PageMetadata meta)
    {
        if (_segmentPages.TryGetValue(meta.SegmentId, out HashSet<int>? set))
        {
            set.Remove(pageId);
            if (set.Count == 0)
            {
                _segmentPages.Remove(meta.SegmentId);
            }
        }

        meta.State = UndoPageState.Free;
        meta.SegmentId = -1;
        meta.OwnerTxId = 0;
        meta.Generation++;
        _freePages.Add(pageId);
        _totalFrees++;
    }

    private UndoPageAllocation ToAllocation(int pageId, PageMetadata meta)
    {
        return new UndoPageAllocation(
            pageId,
            meta.SegmentId,
            (long)pageId * _pageSizeBytes,
            meta.OwnerTxId,
            meta.Generation);
    }

    private static void ValidateSegmentAndTx(int segmentId, long ownerTxId)
    {
        if (segmentId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(segmentId), "Segment ID must be non-negative.");
        }

        if (ownerTxId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(ownerTxId), "Owner transaction ID must be positive.");
        }
    }
}
