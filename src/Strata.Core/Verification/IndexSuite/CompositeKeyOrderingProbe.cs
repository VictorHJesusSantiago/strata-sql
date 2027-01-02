using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Index;

namespace Strata.Core.Verification.IndexSuite;

public readonly record struct CompositeKey(int PartitionId, long SequenceId, string Tag) : IComparable<CompositeKey>
{
    public int CompareTo(CompositeKey other)
    {
        int partitionCmp = PartitionId.CompareTo(other.PartitionId);
        if (partitionCmp != 0)
        {
            return partitionCmp;
        }

        int seqCmp = SequenceId.CompareTo(other.SequenceId);
        if (seqCmp != 0)
        {
            return seqCmp;
        }

        return string.CompareOrdinal(Tag ?? string.Empty, other.Tag ?? string.Empty);
    }
}

public sealed record CompositeOrderingReport(
    int TestedCount,
    int PairwiseChecks,
    int PartitionSliceChecks,
    int EncodingRoundTrips,
    IReadOnlyList<string> Violations)
{
    public bool Passed => Violations.Count == 0;
}

public sealed class CompositeKeyOrderingProbe
{
    private const int MinPartition = -32_768;
    private const int MaxPartition = 32_767;
    private const long MinSequence = 0L;
    private const long MaxSequence = (1L << 46) - 1L;

    public long EncodeOrderPreservingKey(int partitionId, long sequenceId)
    {
        if (partitionId < MinPartition || partitionId > MaxPartition)
        {
            throw new ArgumentOutOfRangeException(nameof(partitionId), $"PartitionId must be in [{MinPartition}, {MaxPartition}].");
        }

        if (sequenceId < MinSequence || sequenceId > MaxSequence)
        {
            throw new ArgumentOutOfRangeException(nameof(sequenceId), $"SequenceId must be in [{MinSequence}, {MaxSequence}].");
        }

        long shiftedPartition = partitionId - MinPartition;
        return (shiftedPartition << 46) | sequenceId;
    }

    public (int PartitionId, long SequenceId) DecodeOrderPreservingKey(long encoded)
    {
        if (encoded < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(encoded), "Encoded composite key must be non-negative.");
        }

        int partitionId = (int)((encoded >> 46) + MinPartition);
        long sequenceId = encoded & MaxSequence;
        return (partitionId, sequenceId);
    }

    public CompositeOrderingReport VerifyOrdering(IReadOnlyList<CompositeKey> keys, int btreeOrder = 8)
    {
        ArgumentNullException.ThrowIfNull(keys);
        if (btreeOrder < 4)
        {
            throw new ArgumentOutOfRangeException(nameof(btreeOrder), "B+ tree order must be at least 4.");
        }

        List<string> violations = new();
        int pairwiseChecks = CheckComparisonAxioms(keys, violations);

        List<CompositeKey> uniquePairs = keys
            .GroupBy(k => (k.PartitionId, k.SequenceId))
            .Select(g => g.OrderBy(x => x.Tag ?? string.Empty, StringComparer.Ordinal).First())
            .OrderBy(k => k)
            .ToList();

        BPlusTreeIndex tree = new(btreeOrder);
        int roundTrips = 0;

        for (int i = 0; i < uniquePairs.Count; i++)
        {
            CompositeKey key = uniquePairs[i];
            long encoded = EncodeOrderPreservingKey(key.PartitionId, key.SequenceId);
            (int decodedPart, long decodedSeq) = DecodeOrderPreservingKey(encoded);
            if (decodedPart != key.PartitionId || decodedSeq != key.SequenceId)
            {
                violations.Add($"Encoding round-trip failed for ({key.PartitionId},{key.SequenceId}) -> ({decodedPart},{decodedSeq}).");
            }

            roundTrips++;
            tree.Insert(encoded, new RecordPointer(key.PartitionId, (int)(key.SequenceId & 0xFFFF)));
        }

        IReadOnlyList<(long Key, RecordPointer Pointer)> fullScan = tree.RangeSearch(long.MinValue, long.MaxValue);
        if (fullScan.Count != uniquePairs.Count)
        {
            violations.Add($"B+ tree scan count mismatch: expected {uniquePairs.Count}, got {fullScan.Count}.");
        }
        else
        {
            for (int i = 0; i < fullScan.Count; i++)
            {
                (int part, long seq) = DecodeOrderPreservingKey(fullScan[i].Key);
                if (part != uniquePairs[i].PartitionId || seq != uniquePairs[i].SequenceId)
                {
                    violations.Add($"Ordering mismatch at index {i}: expected ({uniquePairs[i].PartitionId},{uniquePairs[i].SequenceId}), got ({part},{seq}).");
                    break;
                }
            }
        }

        int sliceChecks = VerifyPartitionSlices(tree, uniquePairs, violations);
        VerifySecondaryTieBreaking(keys, violations);

        return new CompositeOrderingReport(
            keys.Count,
            pairwiseChecks,
            sliceChecks,
            roundTrips,
            violations);
    }

    private int VerifyPartitionSlices(
        BPlusTreeIndex tree,
        List<CompositeKey> sortedUnique,
        List<string> violations)
    {
        int sliceChecks = 0;
        foreach (IGrouping<int, CompositeKey> group in sortedUnique.GroupBy(k => k.PartitionId))
        {
            long minEncoded = EncodeOrderPreservingKey(group.Key, MinSequence);
            long maxEncoded = EncodeOrderPreservingKey(group.Key, MaxSequence);
            IReadOnlyList<(long Key, RecordPointer Pointer)> slice = tree.RangeSearch(minEncoded, maxEncoded);
            int expectedCount = group.Count();
            if (slice.Count != expectedCount)
            {
                violations.Add($"Partition {group.Key} slice expected {expectedCount}, got {slice.Count}.");
            }

            sliceChecks++;
        }

        return sliceChecks;
    }

    private static void VerifySecondaryTieBreaking(IReadOnlyList<CompositeKey> keys, List<string> violations)
    {
        SecondaryStringIndex secondary = new("idx_composite_str", "composite_tbl", "comp_key");
        List<CompositeKey> sorted = keys.OrderBy(k => k).ToList();

        for (int i = 0; i < sorted.Count; i++)
        {
            CompositeKey key = sorted[i];
            string formatted = $"{key.PartitionId + 32_768:D5}:{key.SequenceId:D15}:{key.Tag ?? string.Empty}";
            secondary.Add(formatted, new RecordPointer(i / 64, i % 64));
        }

        IReadOnlyList<(string Key, RecordPointer Pointer)> range = secondary.FindRange("00000", "99999");
        for (int i = 1; i < range.Count; i++)
        {
            if (string.CompareOrdinal(range[i - 1].Key, range[i].Key) > 0)
            {
                violations.Add($"Secondary composite key ordering broken at index {i}.");
                break;
            }
        }
    }

    private static int CheckComparisonAxioms(IReadOnlyList<CompositeKey> keys, List<string> violations)
    {
        int checks = 0;
        int sampleLimit = Math.Min(keys.Count, 24);
        for (int i = 0; i < sampleLimit; i++)
        {
            if (keys[i].CompareTo(keys[i]) != 0)
            {
                violations.Add($"Reflexivity failed for {keys[i]}.");
            }

            checks++;
            for (int j = i + 1; j < sampleLimit; j++)
            {
                int ab = Math.Sign(keys[i].CompareTo(keys[j]));
                int ba = Math.Sign(keys[j].CompareTo(keys[i]));
                if (ab != -ba)
                {
                    violations.Add($"Antisymmetry failed for {keys[i]} and {keys[j]}.");
                }

                checks++;
            }
        }

        return checks;
    }
}
