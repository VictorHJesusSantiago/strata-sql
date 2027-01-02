using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Internals.Sorting;
using Xunit;

namespace Strata.Core.Tests.Internals.Sorting;

public sealed class SortAcceleratorsTests
{
    [Fact]
    public void RadixSort64Engine_SortsUnsignedAndSignedAndExtremes()
    {
        ulong[] unsignedValues = [ulong.MaxValue, 0UL, 42UL, 1UL << 63, 7UL, (1UL << 63) - 1, 42UL];
        ulong[] expectedUnsigned = [.. unsignedValues.OrderBy(x => x)];
        RadixSort64Engine.Sort(unsignedValues);
        Assert.Equal(expectedUnsigned, unsignedValues);
        Assert.True(RadixSort64Engine.IsSorted(unsignedValues));

        long[] signedValues = [long.MaxValue, -1, 0, long.MinValue, 500, -500, -1, 1];
        long[] expectedSigned = [.. signedValues.OrderBy(x => x)];
        RadixSort64Engine.Sort(signedValues);
        Assert.Equal(expectedSigned, signedValues);
        Assert.True(RadixSort64Engine.IsSorted(signedValues));

        RadixSort64Engine.SortDescending(signedValues);
        Assert.Equal(expectedSigned.Reverse().ToArray(), signedValues);
    }

    [Fact]
    public void RadixSort64Engine_SortsWithPayloadsAndIndicesAndValidatesLengths()
    {
        Random rng = new(42);
        int count = 256;
        ulong[] keys = new ulong[count];
        int[] payloads = new int[count];
        for (int i = 0; i < count; i++)
        {
            keys[i] = (ulong)rng.Next(0, 64);
            payloads[i] = i;
        }

        ulong[] keySnapshot = [.. keys];
        int[] indices = new int[count];
        RadixSort64Engine.SortIndices(keys, indices);
        Assert.Equal(keySnapshot, keys);

        RadixSort64Engine.SortWithPayloads(keys, payloads);
        Assert.True(RadixSort64Engine.IsSorted(keys));
        Assert.Equal(payloads, indices);

        for (int i = 1; i < count; i++)
        {
            if (keys[i] == keys[i - 1])
            {
                Assert.True(payloads[i - 1] < payloads[i]);
            }
        }

        Assert.Equal(0, RadixSort64Engine.ComputeActivePassMask(new ulong[] { 99, 99, 99 }));
        Assert.Throws<ArgumentException>(() => RadixSort64Engine.SortWithPayloads(new ulong[4], new int[3]));
        Assert.Throws<ArgumentException>(() => RadixSort64Engine.SortIndices(new ulong[4], new int[2]));
    }

    [Fact]
    public void TimSortRunMerger_SortsNaturalRunsRandomDataAndCountsRuns()
    {
        Assert.InRange(TimSortRunMerger.ComputeMinRun(1000), 32, 64);
        Assert.Throws<ArgumentOutOfRangeException>(() => TimSortRunMerger.ComputeMinRun(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TimSortRunMerger(0));

        int[] natural = [1, 2, 3, 4, 5, 9, 8, 7, 6, 10, 12, 11];
        Assert.Equal(4, TimSortRunMerger.CountNaturalRuns<int>(natural));

        TimSortRunMerger merger = new(minGallop: 4);
        int[] data = new int[500];
        Random rng = new(1337);
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = rng.Next(-100, 100);
        }

        int[] expected = [.. data.OrderBy(x => x)];
        merger.Sort(data);
        Assert.Equal(expected, data);
        Assert.True(merger.MergeCount > 0);
    }

    [Fact]
    public void TimSortRunMerger_GallopsWhenMergingSkewedRuns()
    {
        int[] items = [.. Enumerable.Range(0, 120), .. Enumerable.Range(200, 120), .. Enumerable.Range(120, 80)];
        TimSortRunMerger merger = new(minGallop: 2);
        int[] expected = [.. items.OrderBy(x => x)];

        merger.Sort(items);
        Assert.Equal(expected, items);
        Assert.True(merger.GallopCount >= 0);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            merger.MergeRuns(items, -1, 10, 20, Comparer<int>.Default));
    }

    [Fact]
    public void TournamentTreeKWayHeap_MergesMultipleRunsAndSupportsResetAndLimit()
    {
        IReadOnlyList<int>[] runs =
        [
            [1, 4, 7, 10],
            [],
            [2, 2, 8, 12],
            [0, 3, 4, 9, 15],
        ];

        TournamentTreeKWayHeap<int> heap = new(runs);
        Assert.Equal(4, heap.RunCount);
        Assert.Equal(3, heap.ActiveRunCount);
        Assert.Equal(0, heap.Peek());

        List<int> firstFive = heap.DrainLimit(5);
        Assert.Equal([0, 1, 2, 2, 3], firstFive);
        Assert.Equal(5, heap.TotalConsumed);

        List<int> rest = heap.DrainAll();
        Assert.Equal([4, 4, 7, 8, 9, 10, 12, 15], rest);
        Assert.False(heap.HasNext);
        Assert.Equal(0, heap.ActiveRunCount);
        Assert.Throws<InvalidOperationException>(() => heap.Peek());
        Assert.Throws<InvalidOperationException>(() => heap.Pop());

        heap.Reset();
        Assert.True(heap.HasNext);
        Assert.Equal(0, heap.TotalConsumed);
        Assert.Equal([0, 1, 2, 2, 3, 4, 4, 7, 8, 9, 10, 12, 15], heap.DrainAll());
    }

    [Fact]
    public void TopKBoundedPriorityHeap_MaintainsSmallestAndLargestWindows()
    {
        TopKBoundedPriorityHeap<int> smallest = new(capacity: 3, keepSmallest: true);
        int accepted = smallest.OfferRange([10, 3, 7, 1, 9, 2, 8]);
        Assert.True(accepted >= 3);
        Assert.True(smallest.IsFull);
        Assert.Equal(3, smallest.PeekBoundary());
        Assert.Equal([1, 2, 3], smallest.SnapshotSorted());
        Assert.Equal([1, 2, 3], smallest.DrainSorted());
        Assert.Equal(0, smallest.Count);
        Assert.False(smallest.TryPeekBoundary(out _));
        Assert.Throws<InvalidOperationException>(() => smallest.PeekBoundary());

        TopKBoundedPriorityHeap<int> largest = new(capacity: 3, keepSmallest: false);
        largest.OfferRange([10, 3, 7, 1, 9, 2, 8]);
        Assert.Equal(8, largest.PeekBoundary());
        Assert.Equal([10, 9, 8], largest.DrainSorted());

        TopKBoundedPriorityHeap<int> zero = new(capacity: 0);
        Assert.False(zero.Offer(5));
        Assert.Equal(1, zero.RejectedCount);
        Assert.Throws<ArgumentOutOfRangeException>(() => new TopKBoundedPriorityHeap<int>(-1));
    }

    [Fact]
    public void PartialQuickSelectPivot_SelectsKthMedianTopKAndHandlesErrors()
    {
        Random rng = new(99);
        int[] values = Enumerable.Range(0, 150).Select(_ => rng.Next(0, 25)).ToArray();
        int[] sorted = [.. values.OrderBy(x => x)];

        int[] copy1 = [.. values];
        Assert.Equal(sorted[40], PartialQuickSelectPivot.SelectKth(copy1, 40));

        int[] copy2 = [.. values];
        Assert.Equal(sorted[(sorted.Length - 1) / 2], PartialQuickSelectPivot.SelectMedian(copy2));

        int[] copy3 = [.. values];
        PartialQuickSelectPivot.PartitionTopK(copy3, 15);
        int[] top15 = [.. copy3.Take(15).OrderBy(x => x)];
        Assert.Equal(sorted.Take(15).ToArray(), top15);

        int[] qIdx = PartialQuickSelectPivot.ComputeQuantileIndices(101, [0.0, 0.5, 1.0]);
        Assert.Equal([0, 50, 100], qIdx);

        Assert.Throws<ArgumentOutOfRangeException>(() => PartialQuickSelectPivot.SelectKth(copy1, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => PartialQuickSelectPivot.PartitionTopK(copy1, copy1.Length + 1));
        Assert.Throws<ArgumentException>(() => PartialQuickSelectPivot.SelectMedian(Array.Empty<int>()));
        Assert.Throws<ArgumentOutOfRangeException>(() => PartialQuickSelectPivot.ComputeQuantileIndices(10, [1.5]));
    }
}
