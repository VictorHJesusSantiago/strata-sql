using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Index.Cursors;
using Xunit;

namespace Strata.Core.Tests.Index.Cursors;

public sealed class MultiKeyCursorsTests
{
    [Fact]
    public void CompositeBoundCursor_RespectsInclusiveAndExclusiveBounds()
    {
        List<CompositeIndexEntry> entries = new()
        {
            new(new byte[] { 0x01, 0x01 }, 10),
            new(new byte[] { 0x01, 0x02 }, 20),
            new(new byte[] { 0x01, 0x03 }, 30),
            new(new byte[] { 0x02, 0x01 }, 40),
            new(new byte[] { 0x02, 0x05 }, 50)
        };

        CompositeBoundCursor cursor = new(
            entries,
            CompositeKeyBound.Exclusive(new byte[] { 0x01, 0x01 }),
            CompositeKeyBound.Inclusive(new byte[] { 0x02, 0x01 }));

        IReadOnlyList<CompositeIndexEntry> rows = cursor.DrainAll();
        Assert.Equal(new long[] { 20, 30, 40 }, rows.Select(r => r.RowId).ToArray());
        Assert.Equal(3, cursor.MatchedCount);
        Assert.Equal(0, cursor.RemainingCount);

        cursor.Reset();
        Assert.True(cursor.SeekGreaterOrEqual(new byte[] { 0x01, 0x03 }));
        Assert.True(cursor.TryPeekNext(out CompositeIndexEntry peeked));
        Assert.Equal(30, peeked.RowId);
    }

    [Fact]
    public void CompositeBoundCursor_PrefixUpperBoundAndNarrowingWork()
    {
        List<CompositeIndexEntry> entries = new()
        {
            new(new byte[] { 0x01, 0x10 }, 1),
            new(new byte[] { 0x01, 0xFF }, 2),
            new(new byte[] { 0x02, 0x00 }, 3),
            new(new byte[] { 0xFF, 0xFF }, 4)
        };

        byte[] prefix = { 0x01 };
        CompositeKeyBound upper = CompositeBoundCursor.ComputePrefixUpperBound(prefix);
        CompositeBoundCursor cursor = new(entries, CompositeKeyBound.FromPrefix(prefix), upper);
        Assert.Equal(new long[] { 1, 2 }, cursor.DrainAll().Select(r => r.RowId).ToArray());

        bool nonEmpty = cursor.NarrowBounds(
            CompositeKeyBound.Inclusive(new byte[] { 0x01, 0x20 }),
            CompositeKeyBound.Unbounded());
        Assert.True(nonEmpty);
        Assert.Equal(new long[] { 2 }, cursor.TakeBatch(5).Select(r => r.RowId).ToArray());

        Assert.True(CompositeBoundCursor.ComputePrefixUpperBound(new byte[] { 0xFF, 0xFF }).IsUnbounded);
        Assert.False(cursor.NarrowBounds(
            CompositeKeyBound.Inclusive(new byte[] { 0x02, 0x00 }),
            CompositeKeyBound.Unbounded()));
        Assert.True(cursor.IsEmpty);
    }

    [Fact]
    public void CompositeBoundCursor_ThrowsOnUnsortedEntriesOrInvalidBatch()
    {
        List<CompositeIndexEntry> unsorted = new()
        {
            new(new byte[] { 0x02 }, 1),
            new(new byte[] { 0x01 }, 2)
        };

        Assert.Throws<ArgumentException>(() =>
            new CompositeBoundCursor(unsorted, CompositeKeyBound.Unbounded(), CompositeKeyBound.Unbounded()));

        CompositeBoundCursor valid = new(
            new[] { new CompositeIndexEntry(new byte[] { 0x01 }, 1) },
            CompositeKeyBound.Unbounded(),
            CompositeKeyBound.Unbounded());
        Assert.Throws<ArgumentOutOfRangeException>(() => valid.TakeBatch(0));
    }

    [Fact]
    public void ReverseIndexIterator_WalksPagesSkipsEmptyAndSeeks()
    {
        List<IndexLeafPage<int>> pages = new()
        {
            new(1, null, new[] { new LeafEntry<int>(10, 100), new LeafEntry<int>(20, 200) }),
            new(2, 1, Array.Empty<LeafEntry<int>>()),
            new(3, 2, new[] { new LeafEntry<int>(30, 300), new LeafEntry<int>(40, 400) })
        };

        ReverseIndexIterator<int> iterator = new(pages, tailPageId: 3);
        IReadOnlyList<LeafEntry<int>> all = iterator.TakePrevBatch(10);
        Assert.Equal(new[] { 40, 30, 20, 10 }, all.Select(e => e.Key).ToArray());
        Assert.True(iterator.IsExhausted);
        Assert.Equal(4, iterator.EntriesScanned);
        Assert.Equal(3, iterator.PagesVisited);

        Assert.True(iterator.SeekLessOrEqual(25));
        Assert.True(iterator.TryPeekPrev(out LeafEntry<int> peeked));
        Assert.Equal(20, peeked.Key);

        ReverseCursorBookmark bookmark = iterator.CaptureBookmark();
        Assert.Equal(1, iterator.Skip(1));
        Assert.True(iterator.TryMovePrev(out LeafEntry<int> last));
        Assert.Equal(10, last.Key);

        iterator.RestoreBookmark(bookmark);
        Assert.True(iterator.TryMovePrev(out LeafEntry<int> restored));
        Assert.Equal(20, restored.Key);

        Assert.True(iterator.SeekStrictlyLess(20));
        Assert.True(iterator.TryMovePrev(out LeafEntry<int> strictlyLess));
        Assert.Equal(10, strictlyLess.Key);
    }

    [Fact]
    public void ReverseIndexIterator_DetectsCycleAndMissingTail()
    {
        List<IndexLeafPage<int>> cyclic = new()
        {
            new(1, 2, new[] { new LeafEntry<int>(1, 1) }),
            new(2, 1, new[] { new LeafEntry<int>(2, 2) })
        };

        ReverseIndexIterator<int> iter = new(cyclic, tailPageId: 2);
        Assert.True(iter.TryMovePrev(out _));
        Assert.True(iter.TryMovePrev(out _));
        Assert.Throws<InvalidOperationException>(() => iter.TryMovePrev(out _));
        Assert.Throws<ArgumentException>(() => new ReverseIndexIterator<int>(cyclic, tailPageId: 99));
    }

    [Fact]
    public void SkipScanDistinctCursor_JumpsDuplicatePrefixesAndFiltersSuffix()
    {
        List<SkipScanEntry> entries = new()
        {
            new(new string?[] { "A", "1" }, 1),
            new(new string?[] { "A", "2" }, 2),
            new(new string?[] { "A", "3" }, 3),
            new(new string?[] { "B", "1" }, 4),
            new(new string?[] { "B", "9" }, 5),
            new(new string?[] { "C", "2" }, 6)
        };

        SkipScanDistinctCursor distinctCursor = new(entries, prefixLength: 1);
        IReadOnlyList<string?[]> prefixes = distinctCursor.DrainDistinctPrefixes();
        Assert.Equal(new[] { "A", "B", "C" }, prefixes.Select(p => p[0]).ToArray());
        Assert.Equal(3, distinctCursor.JumpCount);
        Assert.Equal(3, distinctCursor.DistinctGroupsEmitted);

        SkipScanDistinctCursor filtered = new(entries, prefixLength: 1, predicate: e => e.KeyParts[1] == "2");
        IReadOnlyList<SkipScanEntry> matched = filtered.DrainAll();
        Assert.Equal(new long[] { 2, 6 }, matched.Select(m => m.RowId).ToArray());

        filtered.Reset();
        Assert.True(filtered.SeekToPrefix(new string?[] { "C" }));
        Assert.True(filtered.TryMoveNext(out SkipScanEntry seeked));
        Assert.Equal(6, seeked.RowId);
    }

    [Fact]
    public void SkipScanDistinctCursor_HandlesNullsAndRejectsUnsortedInput()
    {
        List<SkipScanEntry> withNulls = new()
        {
            new(new string?[] { null, "1" }, 1),
            new(new string?[] { null, "2" }, 2),
            new(new string?[] { "A", "1" }, 3)
        };

        SkipScanDistinctCursor cursor = new(withNulls, prefixLength: 1, nullsFirst: true);
        IReadOnlyList<SkipScanEntry> rows = cursor.TakeBatch(5);
        Assert.Equal(new long[] { 1, 3 }, rows.Select(r => r.RowId).ToArray());

        Assert.Throws<ArgumentOutOfRangeException>(() => new SkipScanDistinctCursor(withNulls, prefixLength: 0));
        Assert.Throws<ArgumentException>(() => cursor.SeekToPrefix(new string?[] { "A", "B" }));
    }

    [Fact]
    public void CoveringIndexProjection_EvaluatesCoverageOrderAndProjectsRows()
    {
        CoveringIndexProjection projection = new(
            keyColumns: new[] { "tenant_id", "created_at" },
            includedColumns: new[] { "status", "amount" });

        CoverageReport covered = projection.EvaluateCoverage(
            requiredColumns: new[] { "amount", "TENANT_ID" },
            filterColumns: new[] { "tenant_id", "created_at" });
        Assert.True(covered.IsCovering);
        Assert.Empty(covered.MissingColumns);
        Assert.Equal(2, covered.MatchedLeadingPrefixLength);

        CoverageReport partial = projection.EvaluateCoverage(new[] { "tenant_id", "notes" });
        Assert.False(partial.IsCovering);
        Assert.Equal(new[] { "notes" }, partial.MissingColumns.ToArray());

        Assert.True(projection.CanSatisfyOrderBy(new[] { ("tenant_id", true), ("created_at", true) }));
        Assert.False(projection.CanSatisfyOrderBy(new[] { ("tenant_id", false), ("created_at", true) }));
        Assert.False(projection.CanSatisfyOrderBy(new[] { ("created_at", false) }));

        int[] map = projection.BuildProjectionMap(new[] { "amount", "tenant_id" });
        object?[] slotRow = projection.ProjectFromSlots(new object?[] { 7L, 100L, "PAID", 42.5m }, map);
        Assert.Equal(new object?[] { 42.5m, 7L }, slotRow);

        var dictRows = new List<IReadOnlyDictionary<string, object?>>
        {
            new Dictionary<string, object?> { ["TENANT_ID"] = 7L, ["amount"] = 42.5m, ["status"] = "PAID" }
        };
        IReadOnlyList<object?[]> batch = projection.ProjectBatch(dictRows, new[] { "tenant_id", "status" });
        Assert.Equal(new object?[] { 7L, "PAID" }, batch[0]);

        Assert.Throws<InvalidOperationException>(() => projection.BuildProjectionMap(new[] { "missing_col" }));
    }

    [Fact]
    public void IndexOnlyVisibilityCheck_UsesVisibilityMapAndMvccFallback()
    {
        VisibilitySnapshot snapshot = new(minActiveXid: 10, maxAssignedXid: 25, inProgressXids: new long[] { 15, 20 });
        IndexOnlyVisibilityCheck check = new(snapshot);
        check.MarkAllVisible(1);
        check.MarkAllFrozen(2);

        bool visibleOnVm = check.IsTupleVisible(new IndexTupleCandidate(1, 0, 15, 0, false, false), out bool heapFetch1);
        Assert.True(visibleOnVm);
        Assert.False(heapFetch1);

        bool visibleCommitted = check.IsTupleVisible(new IndexTupleCandidate(3, 1, 12, 0, true, false), out bool heapFetch2);
        Assert.True(visibleCommitted);
        Assert.True(heapFetch2);

        bool invisibleDeleted = check.IsTupleVisible(new IndexTupleCandidate(3, 2, 12, 18, true, true), out bool heapFetch3);
        Assert.False(invisibleDeleted);
        Assert.True(heapFetch3);

        bool invisibleInProgress = check.IsTupleVisible(new IndexTupleCandidate(3, 3, 15, 0, true, false), out _);
        Assert.False(invisibleInProgress);

        check.InvalidatePages(new long[] { 1 });
        Assert.False(check.IsAllVisible(1));
        Assert.True(check.IsAllFrozen(2));

        VisibilityCheckStats stats = check.GetStats();
        Assert.Equal(4, stats.TotalChecks);
        Assert.Equal(1, stats.VisibilityMapHits);
        Assert.Equal(3, stats.HeapFetches);
        Assert.Equal(2, stats.VisibleCount);
        Assert.Equal(2, stats.InvisibleCount);
        Assert.Equal(0.25, stats.HitRatio);

        Assert.Throws<ArgumentOutOfRangeException>(() => new VisibilitySnapshot(10, 5));
        Assert.Throws<ArgumentOutOfRangeException>(() => check.MarkAllVisible(-1));
    }
}
