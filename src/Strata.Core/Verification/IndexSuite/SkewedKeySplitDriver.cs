using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Index;

namespace Strata.Core.Verification.IndexSuite;

public enum SkewPattern
{
    AscendingRun,
    DescendingRun,
    HotBucketZipf,
    AlternatingExtremes
}

public sealed record SkewSplitResult(
    SkewPattern Pattern,
    int Order,
    int InsertedCount,
    int FinalHeight,
    int MaxVisitedDepth,
    int ExpectedMaxHeight,
    IReadOnlyList<long> SampleKeys,
    IReadOnlyList<string> Violations)
{
    public bool Passed => Violations.Count == 0;
}

public sealed class SkewedKeySplitDriver
{
    public SkewSplitResult RunPattern(SkewPattern pattern, int order, int keyCount, int seed = 7)
    {
        if (order < 4)
        {
            throw new ArgumentOutOfRangeException(nameof(order), "B+ tree order must be at least 4.");
        }

        if (keyCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(keyCount), "KeyCount must be positive.");
        }

        IReadOnlyList<long> keys = GenerateKeys(pattern, keyCount, seed);
        BPlusTreeIndex tree = new(order);
        SortedDictionary<long, RecordPointer> oracle = new();
        List<string> violations = new();

        int previousHeight = tree.Height;
        for (int i = 0; i < keys.Count; i++)
        {
            long key = keys[i];
            RecordPointer ptr = new(i / 32 + 1, i % 32);
            tree.Insert(key, ptr);
            oracle[key] = ptr;

            if (tree.Height < previousHeight)
            {
                violations.Add($"Tree height regressed from {previousHeight} to {tree.Height} at insert {i}.");
            }

            previousHeight = tree.Height;
        }

        int expectedMaxHeight = ComputeHeightBound(order, oracle.Count);
        if (tree.Height > expectedMaxHeight)
        {
            violations.Add($"Height {tree.Height} exceeded theoretical upper bound {expectedMaxHeight} for order {order} and {oracle.Count} keys.");
        }

        if (tree.Count != oracle.Count)
        {
            violations.Add($"Count mismatch: expected {oracle.Count}, got {tree.Count}.");
        }

        int maxVisitedDepth = ValidateOracleParity(tree, oracle, violations);
        IReadOnlyList<long> samples = keys.Take(Math.Min(10, keys.Count)).ToArray();

        return new SkewSplitResult(
            pattern,
            order,
            oracle.Count,
            tree.Height,
            maxVisitedDepth,
            expectedMaxHeight,
            samples,
            violations);
    }

    public IReadOnlyList<SkewSplitResult> RunAllPatterns(int order, int keyCount, int seed = 7)
    {
        SkewPattern[] patterns =
        {
            SkewPattern.AscendingRun,
            SkewPattern.DescendingRun,
            SkewPattern.HotBucketZipf,
            SkewPattern.AlternatingExtremes
        };

        List<SkewSplitResult> results = new(patterns.Length);
        foreach (SkewPattern pattern in patterns)
        {
            results.Add(RunPattern(pattern, order, keyCount, seed));
        }

        return results;
    }

    public SkewSplitResult VerifyMultiClusterHotspots(int order, int clusterCount, int keysPerCluster, long gapStride)
    {
        if (order < 4)
        {
            throw new ArgumentOutOfRangeException(nameof(order), "B+ tree order must be at least 4.");
        }

        if (clusterCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(clusterCount), "ClusterCount must be positive.");
        }

        if (keysPerCluster <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(keysPerCluster), "KeysPerCluster must be positive.");
        }

        if (gapStride < keysPerCluster)
        {
            throw new ArgumentOutOfRangeException(nameof(gapStride), "GapStride must be at least KeysPerCluster.");
        }

        BPlusTreeIndex tree = new(order);
        SortedDictionary<long, RecordPointer> oracle = new();
        List<long> samples = new();
        List<string> violations = new();

        for (int cluster = 0; cluster < clusterCount; cluster++)
        {
            long baseKey = cluster * gapStride;
            for (int offset = 0; offset < keysPerCluster; offset++)
            {
                long key = baseKey + offset;
                RecordPointer ptr = new(cluster + 1, offset);
                tree.Insert(key, ptr);
                oracle[key] = ptr;
                if (offset == 0 && samples.Count < 10)
                {
                    samples.Add(key);
                }
            }
        }

        for (int cluster = 0; cluster < clusterCount; cluster++)
        {
            long minKey = cluster * gapStride;
            long maxKey = minKey + keysPerCluster - 1;
            IReadOnlyList<(long Key, RecordPointer Pointer)> slice = tree.RangeSearch(minKey, maxKey);
            if (slice.Count != keysPerCluster)
            {
                violations.Add($"Cluster {cluster} range [{minKey}, {maxKey}] expected {keysPerCluster} keys, got {slice.Count}.");
            }
        }

        int maxVisited = ValidateOracleParity(tree, oracle, violations);
        int expectedMaxHeight = ComputeHeightBound(order, oracle.Count);
        if (tree.Height > expectedMaxHeight)
        {
            violations.Add($"Multi-cluster height {tree.Height} exceeded upper bound {expectedMaxHeight}.");
        }

        return new SkewSplitResult(
            SkewPattern.HotBucketZipf,
            order,
            oracle.Count,
            tree.Height,
            maxVisited,
            expectedMaxHeight,
            samples,
            violations);
    }

    private static IReadOnlyList<long> GenerateKeys(SkewPattern pattern, int keyCount, int seed)
    {
        List<long> keys = new(keyCount);
        switch (pattern)
        {
            case SkewPattern.AscendingRun:
                for (int i = 0; i < keyCount; i++)
                {
                    keys.Add(i * 2L);
                }
                break;

            case SkewPattern.DescendingRun:
                for (int i = keyCount - 1; i >= 0; i--)
                {
                    keys.Add(i * 2L);
                }
                break;

            case SkewPattern.HotBucketZipf:
                Random rng = new(seed);
                for (int i = 0; i < keyCount; i++)
                {
                    double u = rng.NextDouble();
                    long cluster = u < 0.70 ? 0L : u < 0.90 ? 1L : 2L;
                    long baseKey = cluster * 100_000L;
                    keys.Add(baseKey + i);
                }
                break;

            case SkewPattern.AlternatingExtremes:
                int lo = 0;
                int hi = keyCount - 1;
                bool takeLow = true;
                while (lo <= hi)
                {
                    keys.Add(takeLow ? lo++ * 5L : hi-- * 5L);
                    takeLow = !takeLow;
                }
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(pattern), pattern, "Unsupported skew pattern.");
        }

        return keys;
    }

    private static int ValidateOracleParity(
        BPlusTreeIndex tree,
        SortedDictionary<long, RecordPointer> oracle,
        List<string> violations)
    {
        int maxVisited = 0;
        foreach (KeyValuePair<long, RecordPointer> entry in oracle)
        {
            if (!tree.TryFind(entry.Key, out RecordPointer actual, out int visited))
            {
                violations.Add($"Missing key {entry.Key} after skewed splits.");
                continue;
            }

            if (actual != entry.Value)
            {
                violations.Add($"Pointer mismatch on key {entry.Key}: expected {entry.Value}, got {actual}.");
            }

            if (visited > maxVisited)
            {
                maxVisited = visited;
            }

            if (visited > tree.Height)
            {
                violations.Add($"Visited {visited} nodes for key {entry.Key}, exceeding height {tree.Height}.");
            }
        }

        IReadOnlyList<(long Key, RecordPointer Pointer)> full = tree.RangeSearch(long.MinValue, long.MaxValue);
        if (full.Count != oracle.Count)
        {
            violations.Add($"Full leaf chain scan count {full.Count} differs from expected {oracle.Count}.");
            return maxVisited;
        }

        for (int i = 1; i < full.Count; i++)
        {
            if (full[i].Key <= full[i - 1].Key)
            {
                violations.Add($"Leaf chain order violation at index {i}: {full[i - 1].Key} >= {full[i].Key}.");
                break;
            }
        }

        return maxVisited;
    }

    private static int ComputeHeightBound(int order, int keyCount)
    {
        if (keyCount <= 1)
        {
            return 1;
        }

        int minFanout = Math.Max(2, order / 2);
        return (int)Math.Ceiling(Math.Log(keyCount, minFanout)) + 2;
    }
}
