using System;
using System.Collections.Generic;
using Strata.Core.Storage;

namespace Strata.Core.Buffer.Flush;

public enum WriteBatchOrder : byte
{
    PhysicalAscending = 0,
    OldestRecLsnFirst = 1,
    LargestRunFirst = 2
}

public sealed record PendingDirtyWrite(
    PageId PageId,
    long RecLsn,
    int PayloadBytes);

public sealed record CoalescedWriteRun(
    int StartPageId,
    int PageCount,
    int SpanPages,
    int GapPageCount,
    long MinRecLsn,
    long MaxRecLsn,
    long TotalPayloadBytes,
    IReadOnlyList<PageId> DirtyPages,
    IReadOnlyList<PageId> GapPages);

public sealed record CoalescingReport(
    IReadOnlyList<CoalescedWriteRun> Runs,
    int InputPageCount,
    int OutputIoCount,
    int BridgedGapPages,
    double CoalescingRatio,
    long TotalPayloadBytes);

public sealed class WriteCoalescingBatcher
{
    private readonly int _maxPagesPerRun;
    private readonly int _maxGapPages;
    private readonly int _extentAlignmentPages;
    private readonly int _defaultPageSize;
    private readonly Dictionary<int, PendingDirtyWrite> _staged = new();

    public WriteCoalescingBatcher(
        int maxPagesPerRun = 16,
        int maxGapPages = 0,
        int extentAlignmentPages = 0,
        int defaultPageSize = 4096)
    {
        if (maxPagesPerRun < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxPagesPerRun), "Max pages per run must be >= 1.");
        }
        if (maxGapPages < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxGapPages), "Max gap pages cannot be negative.");
        }
        if (extentAlignmentPages < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(extentAlignmentPages),
                "Extent alignment pages cannot be negative.");
        }
        if (defaultPageSize < 512)
        {
            throw new ArgumentOutOfRangeException(nameof(defaultPageSize), "Default page size must be >= 512 bytes.");
        }

        _maxPagesPerRun = maxPagesPerRun;
        _maxGapPages = maxGapPages;
        _extentAlignmentPages = extentAlignmentPages;
        _defaultPageSize = defaultPageSize;
    }

    public int MaxPagesPerRun => _maxPagesPerRun;
    public int MaxGapPages => _maxGapPages;
    public int ExtentAlignmentPages => _extentAlignmentPages;
    public int DefaultPageSize => _defaultPageSize;
    public int PendingCount => _staged.Count;

    public void Enqueue(PageId pageId, long recLsn, int? payloadBytes = null)
    {
        if (!pageId.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), "PageId must be valid.");
        }
        if (recLsn < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(recLsn), "RecLsn cannot be negative.");
        }
        int effectiveBytes = payloadBytes ?? _defaultPageSize;
        if (effectiveBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(payloadBytes), "Payload bytes must be positive.");
        }

        if (_staged.TryGetValue(pageId.Value, out PendingDirtyWrite? existing))
        {
            long minLsn = Math.Min(existing.RecLsn, recLsn);
            _staged[pageId.Value] = new PendingDirtyWrite(pageId, minLsn, effectiveBytes);
            return;
        }

        _staged[pageId.Value] = new PendingDirtyWrite(pageId, recLsn, effectiveBytes);
    }

    public void EnqueueRange(IEnumerable<PendingDirtyWrite> writes)
    {
        ArgumentNullException.ThrowIfNull(writes);
        foreach (PendingDirtyWrite write in writes)
        {
            ArgumentNullException.ThrowIfNull(write);
            Enqueue(write.PageId, write.RecLsn, write.PayloadBytes);
        }
    }

    public bool Remove(PageId pageId)
    {
        if (!pageId.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), "PageId must be valid.");
        }
        return _staged.Remove(pageId.Value);
    }

    public bool Contains(PageId pageId)
    {
        if (!pageId.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), "PageId must be valid.");
        }
        return _staged.ContainsKey(pageId.Value);
    }

    public void Clear() => _staged.Clear();

    public CoalescingReport BuildBatches(
        WriteBatchOrder order = WriteBatchOrder.PhysicalAscending,
        int? maxRuns = null,
        bool drainSelected = false)
    {
        if (maxRuns is < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRuns), "Max runs must be >= 1 when specified.");
        }
        if (_staged.Count == 0)
        {
            return new CoalescingReport(
                Array.Empty<CoalescedWriteRun>(),
                0,
                0,
                0,
                1.0,
                0L);
        }

        List<PendingDirtyWrite> sorted = new(_staged.Values);
        sorted.Sort(static (a, b) => a.PageId.Value.CompareTo(b.PageId.Value));

        List<CoalescedWriteRun> runs = new();
        int idx = 0;
        while (idx < sorted.Count)
        {
            PendingDirtyWrite first = sorted[idx];
            int runStart = first.PageId.Value;
            int prevPage = runStart;
            long minLsn = first.RecLsn;
            long maxLsn = first.RecLsn;
            long payloadSum = first.PayloadBytes;
            List<PageId> dirtyPages = new() { first.PageId };
            List<PageId> gapPages = new();
            idx += 1;

            while (idx < sorted.Count)
            {
                PendingDirtyWrite candidate = sorted[idx];
                int nextPage = candidate.PageId.Value;
                if (!CanMergeIntoRun(runStart, prevPage, nextPage))
                {
                    break;
                }

                for (int gapPage = prevPage + 1; gapPage < nextPage; gapPage++)
                {
                    gapPages.Add(new PageId(gapPage));
                }

                dirtyPages.Add(candidate.PageId);
                minLsn = Math.Min(minLsn, candidate.RecLsn);
                maxLsn = Math.Max(maxLsn, candidate.RecLsn);
                payloadSum += candidate.PayloadBytes;
                prevPage = nextPage;
                idx += 1;
            }

            int spanPages = prevPage - runStart + 1;
            runs.Add(new CoalescedWriteRun(
                runStart,
                dirtyPages.Count,
                spanPages,
                gapPages.Count,
                minLsn,
                maxLsn,
                payloadSum,
                dirtyPages,
                gapPages));
        }

        OrderRuns(runs, order);

        if (maxRuns.HasValue && runs.Count > maxRuns.Value)
        {
            runs = runs.GetRange(0, maxRuns.Value);
        }

        int totalDirty = 0;
        int totalGaps = 0;
        long totalPayload = 0;
        foreach (CoalescedWriteRun run in runs)
        {
            totalDirty += run.PageCount;
            totalGaps += run.GapPageCount;
            totalPayload += run.TotalPayloadBytes;

            if (drainSelected)
            {
                foreach (PageId page in run.DirtyPages)
                {
                    _staged.Remove(page.Value);
                }
            }
        }

        double ratio = runs.Count == 0 ? 1.0 : (double)totalDirty / runs.Count;
        return new CoalescingReport(
            runs,
            totalDirty,
            runs.Count,
            totalGaps,
            ratio,
            totalPayload);
    }

    public static CoalescingReport CoalescePages(
        IEnumerable<PageId> pages,
        int maxPagesPerRun = 16,
        int maxGapPages = 0,
        int extentAlignmentPages = 0,
        int pageSize = 4096)
    {
        ArgumentNullException.ThrowIfNull(pages);
        WriteCoalescingBatcher batcher = new(maxPagesPerRun, maxGapPages, extentAlignmentPages, pageSize);
        long syntheticLsn = 1;
        foreach (PageId page in pages)
        {
            batcher.Enqueue(page, syntheticLsn++, pageSize);
        }
        return batcher.BuildBatches(WriteBatchOrder.PhysicalAscending);
    }

    private bool CanMergeIntoRun(int runStartPage, int previousPage, int nextPage)
    {
        int gap = nextPage - previousPage - 1;
        if (gap < 0 || gap > _maxGapPages)
        {
            return false;
        }
        int proposedSpan = nextPage - runStartPage + 1;
        if (proposedSpan > _maxPagesPerRun)
        {
            return false;
        }
        if (_extentAlignmentPages > 0)
        {
            int startExtent = runStartPage / _extentAlignmentPages;
            int nextExtent = nextPage / _extentAlignmentPages;
            if (startExtent != nextExtent)
            {
                return false;
            }
        }
        return true;
    }

    private static void OrderRuns(List<CoalescedWriteRun> runs, WriteBatchOrder order)
    {
        if (order == WriteBatchOrder.PhysicalAscending)
        {
            return;
        }

        if (order == WriteBatchOrder.OldestRecLsnFirst)
        {
            runs.Sort(static (a, b) =>
            {
                int lsnCmp = a.MinRecLsn.CompareTo(b.MinRecLsn);
                return lsnCmp != 0 ? lsnCmp : a.StartPageId.CompareTo(b.StartPageId);
            });
            return;
        }

        runs.Sort(static (a, b) =>
        {
            int sizeCmp = b.PageCount.CompareTo(a.PageCount);
            if (sizeCmp != 0)
            {
                return sizeCmp;
            }
            int lsnCmp = a.MinRecLsn.CompareTo(b.MinRecLsn);
            return lsnCmp != 0 ? lsnCmp : a.StartPageId.CompareTo(b.StartPageId);
        });
    }
}
