using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Observability.SysViews;

public enum SysIndexType
{
    BTree = 0,
    Hash = 1,
    Gin = 2,
    Gist = 3,
    Brin = 4,
    Columnar = 5
}

public enum SysIndexSortField
{
    QualifiedName = 0,
    SizeBytes = 1,
    FragmentationPercent = 2,
    TotalReads = 3,
    IndexUpdates = 4
}

public sealed record SysIndexEntry(
    string SchemaName,
    string TableName,
    string IndexName,
    SysIndexType IndexType,
    IReadOnlyList<string> KeyColumns,
    IReadOnlyList<string> IncludedColumns,
    bool IsUnique,
    bool IsPrimaryKey,
    string? PartialPredicate,
    long SizeBytes,
    long LeafPages,
    int TreeHeight,
    long IndexSeeks,
    long IndexScans,
    long IndexUpdates,
    double FragmentationPercent)
{
    public string TableQualifiedName => $"{SchemaName}.{TableName}";

    public string QualifiedName => $"{SchemaName}.{TableName}.{IndexName}";

    public long TotalReads => IndexSeeks + IndexScans;

    public bool IsPartial => !string.IsNullOrWhiteSpace(PartialPredicate);
}

public sealed record SysIndexFilter(
    string? SchemaName = null,
    string? TableName = null,
    SysIndexType? IndexType = null,
    bool? IsUnique = null,
    bool? IsPrimaryKey = null,
    bool? UnusedOnly = null,
    double? MinFragmentationPercent = null,
    long? MinSizeBytes = null);

public sealed record SysRedundantIndexPair(
    string TableQualifiedName,
    string RedundantIndexName,
    string CoveringIndexName,
    string Reason);

public sealed record SysIndexHealthReport(
    int TotalIndexes,
    long TotalSizeBytes,
    int UnusedIndexCount,
    int FragmentedIndexCount,
    int RedundantPairCount,
    double WriteAmplificationRatio,
    IReadOnlyDictionary<SysIndexType, int> CountByType);

public sealed class SysIndexesViewProvider
{
    private readonly Dictionary<string, SysIndexEntry> _indexes = new(StringComparer.OrdinalIgnoreCase);

    public int Count => _indexes.Count;

    public void RegisterOrUpdate(SysIndexEntry entry)
    {
        ValidateEntry(entry);
        string key = BuildKey(entry.SchemaName, entry.TableName, entry.IndexName);
        _indexes[key] = entry with
        {
            KeyColumns = entry.KeyColumns.Select(c => c.Trim()).ToArray(),
            IncludedColumns = entry.IncludedColumns.Select(c => c.Trim()).ToArray()
        };
    }

    public bool Remove(string schemaName, string tableName, string indexName)
    {
        string key = BuildKey(schemaName, tableName, indexName);
        return _indexes.Remove(key);
    }

    public int RemoveTableIndexes(string schemaName, string tableName)
    {
        if (string.IsNullOrWhiteSpace(schemaName) || string.IsNullOrWhiteSpace(tableName))
        {
            throw new ArgumentException("Schema and table names cannot be null or whitespace.");
        }

        string tableKey = $"{schemaName.Trim()}.{tableName.Trim()}";
        List<string> keysToRemove = _indexes.Values
            .Where(i => string.Equals(i.TableQualifiedName, tableKey, StringComparison.OrdinalIgnoreCase))
            .Select(i => BuildKey(i.SchemaName, i.TableName, i.IndexName))
            .ToList();

        foreach (string key in keysToRemove)
        {
            _indexes.Remove(key);
        }

        return keysToRemove.Count;
    }

    public SysIndexEntry GetByName(string schemaName, string tableName, string indexName)
    {
        string key = BuildKey(schemaName, tableName, indexName);
        if (!_indexes.TryGetValue(key, out SysIndexEntry? entry))
        {
            throw new KeyNotFoundException($"Index '{key}' was not found in sys.indexes.");
        }

        return entry;
    }

    public SysIndexEntry RecordUsage(
        string schemaName,
        string tableName,
        string indexName,
        long seeksDelta,
        long scansDelta,
        long updatesDelta)
    {
        if (seeksDelta < 0 || scansDelta < 0 || updatesDelta < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(seeksDelta), "Usage deltas cannot be negative.");
        }

        SysIndexEntry current = GetByName(schemaName, tableName, indexName);
        SysIndexEntry updated = current with
        {
            IndexSeeks = current.IndexSeeks + seeksDelta,
            IndexScans = current.IndexScans + scansDelta,
            IndexUpdates = current.IndexUpdates + updatesDelta
        };

        _indexes[BuildKey(schemaName, tableName, indexName)] = updated;
        return updated;
    }

    public SysIndexEntry UpdateFragmentation(
        string schemaName,
        string tableName,
        string indexName,
        double fragmentationPercent,
        long sizeBytes,
        long leafPages)
    {
        if (double.IsNaN(fragmentationPercent) || double.IsInfinity(fragmentationPercent) || fragmentationPercent < 0.0 || fragmentationPercent > 100.0)
        {
            throw new ArgumentOutOfRangeException(nameof(fragmentationPercent), "Fragmentation percent must be within [0.0, 100.0].");
        }

        if (sizeBytes < 0 || leafPages < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sizeBytes), "Size bytes and leaf pages cannot be negative.");
        }

        SysIndexEntry current = GetByName(schemaName, tableName, indexName);
        SysIndexEntry updated = current with
        {
            FragmentationPercent = fragmentationPercent,
            SizeBytes = sizeBytes,
            LeafPages = leafPages
        };

        _indexes[BuildKey(schemaName, tableName, indexName)] = updated;
        return updated;
    }

    public IReadOnlyList<SysIndexEntry> Query(
        SysIndexFilter? filter = null,
        SysIndexSortField sortBy = SysIndexSortField.QualifiedName,
        bool descending = false,
        int? limit = null)
    {
        if (limit.HasValue && limit.Value < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "Limit cannot be negative.");
        }

        IEnumerable<SysIndexEntry> result = ApplyFilter(_indexes.Values, filter);
        result = ApplySort(result, sortBy, descending);

        if (limit.HasValue)
        {
            result = result.Take(limit.Value);
        }

        return result.ToArray();
    }

    public IReadOnlyList<SysIndexEntry> FindUnusedIndexes(long minUpdatesThreshold = 1)
    {
        if (minUpdatesThreshold < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minUpdatesThreshold), "Minimum updates threshold cannot be negative.");
        }

        return _indexes.Values
            .Where(i => !i.IsPrimaryKey && i.TotalReads == 0 && i.IndexUpdates >= minUpdatesThreshold)
            .OrderByDescending(i => i.SizeBytes)
            .ThenByDescending(i => i.IndexUpdates)
            .ThenBy(i => i.QualifiedName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public IReadOnlyList<SysIndexEntry> FindFragmentedIndexes(double minFragmentationPercent = 30.0, long minSizeBytes = 0)
    {
        if (double.IsNaN(minFragmentationPercent) || double.IsInfinity(minFragmentationPercent) || minFragmentationPercent < 0.0 || minFragmentationPercent > 100.0)
        {
            throw new ArgumentOutOfRangeException(nameof(minFragmentationPercent), "Fragmentation percent must be within [0.0, 100.0].");
        }

        if (minSizeBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minSizeBytes), "Minimum size bytes cannot be negative.");
        }

        return _indexes.Values
            .Where(i => i.FragmentationPercent >= minFragmentationPercent && i.SizeBytes >= minSizeBytes)
            .OrderByDescending(i => i.FragmentationPercent)
            .ThenByDescending(i => i.SizeBytes)
            .ToArray();
    }

    public IReadOnlyList<SysRedundantIndexPair> FindRedundantIndexes(string? schemaName = null, string? tableName = null)
    {
        IEnumerable<SysIndexEntry> scoped = _indexes.Values;
        if (!string.IsNullOrWhiteSpace(schemaName))
        {
            string schema = schemaName.Trim();
            scoped = scoped.Where(i => string.Equals(i.SchemaName, schema, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(tableName))
        {
            string table = tableName.Trim();
            scoped = scoped.Where(i => string.Equals(i.TableName, table, StringComparison.OrdinalIgnoreCase));
        }

        List<SysRedundantIndexPair> pairs = new();
        foreach (IGrouping<string, SysIndexEntry> group in scoped.GroupBy(i => i.TableQualifiedName, StringComparer.OrdinalIgnoreCase))
        {
            List<SysIndexEntry> tableIndexes = group.OrderBy(i => i.IndexName, StringComparer.OrdinalIgnoreCase).ToList();
            for (int i = 0; i < tableIndexes.Count; i++)
            {
                SysIndexEntry candidate = tableIndexes[i];
                if (candidate.IsPrimaryKey || candidate.IsUnique)
                {
                    continue;
                }

                for (int j = 0; j < tableIndexes.Count; j++)
                {
                    if (i == j)
                    {
                        continue;
                    }

                    SysIndexEntry other = tableIndexes[j];
                    if (candidate.IndexType != other.IndexType || !string.Equals(candidate.PartialPredicate, other.PartialPredicate, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (IsKeyPrefix(candidate.KeyColumns, other.KeyColumns) &&
                        candidate.IncludedColumns.All(inc => other.KeyColumns.Contains(inc, StringComparer.OrdinalIgnoreCase) ||
                                                             other.IncludedColumns.Contains(inc, StringComparer.OrdinalIgnoreCase)))
                    {
                        bool exactDuplicate = candidate.KeyColumns.Count == other.KeyColumns.Count;
                        string reason = exactDuplicate
                            ? "Duplicate key columns covered by another index."
                            : "Leftmost key prefix covered by a wider index.";
                        pairs.Add(new SysRedundantIndexPair(group.Key, candidate.IndexName, other.IndexName, reason));
                        break;
                    }
                }
            }
        }

        return pairs;
    }

    public SysIndexHealthReport BuildHealthReport(string? schemaName = null)
    {
        IEnumerable<SysIndexEntry> scoped = _indexes.Values;
        if (!string.IsNullOrWhiteSpace(schemaName))
        {
            string schema = schemaName.Trim();
            scoped = scoped.Where(i => string.Equals(i.SchemaName, schema, StringComparison.OrdinalIgnoreCase));
        }

        List<SysIndexEntry> list = scoped.ToList();
        if (list.Count == 0)
        {
            return new SysIndexHealthReport(0, 0, 0, 0, 0, 0.0, new Dictionary<SysIndexType, int>());
        }

        long totalSize = 0;
        long totalReads = 0;
        long totalUpdates = 0;
        int unused = 0;
        int fragmented = 0;
        Dictionary<SysIndexType, int> byType = new();

        foreach (SysIndexEntry index in list)
        {
            totalSize += index.SizeBytes;
            totalReads += index.TotalReads;
            totalUpdates += index.IndexUpdates;
            if (!index.IsPrimaryKey && index.TotalReads == 0 && index.IndexUpdates > 0)
            {
                unused++;
            }

            if (index.FragmentationPercent >= 30.0)
            {
                fragmented++;
            }

            byType[index.IndexType] = byType.TryGetValue(index.IndexType, out int count) ? count + 1 : 1;
        }

        int redundantCount = FindRedundantIndexes(schemaName).Count;
        double writeAmp = totalReads == 0 ? totalUpdates : (double)totalUpdates / totalReads;

        return new SysIndexHealthReport(list.Count, totalSize, unused, fragmented, redundantCount, writeAmp, byType);
    }

    public IReadOnlyList<IReadOnlyDictionary<string, object?>> ExportRows(SysIndexFilter? filter = null)
    {
        IReadOnlyList<SysIndexEntry> entries = Query(filter);
        List<IReadOnlyDictionary<string, object?>> rows = new(entries.Count);

        foreach (SysIndexEntry entry in entries)
        {
            rows.Add(new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["schema_name"] = entry.SchemaName,
                ["table_name"] = entry.TableName,
                ["index_name"] = entry.IndexName,
                ["index_type"] = entry.IndexType.ToString(),
                ["key_columns"] = string.Join(", ", entry.KeyColumns),
                ["included_columns"] = string.Join(", ", entry.IncludedColumns),
                ["is_unique"] = entry.IsUnique,
                ["is_primary_key"] = entry.IsPrimaryKey,
                ["is_partial"] = entry.IsPartial,
                ["size_bytes"] = entry.SizeBytes,
                ["leaf_pages"] = entry.LeafPages,
                ["tree_height"] = entry.TreeHeight,
                ["index_seeks"] = entry.IndexSeeks,
                ["index_scans"] = entry.IndexScans,
                ["index_updates"] = entry.IndexUpdates,
                ["fragmentation_percent"] = Math.Round(entry.FragmentationPercent, 2)
            });
        }

        return rows;
    }

    private static bool IsKeyPrefix(IReadOnlyList<string> candidate, IReadOnlyList<string> other)
    {
        if (candidate.Count > other.Count)
        {
            return false;
        }

        for (int i = 0; i < candidate.Count; i++)
        {
            if (!string.Equals(candidate[i], other[i], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static IEnumerable<SysIndexEntry> ApplyFilter(IEnumerable<SysIndexEntry> source, SysIndexFilter? filter)
    {
        if (filter is null)
        {
            return source;
        }

        IEnumerable<SysIndexEntry> result = source;
        if (!string.IsNullOrWhiteSpace(filter.SchemaName))
        {
            string schema = filter.SchemaName.Trim();
            result = result.Where(i => string.Equals(i.SchemaName, schema, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(filter.TableName))
        {
            string table = filter.TableName.Trim();
            result = result.Where(i => string.Equals(i.TableName, table, StringComparison.OrdinalIgnoreCase));
        }

        if (filter.IndexType.HasValue)
        {
            result = result.Where(i => i.IndexType == filter.IndexType.Value);
        }

        if (filter.IsUnique.HasValue)
        {
            result = result.Where(i => i.IsUnique == filter.IsUnique.Value);
        }

        if (filter.IsPrimaryKey.HasValue)
        {
            result = result.Where(i => i.IsPrimaryKey == filter.IsPrimaryKey.Value);
        }

        if (filter.UnusedOnly == true)
        {
            result = result.Where(i => !i.IsPrimaryKey && i.TotalReads == 0);
        }

        if (filter.MinFragmentationPercent.HasValue)
        {
            result = result.Where(i => i.FragmentationPercent >= filter.MinFragmentationPercent.Value);
        }

        if (filter.MinSizeBytes.HasValue)
        {
            result = result.Where(i => i.SizeBytes >= filter.MinSizeBytes.Value);
        }

        return result;
    }

    private static IEnumerable<SysIndexEntry> ApplySort(
        IEnumerable<SysIndexEntry> source,
        SysIndexSortField sortBy,
        bool descending)
    {
        return sortBy switch
        {
            SysIndexSortField.SizeBytes => descending
                ? source.OrderByDescending(i => i.SizeBytes).ThenBy(i => i.QualifiedName, StringComparer.OrdinalIgnoreCase)
                : source.OrderBy(i => i.SizeBytes).ThenBy(i => i.QualifiedName, StringComparer.OrdinalIgnoreCase),
            SysIndexSortField.FragmentationPercent => descending
                ? source.OrderByDescending(i => i.FragmentationPercent).ThenBy(i => i.QualifiedName, StringComparer.OrdinalIgnoreCase)
                : source.OrderBy(i => i.FragmentationPercent).ThenBy(i => i.QualifiedName, StringComparer.OrdinalIgnoreCase),
            SysIndexSortField.TotalReads => descending
                ? source.OrderByDescending(i => i.TotalReads).ThenBy(i => i.QualifiedName, StringComparer.OrdinalIgnoreCase)
                : source.OrderBy(i => i.TotalReads).ThenBy(i => i.QualifiedName, StringComparer.OrdinalIgnoreCase),
            SysIndexSortField.IndexUpdates => descending
                ? source.OrderByDescending(i => i.IndexUpdates).ThenBy(i => i.QualifiedName, StringComparer.OrdinalIgnoreCase)
                : source.OrderBy(i => i.IndexUpdates).ThenBy(i => i.QualifiedName, StringComparer.OrdinalIgnoreCase),
            _ => descending
                ? source.OrderByDescending(i => i.QualifiedName, StringComparer.OrdinalIgnoreCase)
                : source.OrderBy(i => i.QualifiedName, StringComparer.OrdinalIgnoreCase)
        };
    }

    private static void ValidateEntry(SysIndexEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        _ = BuildKey(entry.SchemaName, entry.TableName, entry.IndexName);

        if (entry.KeyColumns is null || entry.KeyColumns.Count == 0 || entry.KeyColumns.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException("Index must define at least one non-empty key column.", nameof(entry));
        }

        if (entry.IncludedColumns is null || entry.IncludedColumns.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException("Included columns cannot be null or contain empty entries.", nameof(entry));
        }

        if (entry.SizeBytes < 0 || entry.LeafPages < 0 || entry.TreeHeight < 0 ||
            entry.IndexSeeks < 0 || entry.IndexScans < 0 || entry.IndexUpdates < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(entry), "Sizes, page counts, height, and usage counters cannot be negative.");
        }

        if (double.IsNaN(entry.FragmentationPercent) || double.IsInfinity(entry.FragmentationPercent) ||
            entry.FragmentationPercent < 0.0 || entry.FragmentationPercent > 100.0)
        {
            throw new ArgumentOutOfRangeException(nameof(entry), "Fragmentation percent must be within [0.0, 100.0].");
        }
    }

    private static string BuildKey(string schemaName, string tableName, string indexName)
    {
        if (string.IsNullOrWhiteSpace(schemaName))
        {
            throw new ArgumentException("Schema name cannot be null or whitespace.", nameof(schemaName));
        }

        if (string.IsNullOrWhiteSpace(tableName))
        {
            throw new ArgumentException("Table name cannot be null or whitespace.", nameof(tableName));
        }

        if (string.IsNullOrWhiteSpace(indexName))
        {
            throw new ArgumentException("Index name cannot be null or whitespace.", nameof(indexName));
        }

        return $"{schemaName.Trim()}.{tableName.Trim()}.{indexName.Trim()}";
    }
}
