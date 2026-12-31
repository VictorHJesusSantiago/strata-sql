using System;
using System.Collections.Generic;

namespace Strata.Core.Index.Cursors;

/// <summary>
/// Represents a single entry inside an index leaf page.
/// </summary>
public readonly record struct LeafEntry<TKey>(TKey Key, long RowId) where TKey : IComparable<TKey>;

/// <summary>
/// Represents a linked leaf page in a B+Tree-style backward traversal chain.
/// </summary>
public sealed class IndexLeafPage<TKey> where TKey : IComparable<TKey>
{
    public long PageId { get; }
    public long? PrevPageId { get; }
    public IReadOnlyList<LeafEntry<TKey>> Entries { get; }

    public IndexLeafPage(long pageId, long? prevPageId, IReadOnlyList<LeafEntry<TKey>> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (pageId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), "Page ID cannot be negative.");
        }

        PageId = pageId;
        PrevPageId = prevPageId;
        Entries = entries;
    }
}

/// <summary>
/// Immutable bookmark capturing a reverse iterator's exact position in the page chain.
/// </summary>
public readonly record struct ReverseCursorBookmark(long? PageId, int SlotIndex);

/// <summary>
/// Backward iterator over chained leaf pages with binary-search seek, cycle detection,
/// empty-page skipping, bookmarks, and traversal telemetry.
/// </summary>
public sealed class ReverseIndexIterator<TKey> where TKey : IComparable<TKey>
{
    private readonly Dictionary<long, IndexLeafPage<TKey>> _pages;
    private readonly long _tailPageId;
    private readonly IComparer<TKey> _comparer;
    private readonly HashSet<long> _visitedPages;
    private IndexLeafPage<TKey>? _currentPage;
    private int _slotIndex;
    private bool _exhausted;

    public ReverseIndexIterator(
        IEnumerable<IndexLeafPage<TKey>> pages,
        long tailPageId,
        IComparer<TKey>? comparer = null)
    {
        ArgumentNullException.ThrowIfNull(pages);

        _pages = new Dictionary<long, IndexLeafPage<TKey>>();
        foreach (IndexLeafPage<TKey> page in pages)
        {
            if (!_pages.TryAdd(page.PageId, page))
            {
                throw new ArgumentException($"Duplicate page ID {page.PageId} detected.", nameof(pages));
            }
        }

        if (!_pages.ContainsKey(tailPageId))
        {
            throw new ArgumentException($"Tail page ID {tailPageId} was not found in page set.", nameof(tailPageId));
        }

        _tailPageId = tailPageId;
        _comparer = comparer ?? Comparer<TKey>.Default;
        _visitedPages = new HashSet<long>();

        SeekToEnd();
    }

    public int PagesVisited { get; private set; }
    public int EntriesScanned { get; private set; }
    public bool IsExhausted => _exhausted;

    public void SeekToEnd()
    {
        _visitedPages.Clear();
        PagesVisited = 0;
        EntriesScanned = 0;
        _exhausted = false;
        MoveToPage(_tailPageId);
        SkipEmptyPagesBackward();
    }

    public bool SeekLessOrEqual(TKey targetKey)
    {
        ArgumentNullException.ThrowIfNull(targetKey);
        return SeekInternal(targetKey, inclusive: true);
    }

    public bool SeekStrictlyLess(TKey targetKey)
    {
        ArgumentNullException.ThrowIfNull(targetKey);
        return SeekInternal(targetKey, inclusive: false);
    }

    public bool TryMovePrev(out LeafEntry<TKey> entry)
    {
        SkipEmptyPagesBackward();
        if (_exhausted || _currentPage is null || _slotIndex < 0)
        {
            entry = default;
            _exhausted = true;
            return false;
        }

        entry = _currentPage.Entries[_slotIndex--];
        EntriesScanned++;

        return true;
    }

    public bool TryPeekPrev(out LeafEntry<TKey> entry)
    {
        SkipEmptyPagesBackward();
        if (_exhausted || _currentPage is null || _slotIndex < 0)
        {
            entry = default;
            return false;
        }

        entry = _currentPage.Entries[_slotIndex];
        return true;
    }

    public int Skip(int count)
    {
        if (count < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(count), "Skip count cannot be negative.");
        }

        int skipped = 0;
        while (skipped < count && TryMovePrev(out _))
        {
            skipped++;
        }

        return skipped;
    }

    public IReadOnlyList<LeafEntry<TKey>> TakePrevBatch(int maxCount)
    {
        if (maxCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCount), "Batch size must be positive.");
        }

        List<LeafEntry<TKey>> results = new(maxCount);
        while (results.Count < maxCount && TryMovePrev(out LeafEntry<TKey> item))
        {
            results.Add(item);
        }

        return results;
    }

    public ReverseCursorBookmark CaptureBookmark()
    {
        if (_exhausted || _currentPage is null || _slotIndex < 0)
        {
            return new ReverseCursorBookmark(null, -1);
        }

        return new ReverseCursorBookmark(_currentPage.PageId, _slotIndex);
    }

    public void RestoreBookmark(ReverseCursorBookmark bookmark)
    {
        _visitedPages.Clear();
        if (!bookmark.PageId.HasValue || bookmark.SlotIndex < 0)
        {
            _currentPage = null;
            _slotIndex = -1;
            _exhausted = true;
            return;
        }

        if (!_pages.TryGetValue(bookmark.PageId.Value, out IndexLeafPage<TKey>? page))
        {
            throw new ArgumentException($"Bookmark page ID {bookmark.PageId.Value} does not exist.", nameof(bookmark));
        }

        if (bookmark.SlotIndex >= page.Entries.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(bookmark), "Bookmark slot index exceeds page entry count.");
        }

        _currentPage = page;
        _slotIndex = bookmark.SlotIndex;
        _exhausted = false;
        _visitedPages.Add(page.PageId);
    }

    private bool SeekInternal(TKey targetKey, bool inclusive)
    {
        SeekToEnd();
        while (!_exhausted && _currentPage is not null)
        {
            IReadOnlyList<LeafEntry<TKey>> entries = _currentPage.Entries;
            if (entries.Count == 0)
            {
                AdvanceToPreviousPage();
                continue;
            }

            int idx = FindLastMatchingIndex(entries, targetKey, inclusive);
            if (idx >= 0)
            {
                _slotIndex = idx;
                return true;
            }

            AdvanceToPreviousPage();
        }

        _exhausted = true;
        return false;
    }

    private int FindLastMatchingIndex(IReadOnlyList<LeafEntry<TKey>> entries, TKey targetKey, bool inclusive)
    {
        int low = 0;
        int high = entries.Count - 1;
        int candidate = -1;

        while (low <= high)
        {
            int mid = low + ((high - low) >> 1);
            int cmp = _comparer.Compare(entries[mid].Key, targetKey);
            bool matches = inclusive ? cmp <= 0 : cmp < 0;
            if (matches)
            {
                candidate = mid;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        return candidate;
    }

    private void SkipEmptyPagesBackward()
    {
        while (!_exhausted && _currentPage is not null && (_currentPage.Entries.Count == 0 || _slotIndex < 0))
        {
            AdvanceToPreviousPage();
        }
    }

    private void AdvanceToPreviousPage()
    {
        if (_currentPage?.PrevPageId is not long prevId)
        {
            _currentPage = null;
            _slotIndex = -1;
            _exhausted = true;
            return;
        }

        MoveToPage(prevId);
    }

    private void MoveToPage(long pageId)
    {
        if (!_visitedPages.Add(pageId))
        {
            throw new InvalidOperationException($"Cycle detected in leaf page backward chain at page {pageId}.");
        }

        if (!_pages.TryGetValue(pageId, out IndexLeafPage<TKey>? page))
        {
            throw new InvalidOperationException($"Missing leaf page {pageId} referenced in backward chain.");
        }

        _currentPage = page;
        _slotIndex = page.Entries.Count - 1;
        PagesVisited++;
    }
}
