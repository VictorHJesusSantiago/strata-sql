using System;
using System.Collections.Generic;

namespace Strata.Core.Internals.Sorting;

public sealed class TimSortRunMerger
{
    private const int MinMerge = 32;
    private const int DefaultMinGallop = 7;

    private readonly int _minGallopStart;

    public TimSortRunMerger(int minGallop = DefaultMinGallop)
    {
        if (minGallop < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(minGallop), minGallop, "Gallop threshold must be at least 1.");
        }

        _minGallopStart = minGallop;
    }

    public int MergeCount { get; private set; }

    public int GallopCount { get; private set; }

    public static int ComputeMinRun(int length)
    {
        if (length < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length), length, "Length cannot be negative.");
        }

        int remainder = 0;
        while (length >= MinMerge)
        {
            remainder |= length & 1;
            length >>= 1;
        }

        return length + remainder;
    }

    public void Sort<T>(T[] items, IComparer<T>? comparer = null)
    {
        ArgumentNullException.ThrowIfNull(items);

        MergeCount = 0;
        GallopCount = 0;

        int remaining = items.Length;
        if (remaining < 2)
        {
            return;
        }

        IComparer<T> cmp = comparer ?? Comparer<T>.Default;
        if (remaining < MinMerge)
        {
            int initRunLen = CountAndMakeAscending(items, 0, remaining, cmp);
            BinaryInsertionSort(items, 0, remaining, initRunLen, cmp);
            return;
        }

        int minRun = ComputeMinRun(remaining);
        List<(int Start, int Length)> runStack = new(64);
        int cursor = 0;

        while (remaining > 0)
        {
            int runLen = CountAndMakeAscending(items, cursor, cursor + remaining, cmp);
            if (runLen < minRun)
            {
                int forcedLen = remaining <= minRun ? remaining : minRun;
                BinaryInsertionSort(items, cursor, cursor + forcedLen, cursor + runLen, cmp);
                runLen = forcedLen;
            }

            runStack.Add((cursor, runLen));
            MergeCollapse(items, runStack, cmp);

            cursor += runLen;
            remaining -= runLen;
        }

        MergeForceCollapse(items, runStack, cmp);
    }

    public static int CountNaturalRuns<T>(ReadOnlySpan<T> items, IComparer<T>? comparer = null)
    {
        if (items.Length == 0)
        {
            return 0;
        }

        if (items.Length == 1)
        {
            return 1;
        }

        IComparer<T> cmp = comparer ?? Comparer<T>.Default;
        int runs = 0;
        int i = 0;

        while (i < items.Length)
        {
            runs++;
            int runEnd = i + 1;
            if (runEnd >= items.Length)
            {
                break;
            }

            if (cmp.Compare(items[runEnd], items[i]) < 0)
            {
                while (runEnd + 1 < items.Length && cmp.Compare(items[runEnd + 1], items[runEnd]) < 0)
                {
                    runEnd++;
                }
            }
            else
            {
                while (runEnd + 1 < items.Length && cmp.Compare(items[runEnd + 1], items[runEnd]) >= 0)
                {
                    runEnd++;
                }
            }

            i = runEnd + 1;
        }

        return runs;
    }

    public static void BinaryInsertionSort<T>(T[] items, int left, int right, int sortedEnd, IComparer<T> comparer)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(comparer);

        if (sortedEnd == left)
        {
            sortedEnd++;
        }

        for (int start = sortedEnd; start < right; start++)
        {
            T pivot = items[start];
            int lo = left;
            int hi = start;

            while (lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (comparer.Compare(pivot, items[mid]) < 0)
                {
                    hi = mid;
                }
                else
                {
                    lo = mid + 1;
                }
            }

            int moveCount = start - lo;
            if (moveCount > 0)
            {
                Array.Copy(items, lo, items, lo + 1, moveCount);
            }

            items[lo] = pivot;
        }
    }

    public void MergeRuns<T>(T[] items, int start, int mid, int end, IComparer<T> comparer)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(comparer);

        if (start < 0 || mid < start || end < mid || end > items.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(mid), "Invalid run boundaries for merge.");
        }

        int leftLen = mid - start;
        int rightLen = end - mid;
        if (leftLen == 0 || rightLen == 0)
        {
            return;
        }

        int k = GallopRight(items[mid], items, start, leftLen, 0, comparer);
        start += k;
        leftLen -= k;
        if (leftLen == 0)
        {
            return;
        }

        rightLen = GallopLeft(items[start + leftLen - 1], items, mid, rightLen, rightLen - 1, comparer);
        if (rightLen == 0)
        {
            return;
        }

        MergeCount++;
        if (leftLen <= rightLen)
        {
            MergeLow(items, start, leftLen, mid, rightLen, comparer);
        }
        else
        {
            MergeHigh(items, start, leftLen, mid, rightLen, comparer);
        }
    }

    private void MergeCollapse<T>(T[] items, List<(int Start, int Length)> stack, IComparer<T> comparer)
    {
        while (stack.Count > 1)
        {
            int n = stack.Count - 2;
            bool needMerge =
                (n > 0 && stack[n - 1].Length <= stack[n].Length + stack[n + 1].Length) ||
                (n > 1 && stack[n - 2].Length <= stack[n - 1].Length + stack[n].Length);

            if (needMerge)
            {
                if (n > 0 && stack[n - 1].Length < stack[n + 1].Length)
                {
                    n--;
                }

                MergeAdjacent(items, stack, n, comparer);
            }
            else if (stack[n].Length <= stack[n + 1].Length)
            {
                MergeAdjacent(items, stack, n, comparer);
            }
            else
            {
                break;
            }
        }
    }

    private void MergeForceCollapse<T>(T[] items, List<(int Start, int Length)> stack, IComparer<T> comparer)
    {
        while (stack.Count > 1)
        {
            int n = stack.Count - 2;
            if (n > 0 && stack[n - 1].Length < stack[n + 1].Length)
            {
                n--;
            }

            MergeAdjacent(items, stack, n, comparer);
        }
    }

    private void MergeAdjacent<T>(T[] items, List<(int Start, int Length)> stack, int index, IComparer<T> comparer)
    {
        (int leftStart, int leftLen) = stack[index];
        (int rightStart, int rightLen) = stack[index + 1];

        MergeRuns(items, leftStart, rightStart, rightStart + rightLen, comparer);

        stack[index] = (leftStart, leftLen + rightLen);
        stack.RemoveAt(index + 1);
    }

    private void MergeLow<T>(T[] items, int base1, int len1, int base2, int len2, IComparer<T> comparer)
    {
        T[] temp = new T[len1];
        Array.Copy(items, base1, temp, 0, len1);

        int cursor1 = 0;
        int cursor2 = base2;
        int dest = base1;
        int minGallop = _minGallopStart;

        while (cursor1 < len1 && cursor2 < base2 + len2)
        {
            int count1 = 0;
            int count2 = 0;

            do
            {
                if (comparer.Compare(items[cursor2], temp[cursor1]) < 0)
                {
                    items[dest++] = items[cursor2++];
                    count2++;
                    count1 = 0;
                    if (cursor2 >= base2 + len2)
                    {
                        break;
                    }
                }
                else
                {
                    items[dest++] = temp[cursor1++];
                    count1++;
                    count2 = 0;
                    if (cursor1 >= len1)
                    {
                        break;
                    }
                }
            }
            while ((count1 | count2) < minGallop);

            if (cursor1 >= len1 || cursor2 >= base2 + len2)
            {
                break;
            }

            GallopCount++;
            int run1 = GallopRight(items[cursor2], temp, cursor1, len1 - cursor1, 0, comparer);
            if (run1 > 0)
            {
                Array.Copy(temp, cursor1, items, dest, run1);
                dest += run1;
                cursor1 += run1;
                if (cursor1 >= len1)
                {
                    break;
                }
            }

            items[dest++] = items[cursor2++];
            if (cursor2 >= base2 + len2)
            {
                break;
            }

            int run2 = GallopLeft(temp[cursor1], items, cursor2, (base2 + len2) - cursor2, 0, comparer);
            if (run2 > 0)
            {
                Array.Copy(items, cursor2, items, dest, run2);
                dest += run2;
                cursor2 += run2;
                if (cursor2 >= base2 + len2)
                {
                    break;
                }
            }

            items[dest++] = temp[cursor1++];
            if (run1 >= _minGallopStart || run2 >= _minGallopStart)
            {
                minGallop = Math.Max(1, minGallop - 1);
            }
            else
            {
                minGallop++;
            }
        }

        if (cursor1 < len1)
        {
            Array.Copy(temp, cursor1, items, dest, len1 - cursor1);
        }
    }

    private void MergeHigh<T>(T[] items, int base1, int len1, int base2, int len2, IComparer<T> comparer)
    {
        T[] temp = new T[len2];
        Array.Copy(items, base2, temp, 0, len2);

        int cursor1 = base1 + len1 - 1;
        int cursor2 = len2 - 1;
        int dest = base2 + len2 - 1;

        while (cursor1 >= base1 && cursor2 >= 0)
        {
            if (comparer.Compare(temp[cursor2], items[cursor1]) < 0)
            {
                items[dest--] = items[cursor1--];
            }
            else
            {
                items[dest--] = temp[cursor2--];
            }
        }

        if (cursor2 >= 0)
        {
            Array.Copy(temp, 0, items, base1, cursor2 + 1);
        }
    }

    private static int CountAndMakeAscending<T>(T[] items, int lo, int hi, IComparer<T> comparer)
    {
        int runHi = lo + 1;
        if (runHi >= hi)
        {
            return 1;
        }

        if (comparer.Compare(items[runHi++], items[lo]) < 0)
        {
            while (runHi < hi && comparer.Compare(items[runHi], items[runHi - 1]) < 0)
            {
                runHi++;
            }

            Array.Reverse(items, lo, runHi - lo);
        }
        else
        {
            while (runHi < hi && comparer.Compare(items[runHi], items[runHi - 1]) >= 0)
            {
                runHi++;
            }
        }

        return runHi - lo;
    }

    private static int GallopLeft<T>(T key, T[] array, int start, int length, int hint, IComparer<T> comparer)
    {
        int lastOffset = 0;
        int offset = 1;

        if (comparer.Compare(key, array[start + hint]) > 0)
        {
            int maxOffset = length - hint;
            while (offset < maxOffset && comparer.Compare(key, array[start + hint + offset]) > 0)
            {
                lastOffset = offset;
                offset = (offset << 1) + 1;
                if (offset <= 0)
                {
                    offset = maxOffset;
                }
            }

            offset = Math.Min(offset, maxOffset);
            lastOffset += hint;
            offset += hint;
        }
        else
        {
            int maxOffset = hint + 1;
            while (offset < maxOffset && comparer.Compare(key, array[start + hint - offset]) <= 0)
            {
                lastOffset = offset;
                offset = (offset << 1) + 1;
                if (offset <= 0)
                {
                    offset = maxOffset;
                }
            }

            offset = Math.Min(offset, maxOffset);
            int temp = lastOffset;
            lastOffset = hint - offset;
            offset = hint - temp;
        }

        lastOffset++;
        while (lastOffset < offset)
        {
            int mid = lastOffset + ((offset - lastOffset) >> 1);
            if (comparer.Compare(key, array[start + mid]) > 0)
            {
                lastOffset = mid + 1;
            }
            else
            {
                offset = mid;
            }
        }

        return offset;
    }

    private static int GallopRight<T>(T key, T[] array, int start, int length, int hint, IComparer<T> comparer)
    {
        int offset = 1;
        int lastOffset = 0;

        if (comparer.Compare(key, array[start + hint]) < 0)
        {
            int maxOffset = hint + 1;
            while (offset < maxOffset && comparer.Compare(key, array[start + hint - offset]) < 0)
            {
                lastOffset = offset;
                offset = (offset << 1) + 1;
                if (offset <= 0)
                {
                    offset = maxOffset;
                }
            }

            offset = Math.Min(offset, maxOffset);
            int temp = lastOffset;
            lastOffset = hint - offset;
            offset = hint - temp;
        }
        else
        {
            int maxOffset = length - hint;
            while (offset < maxOffset && comparer.Compare(key, array[start + hint + offset]) >= 0)
            {
                lastOffset = offset;
                offset = (offset << 1) + 1;
                if (offset <= 0)
                {
                    offset = maxOffset;
                }
            }

            offset = Math.Min(offset, maxOffset);
            lastOffset += hint;
            offset += hint;
        }

        lastOffset++;
        while (lastOffset < offset)
        {
            int mid = lastOffset + ((offset - lastOffset) >> 1);
            if (comparer.Compare(key, array[start + mid]) < 0)
            {
                offset = mid;
            }
            else
            {
                lastOffset = mid + 1;
            }
        }

        return offset;
    }
}
