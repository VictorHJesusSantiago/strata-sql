using System;
using System.Collections.Generic;

namespace Strata.Core.Execution.JoinStrategies;

public readonly record struct ZigZagMatch<TLeft, TRight>(TLeft Left, TRight Right);

public sealed record ZigZagJoinStats(
    int LeftSeeks,
    int RightSeeks,
    int LeftComparisons,
    int RightComparisons,
    int SkippedLeft,
    int SkippedRight,
    int MatchedPairs,
    int DistinctMatchedKeys);

public sealed class ZigZagMergeIndexJoin<TKey, TLeft, TRight>
    where TKey : notnull
{
    private readonly Func<TLeft, TKey> _leftKeySelector;
    private readonly Func<TRight, TKey> _rightKeySelector;
    private readonly IComparer<TKey> _comparer;
    private readonly bool _validateSortOrder;

    public ZigZagMergeIndexJoin(
        Func<TLeft, TKey> leftKeySelector,
        Func<TRight, TKey> rightKeySelector,
        IComparer<TKey>? comparer = null,
        bool validateSortOrder = true)
    {
        _leftKeySelector = leftKeySelector ?? throw new ArgumentNullException(nameof(leftKeySelector));
        _rightKeySelector = rightKeySelector ?? throw new ArgumentNullException(nameof(rightKeySelector));
        _comparer = comparer ?? Comparer<TKey>.Default;
        _validateSortOrder = validateSortOrder;
    }

    public ZigZagJoinStats? LastStats { get; private set; }

    public IReadOnlyList<ZigZagMatch<TLeft, TRight>> Intersect(
        IReadOnlyList<TLeft> left,
        IReadOnlyList<TRight> right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);

        var matches = new List<ZigZagMatch<TLeft, TRight>>();
        ExecuteCore(left, right, (l, r) => matches.Add(new ZigZagMatch<TLeft, TRight>(l, r)), null);
        return matches;
    }

    public IReadOnlyList<TKey> IntersectKeys(
        IReadOnlyList<TLeft> left,
        IReadOnlyList<TRight> right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);

        var keys = new List<TKey>();
        ExecuteCore(left, right, null, keys.Add);
        return keys;
    }

    public long CountMatches(IReadOnlyList<TLeft> left, IReadOnlyList<TRight> right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);

        long count = 0;
        ExecuteCore(left, right, (_, _) => count++, null);
        return count;
    }

    private void ExecuteCore(
        IReadOnlyList<TLeft> left,
        IReadOnlyList<TRight> right,
        Action<TLeft, TRight>? onMatch,
        Action<TKey>? onDistinctKey)
    {
        if (_validateSortOrder)
        {
            ValidateSorted(left, _leftKeySelector, nameof(left));
            ValidateSorted(right, _rightKeySelector, nameof(right));
        }

        int li = 0;
        int ri = 0;
        int leftSeeks = 0;
        int rightSeeks = 0;
        int leftComparisons = 0;
        int rightComparisons = 0;
        int skippedLeft = 0;
        int skippedRight = 0;
        int matchedPairs = 0;
        int distinctMatchedKeys = 0;

        while (li < left.Count && ri < right.Count)
        {
            TKey leftKey = _leftKeySelector(left[li]);
            TKey rightKey = _rightKeySelector(right[ri]);
            int cmp = _comparer.Compare(leftKey, rightKey);
            leftComparisons++;

            if (cmp == 0)
            {
                distinctMatchedKeys++;
                onDistinctKey?.Invoke(leftKey);

                int leftEnd = AdvanceRun(left, _leftKeySelector, li, leftKey, ref leftComparisons);
                int rightEnd = AdvanceRun(right, _rightKeySelector, ri, rightKey, ref rightComparisons);

                for (int i = li; i < leftEnd; i++)
                {
                    TLeft lRow = left[i];
                    for (int j = ri; j < rightEnd; j++)
                    {
                        matchedPairs++;
                        onMatch?.Invoke(lRow, right[j]);
                    }
                }

                li = leftEnd;
                ri = rightEnd;
            }
            else if (cmp < 0)
            {
                leftSeeks++;
                int nextLi = GallopSeek(left, _leftKeySelector, li + 1, rightKey, ref leftComparisons);
                skippedLeft += nextLi - li;
                li = nextLi;
            }
            else
            {
                rightSeeks++;
                int nextRi = GallopSeek(right, _rightKeySelector, ri + 1, leftKey, ref rightComparisons);
                skippedRight += nextRi - ri;
                ri = nextRi;
            }
        }

        LastStats = new ZigZagJoinStats(
            leftSeeks,
            rightSeeks,
            leftComparisons,
            rightComparisons,
            skippedLeft,
            skippedRight,
            matchedPairs,
            distinctMatchedKeys);
    }

    private int AdvanceRun<TRow>(
        IReadOnlyList<TRow> rows,
        Func<TRow, TKey> keySelector,
        int start,
        TKey targetKey,
        ref int comparisons)
    {
        int idx = start + 1;
        while (idx < rows.Count)
        {
            comparisons++;
            if (_comparer.Compare(keySelector(rows[idx]), targetKey) != 0)
            {
                break;
            }

            idx++;
        }

        return idx;
    }

    private int GallopSeek<TRow>(
        IReadOnlyList<TRow> rows,
        Func<TRow, TKey> keySelector,
        int start,
        TKey target,
        ref int comparisons)
    {
        if (start >= rows.Count)
        {
            return rows.Count;
        }

        int low = start;
        int step = 1;
        int high = start;

        while (high < rows.Count)
        {
            comparisons++;
            if (_comparer.Compare(keySelector(rows[high]), target) >= 0)
            {
                break;
            }

            low = high + 1;
            int nextStep = step > (int.MaxValue / 2) ? int.MaxValue : step * 2;
            high = start + nextStep < rows.Count && start + nextStep >= start
                ? start + nextStep
                : rows.Count;
            step = nextStep;
        }

        int right = Math.Min(high, rows.Count - 1);
        int result = rows.Count;
        while (low <= right)
        {
            int mid = low + ((right - low) / 2);
            comparisons++;
            if (_comparer.Compare(keySelector(rows[mid]), target) >= 0)
            {
                result = mid;
                right = mid - 1;
            }
            else
            {
                low = mid + 1;
            }
        }

        return result;
    }

    private void ValidateSorted<TRow>(IReadOnlyList<TRow> rows, Func<TRow, TKey> keySelector, string paramName)
    {
        for (int i = 1; i < rows.Count; i++)
        {
            TKey prev = keySelector(rows[i - 1]);
            TKey curr = keySelector(rows[i]);
            if (_comparer.Compare(prev, curr) > 0)
            {
                throw new InvalidOperationException(
                    $"Input '{paramName}' is not sorted in ascending key order at index {i}.");
            }
        }
    }
}
