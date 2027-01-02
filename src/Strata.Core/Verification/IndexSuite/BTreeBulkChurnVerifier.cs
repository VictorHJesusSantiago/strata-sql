using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Strata.Core.Index;

namespace Strata.Core.Verification.IndexSuite;

public sealed record BulkChurnOptions(
    int Order = 8,
    int KeyCount = 500,
    int OverwritePasses = 3,
    int Seed = 42,
    bool VerifyPersistence = true);

public sealed record BulkChurnReport(
    int ExpectedCount,
    int ActualCount,
    int Height,
    int OverwriteOperations,
    int MaxNodesVisited,
    double AverageNodesVisited,
    bool PersistenceVerified,
    IReadOnlyList<string> Failures)
{
    public bool Succeeded => Failures.Count == 0;
}

public sealed class BTreeBulkChurnVerifier
{
    public BulkChurnReport Verify(BulkChurnOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Order < 4)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "B+ tree order must be at least 4.");
        }

        if (options.KeyCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "KeyCount must be positive.");
        }

        if (options.OverwritePasses < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "OverwritePasses cannot be negative.");
        }

        Random rng = new(options.Seed);
        BPlusTreeIndex tree = new(options.Order);
        SortedDictionary<long, RecordPointer> reference = new();
        List<string> failures = new();

        long[] keys = GenerateShuffledKeys(options.KeyCount, rng);
        for (int i = 0; i < keys.Length; i++)
        {
            RecordPointer ptr = new(i / 64 + 1, i % 64);
            tree.Insert(keys[i], ptr);
            reference[keys[i]] = ptr;
        }

        int overwriteOps = 0;
        for (int pass = 1; pass <= options.OverwritePasses; pass++)
        {
            Shuffle(keys, rng);
            int sliceLength = Math.Max(1, keys.Length / 2);
            for (int i = 0; i < sliceLength; i++)
            {
                long key = keys[i];
                RecordPointer updated = new(pass * 1000 + i / 32, i % 32);
                tree.Insert(key, updated);
                reference[key] = updated;
                overwriteOps++;
            }
        }

        if (tree.Count != reference.Count)
        {
            failures.Add($"Count mismatch after churn: expected {reference.Count}, got {tree.Count}.");
        }

        (int maxVisited, double avgVisited) = VerifyLookups(tree, reference, failures, "live");
        VerifyMissingKeys(tree, reference, failures);
        VerifyFullRangeOrder(tree, reference, failures, "live");

        bool persistenceVerified = false;
        if (options.VerifyPersistence)
        {
            persistenceVerified = VerifyPersistenceRoundTrip(tree, reference, failures);
        }

        return new BulkChurnReport(
            reference.Count,
            tree.Count,
            tree.Height,
            overwriteOps,
            maxVisited,
            avgVisited,
            persistenceVerified,
            failures);
    }

    public BulkChurnReport VerifySequentialAndReverse(int order, int keyCount)
    {
        if (order < 4)
        {
            throw new ArgumentOutOfRangeException(nameof(order), "B+ tree order must be at least 4.");
        }

        if (keyCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(keyCount), "KeyCount must be positive.");
        }

        BPlusTreeIndex ascending = new(order);
        BPlusTreeIndex descending = new(order);
        SortedDictionary<long, RecordPointer> reference = new();
        List<string> failures = new();

        for (int i = 0; i < keyCount; i++)
        {
            long key = i * 3L - keyCount;
            RecordPointer ptr = new(i / 16, i % 16);
            ascending.Insert(key, ptr);
            reference[key] = ptr;
        }

        for (int i = keyCount - 1; i >= 0; i--)
        {
            long key = i * 3L - keyCount;
            RecordPointer ptr = new(i / 16, i % 16);
            descending.Insert(key, ptr);
        }

        if (ascending.Count != descending.Count)
        {
            failures.Add($"Sequential vs reverse count mismatch: {ascending.Count} vs {descending.Count}.");
        }

        (int ascMax, double ascAvg) = VerifyLookups(ascending, reference, failures, "ascending");
        (int descMax, double descAvg) = VerifyLookups(descending, reference, failures, "descending");
        VerifyFullRangeOrder(ascending, reference, failures, "ascending");
        VerifyFullRangeOrder(descending, reference, failures, "descending");

        int maxHeight = Math.Max(ascending.Height, descending.Height);
        int maxVisited = Math.Max(ascMax, descMax);
        double avgVisited = (ascAvg + descAvg) / 2.0;

        return new BulkChurnReport(
            reference.Count,
            ascending.Count,
            maxHeight,
            0,
            maxVisited,
            avgVisited,
            false,
            failures);
    }

    private static (int MaxVisited, double AverageVisited) VerifyLookups(
        BPlusTreeIndex tree,
        SortedDictionary<long, RecordPointer> reference,
        List<string> failures,
        string phase)
    {
        int maxVisited = 0;
        long totalVisited = 0;
        int checkedCount = 0;

        foreach (KeyValuePair<long, RecordPointer> entry in reference)
        {
            if (!tree.TryFind(entry.Key, out RecordPointer actual, out int visited))
            {
                failures.Add($"[{phase}] Missing key {entry.Key}.");
                continue;
            }

            if (actual != entry.Value)
            {
                failures.Add($"[{phase}] Pointer mismatch for key {entry.Key}: expected {entry.Value}, got {actual}.");
            }

            if (visited > tree.Height)
            {
                failures.Add($"[{phase}] Key {entry.Key} visited {visited} nodes exceeding height {tree.Height}.");
            }

            if (visited > maxVisited)
            {
                maxVisited = visited;
            }

            totalVisited += visited;
            checkedCount++;
        }

        double avg = checkedCount == 0 ? 0.0 : (double)totalVisited / checkedCount;
        return (maxVisited, avg);
    }

    private static void VerifyMissingKeys(
        BPlusTreeIndex tree,
        SortedDictionary<long, RecordPointer> reference,
        List<string> failures)
    {
        long[] probes = { long.MinValue, -999_999_999L, 1L, 3L, 999_999_999L, long.MaxValue };
        foreach (long probe in probes)
        {
            if (reference.ContainsKey(probe))
            {
                continue;
            }

            if (tree.TryFind(probe, out RecordPointer found, out _))
            {
                failures.Add($"Unexpected hit for missing key {probe}: {found}.");
            }
        }
    }

    private static void VerifyFullRangeOrder(
        BPlusTreeIndex tree,
        SortedDictionary<long, RecordPointer> reference,
        List<string> failures,
        string phase)
    {
        IReadOnlyList<(long Key, RecordPointer Pointer)> actual = tree.RangeSearch(long.MinValue, long.MaxValue);
        if (actual.Count != reference.Count)
        {
            failures.Add($"[{phase}] Full range count mismatch: expected {reference.Count}, got {actual.Count}.");
            return;
        }

        KeyValuePair<long, RecordPointer>[] expected = reference.ToArray();
        for (int i = 0; i < actual.Count; i++)
        {
            if (actual[i].Key != expected[i].Key || actual[i].Pointer != expected[i].Value)
            {
                failures.Add($"[{phase}] Range mismatch at index {i}: expected ({expected[i].Key},{expected[i].Value}), got ({actual[i].Key},{actual[i].Pointer}).");
                break;
            }

            if (i > 0 && actual[i].Key <= actual[i - 1].Key)
            {
                failures.Add($"[{phase}] Non-monotonic key order at index {i}: {actual[i - 1].Key} >= {actual[i].Key}.");
                break;
            }
        }
    }

    private static bool VerifyPersistenceRoundTrip(
        BPlusTreeIndex tree,
        SortedDictionary<long, RecordPointer> reference,
        List<string> failures)
    {
        string tempPath = Path.Combine(Path.GetTempPath(), $"strata_bplus_churn_{Guid.NewGuid():N}.sidx");
        try
        {
            tree.SaveToFile(tempPath);
            BPlusTreeIndex reloaded = BPlusTreeIndex.LoadFromFile(tempPath);
            if (reloaded.Count != reference.Count)
            {
                failures.Add($"[persistence] Reloaded count mismatch: expected {reference.Count}, got {reloaded.Count}.");
                return false;
            }

            int beforeFailures = failures.Count;
            VerifyLookups(reloaded, reference, failures, "persistence");
            VerifyFullRangeOrder(reloaded, reference, failures, "persistence");
            return failures.Count == beforeFailures;
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    private static long[] GenerateShuffledKeys(int count, Random rng)
    {
        long[] keys = new long[count];
        for (int i = 0; i < count; i++)
        {
            keys[i] = i * 4L + 2L;
        }

        Shuffle(keys, rng);
        return keys;
    }

    private static void Shuffle(long[] values, Random rng)
    {
        for (int i = values.Length - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (values[i], values[j]) = (values[j], values[i]);
        }
    }
}
