using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Index.Advisors;

public enum RedundancyType
{
    ExactDuplicate,
    PrefixSubsumed,
    CoveringSubsumed,
    UnusedHighWrite
}

public sealed record IndexCatalogEntry(
    string Name,
    string TableName,
    IReadOnlyList<string> KeyColumns,
    IReadOnlyList<string> IncludedColumns,
    bool IsUnique,
    bool IsPrimaryKey,
    bool IsClustered,
    long SizeBytes,
    long ReadCount,
    long WriteCount);

public sealed record RedundancyFinding(
    string RedundantIndexName,
    string? CoveringIndexName,
    string TableName,
    RedundancyType Type,
    long ReclaimableBytes,
    long WriteOverheadSaved,
    string Explanation);

public sealed record RedundancySummary(
    int TotalFindings,
    int DuplicateCount,
    int SubsumedCount,
    int UnusedCount,
    long TotalReclaimableBytes,
    long TotalWriteOverheadSaved);

public sealed class RedundantIndexDetector
{
    private readonly long _unusedReadThreshold;
    private readonly long _minWriteCountForUnused;
    private readonly bool _checkIncludedColumns;

    public RedundantIndexDetector(
        long unusedReadThreshold = 0,
        long minWriteCountForUnused = 1000,
        bool checkIncludedColumns = true)
    {
        if (unusedReadThreshold < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(unusedReadThreshold), "Unused read threshold must be non-negative.");
        }

        if (minWriteCountForUnused < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minWriteCountForUnused), "Minimum write count must be non-negative.");
        }

        _unusedReadThreshold = unusedReadThreshold;
        _minWriteCountForUnused = minWriteCountForUnused;
        _checkIncludedColumns = checkIncludedColumns;
    }

    public IReadOnlyList<RedundancyFinding> Detect(IReadOnlyList<IndexCatalogEntry> indexes)
    {
        ArgumentNullException.ThrowIfNull(indexes);
        if (indexes.Count == 0)
        {
            return Array.Empty<RedundancyFinding>();
        }

        var findingsByIndex = new Dictionary<string, RedundancyFinding>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in indexes)
        {
            ValidateEntry(entry);
        }

        var groups = indexes.GroupBy(static i => i.TableName.Trim(), StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            var tableIndexes = group.ToList();
            DetectPairwiseRedundancy(tableIndexes, findingsByIndex);
            DetectUnusedIndexes(tableIndexes, findingsByIndex);
        }

        return findingsByIndex.Values
            .OrderByDescending(static f => f.ReclaimableBytes)
            .ThenByDescending(static f => f.WriteOverheadSaved)
            .ThenBy(static f => f.TableName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static f => f.RedundantIndexName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public RedundancySummary SummarizeSavings(IReadOnlyList<RedundancyFinding> findings)
    {
        ArgumentNullException.ThrowIfNull(findings);

        var duplicates = 0;
        var subsumed = 0;
        var unused = 0;
        long bytes = 0;
        long writes = 0;

        foreach (var finding in findings)
        {
            switch (finding.Type)
            {
                case RedundancyType.ExactDuplicate:
                    duplicates++;
                    break;
                case RedundancyType.PrefixSubsumed:
                case RedundancyType.CoveringSubsumed:
                    subsumed++;
                    break;
                case RedundancyType.UnusedHighWrite:
                    unused++;
                    break;
            }

            bytes += finding.ReclaimableBytes;
            writes += finding.WriteOverheadSaved;
        }

        return new RedundancySummary(findings.Count, duplicates, subsumed, unused, bytes, writes);
    }

    private void DetectPairwiseRedundancy(
        List<IndexCatalogEntry> tableIndexes,
        Dictionary<string, RedundancyFinding> findingsByIndex)
    {
        for (var i = 0; i < tableIndexes.Count; i++)
        {
            var candidate = tableIndexes[i];
            if (candidate.IsPrimaryKey)
            {
                continue;
            }

            for (var j = 0; j < tableIndexes.Count; j++)
            {
                if (i == j)
                {
                    continue;
                }

                var other = tableIndexes[j];
                var finding = ComparePair(candidate, other);
                if (finding is null)
                {
                    continue;
                }

                var key = $"{candidate.TableName}|{candidate.Name}";
                if (!findingsByIndex.TryGetValue(key, out var existing) ||
                    GetPriority(finding.Type) > GetPriority(existing.Type))
                {
                    findingsByIndex[key] = finding;
                }
            }
        }
    }

    private RedundancyFinding? ComparePair(IndexCatalogEntry candidate, IndexCatalogEntry other)
    {
        if (candidate.IsUnique && !other.IsUnique)
        {
            return null;
        }

        if (candidate.IsClustered && !other.IsClustered)
        {
            return null;
        }

        var candidateKeys = Normalize(candidate.KeyColumns);
        var otherKeys = Normalize(other.KeyColumns);

        if (candidateKeys.Count == 0 || candidateKeys.Count > otherKeys.Count)
        {
            return null;
        }

        if (!IsPrefix(candidateKeys, otherKeys))
        {
            return null;
        }

        var includedCovered = !_checkIncludedColumns || AreIncludedCovered(candidate, other, otherKeys);
        if (!includedCovered)
        {
            return null;
        }

        if (candidateKeys.Count == otherKeys.Count)
        {
            if (ShouldKeepCandidateOverOther(candidate, other))
            {
                return null;
            }

            var type = candidate.IncludedColumns.Count == other.IncludedColumns.Count
                ? RedundancyType.ExactDuplicate
                : RedundancyType.CoveringSubsumed;

            var explanation = type == RedundancyType.ExactDuplicate
                ? $"Index '{candidate.Name}' has the exact same key columns as '{other.Name}'."
                : $"Index '{candidate.Name}' is covered by wider index '{other.Name}'.";

            return new RedundancyFinding(
                candidate.Name,
                other.Name,
                candidate.TableName,
                type,
                candidate.SizeBytes,
                candidate.WriteCount,
                explanation);
        }

        return new RedundancyFinding(
            candidate.Name,
            other.Name,
            candidate.TableName,
            RedundancyType.PrefixSubsumed,
            candidate.SizeBytes,
            candidate.WriteCount,
            $"Key columns of '{candidate.Name}' form a leading prefix of '{other.Name}'.");
    }

    private void DetectUnusedIndexes(
        List<IndexCatalogEntry> tableIndexes,
        Dictionary<string, RedundancyFinding> findingsByIndex)
    {
        foreach (var entry in tableIndexes)
        {
            if (entry.IsPrimaryKey || entry.IsUnique || entry.IsClustered)
            {
                continue;
            }

            if (entry.ReadCount <= _unusedReadThreshold && entry.WriteCount >= _minWriteCountForUnused)
            {
                var key = $"{entry.TableName}|{entry.Name}";
                if (!findingsByIndex.ContainsKey(key))
                {
                    findingsByIndex[key] = new RedundancyFinding(
                        entry.Name,
                        null,
                        entry.TableName,
                        RedundancyType.UnusedHighWrite,
                        entry.SizeBytes,
                        entry.WriteCount,
                        $"Index '{entry.Name}' recorded {entry.ReadCount} read(s) vs {entry.WriteCount} write(s).");
                }
            }
        }
    }

    private static bool ShouldKeepCandidateOverOther(IndexCatalogEntry candidate, IndexCatalogEntry other)
    {
        if (other.IsPrimaryKey)
        {
            return false;
        }

        if (other.IsUnique && !candidate.IsUnique)
        {
            return false;
        }

        if (other.IsClustered && !candidate.IsClustered)
        {
            return false;
        }

        if (candidate.IncludedColumns.Count != other.IncludedColumns.Count)
        {
            return candidate.IncludedColumns.Count > other.IncludedColumns.Count;
        }

        if (candidate.ReadCount != other.ReadCount)
        {
            return candidate.ReadCount > other.ReadCount;
        }

        return string.Compare(candidate.Name, other.Name, StringComparison.OrdinalIgnoreCase) < 0;
    }

    private static bool IsPrefix(List<string> prefix, List<string> target)
    {
        for (var i = 0; i < prefix.Count; i++)
        {
            if (!string.Equals(prefix[i], target[i], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static bool AreIncludedCovered(
        IndexCatalogEntry candidate,
        IndexCatalogEntry other,
        List<string> otherKeys)
    {
        var provided = new HashSet<string>(otherKeys, StringComparer.OrdinalIgnoreCase);
        foreach (var col in Normalize(other.IncludedColumns))
        {
            provided.Add(col);
        }

        return Normalize(candidate.IncludedColumns).All(provided.Contains);
    }

    private static int GetPriority(RedundancyType type) => type switch
    {
        RedundancyType.ExactDuplicate => 4,
        RedundancyType.CoveringSubsumed => 3,
        RedundancyType.PrefixSubsumed => 2,
        RedundancyType.UnusedHighWrite => 1,
        _ => 0
    };

    private static void ValidateEntry(IndexCatalogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (string.IsNullOrWhiteSpace(entry.Name) || string.IsNullOrWhiteSpace(entry.TableName))
        {
            throw new ArgumentException("Index name and table name must not be empty.", nameof(entry));
        }

        if (entry.SizeBytes < 0 || entry.ReadCount < 0 || entry.WriteCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(entry), "Size, read count, and write count must be non-negative.");
        }
    }

    private static List<string> Normalize(IReadOnlyList<string> columns)
    {
        var result = new List<string>(columns.Count);
        foreach (var col in columns)
        {
            if (!string.IsNullOrWhiteSpace(col))
            {
                result.Add(col.Trim().ToLowerInvariant());
            }
        }

        return result;
    }
}
