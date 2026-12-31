using System;
using System.Collections.Generic;

namespace Strata.Core.Index.Cursors;

/// <summary>
/// Represents an MVCC transaction snapshot used when an index-only scan must fall back to heap visibility checks.
/// </summary>
public sealed class VisibilitySnapshot
{
    public long MinActiveXid { get; }
    public long MaxAssignedXid { get; }
    public IReadOnlySet<long> InProgressXids { get; }

    public VisibilitySnapshot(long minActiveXid, long maxAssignedXid, IEnumerable<long>? inProgressXids = null)
    {
        if (minActiveXid < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minActiveXid), "MinActiveXid cannot be negative.");
        }

        if (maxAssignedXid < minActiveXid)
        {
            throw new ArgumentOutOfRangeException(nameof(maxAssignedXid), "MaxAssignedXid cannot be less than MinActiveXid.");
        }

        MinActiveXid = minActiveXid;
        MaxAssignedXid = maxAssignedXid;
        InProgressXids = inProgressXids is null
            ? new HashSet<long>()
            : new HashSet<long>(inProgressXids);
    }

    public bool IsTransactionVisible(long xid, bool isCommitted)
    {
        if (xid < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(xid), "Transaction ID cannot be negative.");
        }

        if (!isCommitted)
        {
            return false;
        }

        if (xid >= MaxAssignedXid)
        {
            return false;
        }

        return !InProgressXids.Contains(xid);
    }
}

/// <summary>
/// Captures visibility-map efficiency metrics during an index-only scan.
/// </summary>
public readonly record struct VisibilityCheckStats(
    long TotalChecks,
    long VisibilityMapHits,
    long HeapFetches,
    long VisibleCount,
    long InvisibleCount,
    int AllVisiblePageCount,
    double HitRatio);

/// <summary>
/// Describes a candidate tuple referenced by an index entry during visibility verification.
/// </summary>
public readonly record struct IndexTupleCandidate(
    long PageId,
    long RowId,
    long Xmin,
    long Xmax,
    bool XminCommitted,
    bool XmaxCommitted);

/// <summary>
/// Performs index-only visibility checks backed by a page-level visibility map (all-visible and
/// all-frozen bits) with MVCC snapshot heap fallback and telemetry tracking.
/// </summary>
public sealed class IndexOnlyVisibilityCheck
{
    private readonly VisibilitySnapshot _snapshot;
    private readonly HashSet<long> _allVisiblePages;
    private readonly HashSet<long> _allFrozenPages;
    private long _totalChecks;
    private long _visibilityMapHits;
    private long _heapFetches;
    private long _visibleCount;
    private long _invisibleCount;

    public IndexOnlyVisibilityCheck(VisibilitySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _snapshot = snapshot;
        _allVisiblePages = new HashSet<long>();
        _allFrozenPages = new HashSet<long>();
    }

    public int AllVisiblePageCount => _allVisiblePages.Count;
    public int AllFrozenPageCount => _allFrozenPages.Count;

    public void MarkAllVisible(long pageId)
    {
        ValidatePageId(pageId);
        _allVisiblePages.Add(pageId);
    }

    public void MarkAllFrozen(long pageId)
    {
        ValidatePageId(pageId);
        _allVisiblePages.Add(pageId);
        _allFrozenPages.Add(pageId);
    }

    public void ClearPageFlags(long pageId)
    {
        ValidatePageId(pageId);
        _allVisiblePages.Remove(pageId);
        _allFrozenPages.Remove(pageId);
    }

    public void InvalidatePages(IEnumerable<long> pageIds)
    {
        ArgumentNullException.ThrowIfNull(pageIds);
        foreach (long pageId in pageIds)
        {
            ClearPageFlags(pageId);
        }
    }

    public bool IsAllVisible(long pageId)
    {
        ValidatePageId(pageId);
        return _allVisiblePages.Contains(pageId);
    }

    public bool IsAllFrozen(long pageId)
    {
        ValidatePageId(pageId);
        return _allFrozenPages.Contains(pageId);
    }

    public bool IsTupleVisible(IndexTupleCandidate candidate, out bool requiredHeapFetch)
    {
        ValidatePageId(candidate.PageId);
        if (candidate.RowId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(candidate), "RowId cannot be negative.");
        }

        _totalChecks++;

        if (_allVisiblePages.Contains(candidate.PageId) || _allFrozenPages.Contains(candidate.PageId))
        {
            _visibilityMapHits++;
            _visibleCount++;
            requiredHeapFetch = false;
            return true;
        }

        _heapFetches++;
        requiredHeapFetch = true;

        bool insertedVisible = _snapshot.IsTransactionVisible(candidate.Xmin, candidate.XminCommitted);
        if (!insertedVisible)
        {
            _invisibleCount++;
            return false;
        }

        if (candidate.Xmax > 0 && _snapshot.IsTransactionVisible(candidate.Xmax, candidate.XmaxCommitted))
        {
            _invisibleCount++;
            return false;
        }

        _visibleCount++;
        return true;
    }

    public IReadOnlyList<(long PageId, long RowId)> FilterVisibleBatch(IReadOnlyList<IndexTupleCandidate> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        List<(long PageId, long RowId)> visible = new(candidates.Count);

        foreach (IndexTupleCandidate candidate in candidates)
        {
            if (IsTupleVisible(candidate, out _))
            {
                visible.Add((candidate.PageId, candidate.RowId));
            }
        }

        return visible;
    }

    public void ResetStats()
    {
        _totalChecks = 0;
        _visibilityMapHits = 0;
        _heapFetches = 0;
        _visibleCount = 0;
        _invisibleCount = 0;
    }

    public VisibilityCheckStats GetStats()
    {
        double hitRatio = _totalChecks == 0 ? 0.0 : (double)_visibilityMapHits / _totalChecks;
        return new VisibilityCheckStats(
            TotalChecks: _totalChecks,
            VisibilityMapHits: _visibilityMapHits,
            HeapFetches: _heapFetches,
            VisibleCount: _visibleCount,
            InvisibleCount: _invisibleCount,
            AllVisiblePageCount: _allVisiblePages.Count,
            HitRatio: hitRatio);
    }

    private static void ValidatePageId(long pageId)
    {
        if (pageId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), "Page ID cannot be negative.");
        }
    }
}
