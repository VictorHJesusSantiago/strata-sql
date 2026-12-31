using System;
using System.Collections.Generic;

namespace Strata.Core.Internals.Sorting;

public static class PartialQuickSelectPivot
{
    private const int InsertionThreshold = 20;
    private const int NintherThreshold = 40;

    public static T SelectKth<T>(T[] items, int k, IComparer<T>? comparer = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (k < 0 || k >= items.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(k), k, $"Index k must be in range [0, {items.Length - 1}].");
        }

        IComparer<T> cmp = comparer ?? Comparer<T>.Default;
        int left = 0;
        int right = items.Length - 1;
        int depthLimit = 2 * ComputeFloorLog2(items.Length);

        while (left < right)
        {
            int size = right - left + 1;
            if (size <= InsertionThreshold)
            {
                InsertionSortRange(items, left, right, cmp);
                return items[k];
            }

            if (depthLimit == 0)
            {
                HeapSortRange(items, left, right, cmp);
                return items[k];
            }

            depthLimit--;
            int pivotIndex = SelectPivotIndex(items, left, right, cmp);
            T pivotValue = items[pivotIndex];
            (int ltEnd, int gtStart) = ThreeWayPartition(items, left, right, pivotValue, cmp);

            if (k < ltEnd)
            {
                right = ltEnd - 1;
            }
            else if (k > gtStart)
            {
                left = gtStart + 1;
            }
            else
            {
                return items[k];
            }
        }

        return items[k];
    }

    public static void PartitionTopK<T>(T[] items, int k, IComparer<T>? comparer = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (k < 0 || k > items.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(k), k, $"k must be in range [0, {items.Length}].");
        }

        if (k == 0 || k == items.Length)
        {
            return;
        }

        SelectKth(items, k - 1, comparer);
    }

    public static T SelectMedian<T>(T[] items, IComparer<T>? comparer = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Length == 0)
        {
            throw new ArgumentException("Cannot compute median of an empty array.", nameof(items));
        }

        int mid = (items.Length - 1) >> 1;
        return SelectKth(items, mid, comparer);
    }

    public static int[] ComputeQuantileIndices(int count, ReadOnlySpan<double> quantiles)
    {
        if (count <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(count), count, "Count must be positive.");
        }

        int[] indices = new int[quantiles.Length];
        int last = count - 1;

        for (int i = 0; i < quantiles.Length; i++)
        {
            double q = quantiles[i];
            if (double.IsNaN(q) || q < 0.0 || q > 1.0)
            {
                throw new ArgumentOutOfRangeException(nameof(quantiles), q, "Quantiles must be in [0.0, 1.0].");
            }

            indices[i] = (int)Math.Round(q * last, MidpointRounding.AwayFromZero);
        }

        return indices;
    }

    public static int SelectPivotIndex<T>(T[] items, int left, int right, IComparer<T> comparer)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(comparer);

        int length = right - left + 1;
        int mid = left + (length >> 1);

        if (length < NintherThreshold)
        {
            return MedianOfThreeIndex(items, left, mid, right, comparer);
        }

        int step = length / 8;
        int m1 = MedianOfThreeIndex(items, left, left + step, left + (2 * step), comparer);
        int m2 = MedianOfThreeIndex(items, mid - step, mid, mid + step, comparer);
        int m3 = MedianOfThreeIndex(items, right - (2 * step), right - step, right, comparer);
        return MedianOfThreeIndex(items, m1, m2, m3, comparer);
    }

    public static (int LtEnd, int GtStart) ThreeWayPartition<T>(
        T[] items,
        int left,
        int right,
        T pivot,
        IComparer<T> comparer)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(comparer);

        int lt = left;
        int i = left;
        int gt = right;

        while (i <= gt)
        {
            int cmp = comparer.Compare(items[i], pivot);
            if (cmp < 0)
            {
                Swap(items, lt++, i++);
            }
            else if (cmp > 0)
            {
                Swap(items, i, gt--);
            }
            else
            {
                i++;
            }
        }

        return (lt, gt);
    }

    public static void HeapSortRange<T>(T[] items, int left, int right, IComparer<T> comparer)
    {
        int count = right - left + 1;
        if (count <= 1)
        {
            return;
        }

        for (int i = (count >> 1) - 1; i >= 0; i--)
        {
            SiftDown(items, left, count, i, comparer);
        }

        for (int end = count - 1; end > 0; end--)
        {
            Swap(items, left, left + end);
            SiftDown(items, left, end, 0, comparer);
        }
    }

    private static int MedianOfThreeIndex<T>(T[] items, int a, int b, int c, IComparer<T> comparer)
    {
        if (comparer.Compare(items[a], items[b]) < 0)
        {
            if (comparer.Compare(items[b], items[c]) < 0)
            {
                return b;
            }

            return comparer.Compare(items[a], items[c]) < 0 ? c : a;
        }

        if (comparer.Compare(items[a], items[c]) < 0)
        {
            return a;
        }

        return comparer.Compare(items[b], items[c]) < 0 ? c : b;
    }

    private static void InsertionSortRange<T>(T[] items, int left, int right, IComparer<T> comparer)
    {
        for (int i = left + 1; i <= right; i++)
        {
            T key = items[i];
            int j = i - 1;
            while (j >= left && comparer.Compare(items[j], key) > 0)
            {
                items[j + 1] = items[j];
                j--;
            }

            items[j + 1] = key;
        }
    }

    private static void SiftDown<T>(T[] items, int baseOffset, int heapSize, int root, IComparer<T> comparer)
    {
        T value = items[baseOffset + root];
        int half = heapSize >> 1;

        while (root < half)
        {
            int child = (root << 1) + 1;
            int right = child + 1;
            if (right < heapSize && comparer.Compare(items[baseOffset + right], items[baseOffset + child]) > 0)
            {
                child = right;
            }

            if (comparer.Compare(items[baseOffset + child], value) <= 0)
            {
                break;
            }

            items[baseOffset + root] = items[baseOffset + child];
            root = child;
        }

        items[baseOffset + root] = value;
    }

    private static int ComputeFloorLog2(int value)
    {
        int log = 0;
        while (value > 1)
        {
            value >>= 1;
            log++;
        }

        return Math.Max(1, log);
    }

    private static void Swap<T>(T[] items, int a, int b)
    {
        if (a != b)
        {
            (items[a], items[b]) = (items[b], items[a]);
        }
    }
}
