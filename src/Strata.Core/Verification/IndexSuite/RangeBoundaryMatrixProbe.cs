using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Index;

namespace Strata.Core.Verification.IndexSuite;

public sealed record RangeProbeCase(
    string Label,
    long MinKey,
    long MaxKey,
    int ExpectedCount,
    int ActualCount,
    bool Passed,
    string? Error);

public sealed record RangeMatrixReport(
    int TotalCases,
    int PassedCases,
    int FailedCases,
    IReadOnlyList<RangeProbeCase> Cases)
{
    public bool AllPassed => FailedCases == 0;
}

public sealed class RangeBoundaryMatrixProbe
{
    public RangeMatrixReport RunMatrix(BPlusTreeIndex tree, IReadOnlyDictionary<long, RecordPointer> expected)
    {
        ArgumentNullException.ThrowIfNull(tree);
        ArgumentNullException.ThrowIfNull(expected);

        List<KeyValuePair<long, RecordPointer>> sorted = expected
            .OrderBy(kv => kv.Key)
            .ToList();

        List<RangeProbeCase> cases = new();
        if (sorted.Count == 0)
        {
            cases.Add(EvaluateCase(tree, sorted, "empty_full", long.MinValue, long.MaxValue));
            cases.Add(EvaluateCase(tree, sorted, "empty_point", 0L, 0L));
            cases.Add(EvaluateCase(tree, sorted, "empty_inverted", 10L, -10L));
            return BuildReport(cases);
        }

        long minKey = sorted[0].Key;
        long maxKey = sorted[^1].Key;
        long medianKey = sorted[sorted.Count / 2].Key;
        long lowerQuartile = sorted[sorted.Count / 4].Key;
        long upperQuartile = sorted[(sorted.Count * 3) / 4].Key;

        cases.Add(EvaluateCase(tree, sorted, "full_extreme_bounds", long.MinValue, long.MaxValue));
        cases.Add(EvaluateCase(tree, sorted, "full_exact_bounds", minKey, maxKey));
        cases.Add(EvaluateCase(tree, sorted, "inverted_full", maxKey, minKey));
        cases.Add(EvaluateCase(tree, sorted, "single_min", minKey, minKey));
        cases.Add(EvaluateCase(tree, sorted, "single_median", medianKey, medianKey));
        cases.Add(EvaluateCase(tree, sorted, "single_max", maxKey, maxKey));
        cases.Add(EvaluateCase(tree, sorted, "quartile_lower_half", minKey, medianKey));
        cases.Add(EvaluateCase(tree, sorted, "quartile_upper_half", medianKey, maxKey));
        cases.Add(EvaluateCase(tree, sorted, "quartile_inner_band", lowerQuartile, upperQuartile));

        if (minKey > long.MinValue)
        {
            long belowMin = minKey - 1;
            cases.Add(EvaluateCase(tree, sorted, "below_min_miss", long.MinValue, belowMin));
            cases.Add(EvaluateCase(tree, sorted, "single_below_min", belowMin, belowMin));
            cases.Add(EvaluateCase(tree, sorted, "straddle_min", belowMin, lowerQuartile));
        }

        if (maxKey < long.MaxValue)
        {
            long aboveMax = maxKey + 1;
            cases.Add(EvaluateCase(tree, sorted, "above_max_miss", aboveMax, long.MaxValue));
            cases.Add(EvaluateCase(tree, sorted, "single_above_max", aboveMax, aboveMax));
            cases.Add(EvaluateCase(tree, sorted, "straddle_max", upperQuartile, aboveMax));
        }

        long? interiorGap = FindInteriorGap(sorted);
        if (interiorGap.HasValue)
        {
            long gap = interiorGap.Value;
            cases.Add(EvaluateCase(tree, sorted, "interior_gap_miss", gap, gap));
        }

        return BuildReport(cases);
    }

    public RangeMatrixReport VerifySlidingWindows(
        BPlusTreeIndex tree,
        IReadOnlyDictionary<long, RecordPointer> expected,
        int windowWidth)
    {
        ArgumentNullException.ThrowIfNull(tree);
        ArgumentNullException.ThrowIfNull(expected);
        if (windowWidth <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(windowWidth), "WindowWidth must be positive.");
        }

        List<KeyValuePair<long, RecordPointer>> sorted = expected
            .OrderBy(kv => kv.Key)
            .ToList();

        List<RangeProbeCase> cases = new();
        if (sorted.Count == 0)
        {
            return BuildReport(cases);
        }

        for (int start = 0; start < sorted.Count; start += Math.Max(1, windowWidth / 2))
        {
            int end = Math.Min(sorted.Count - 1, start + windowWidth - 1);
            long minKey = sorted[start].Key;
            long maxKey = sorted[end].Key;
            cases.Add(EvaluateCase(tree, sorted, $"window_{start}_{end}", minKey, maxKey));
            if (end == sorted.Count - 1)
            {
                break;
            }
        }

        return BuildReport(cases);
    }

    private static RangeProbeCase EvaluateCase(
        BPlusTreeIndex tree,
        List<KeyValuePair<long, RecordPointer>> sortedOracle,
        string label,
        long minKey,
        long maxKey)
    {
        List<KeyValuePair<long, RecordPointer>> expectedSlice = minKey > maxKey
            ? new List<KeyValuePair<long, RecordPointer>>()
            : sortedOracle.Where(kv => kv.Key >= minKey && kv.Key <= maxKey).ToList();

        IReadOnlyList<(long Key, RecordPointer Pointer)> actual = tree.RangeSearch(minKey, maxKey);
        if (actual.Count != expectedSlice.Count)
        {
            return new RangeProbeCase(
                label,
                minKey,
                maxKey,
                expectedSlice.Count,
                actual.Count,
                false,
                $"Count mismatch: expected {expectedSlice.Count}, got {actual.Count}.");
        }

        for (int i = 0; i < actual.Count; i++)
        {
            if (i > 0 && actual[i].Key <= actual[i - 1].Key)
            {
                return new RangeProbeCase(
                    label,
                    minKey,
                    maxKey,
                    expectedSlice.Count,
                    actual.Count,
                    false,
                    $"Non-ascending order at index {i}: {actual[i - 1].Key} >= {actual[i].Key}.");
            }

            if (actual[i].Key != expectedSlice[i].Key || actual[i].Pointer != expectedSlice[i].Value)
            {
                return new RangeProbeCase(
                    label,
                    minKey,
                    maxKey,
                    expectedSlice.Count,
                    actual.Count,
                    false,
                    $"Mismatch at index {i}: expected ({expectedSlice[i].Key},{expectedSlice[i].Value}), got ({actual[i].Key},{actual[i].Pointer}).");
            }
        }

        return new RangeProbeCase(label, minKey, maxKey, expectedSlice.Count, actual.Count, true, null);
    }

    private static long? FindInteriorGap(List<KeyValuePair<long, RecordPointer>> sorted)
    {
        for (int i = 1; i < sorted.Count; i++)
        {
            long prev = sorted[i - 1].Key;
            long curr = sorted[i].Key;
            if (curr > prev && prev < long.MaxValue && curr - prev > 1)
            {
                return prev + 1;
            }
        }

        return null;
    }

    private static RangeMatrixReport BuildReport(List<RangeProbeCase> cases)
    {
        int passed = cases.Count(c => c.Passed);
        int failed = cases.Count - passed;
        return new RangeMatrixReport(cases.Count, passed, failed, cases);
    }
}
