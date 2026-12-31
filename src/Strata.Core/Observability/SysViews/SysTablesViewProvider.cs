using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Observability.SysViews;

public enum SysTableKind
{
    BaseTable = 0,
    View = 1,
    MaterializedView = 2,
    ExternalTable = 3,
    TemporaryTable = 4
}

public enum SysTableSortField
{
    QualifiedName = 0,
    RowCount = 1,
    TotalSizeBytes = 2,
    DeadTupleCount = 3,
    BloatRatio = 4,
    ColumnCount = 5
}

public sealed record SysTableEntry(
    string SchemaName,
    string TableName,
    SysTableKind Kind,
    string Owner,
    int ColumnCount,
    long RowCount,
    long DataSizeBytes,
    long IndexSizeBytes,
    long DeadTupleCount,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset LastAnalyzedAtUtc,
    bool IsSystemObject = false)
{
    public string QualifiedName => $"{SchemaName}.{TableName}";

    public long TotalSizeBytes => DataSizeBytes + IndexSizeBytes;

    public double BloatRatio
    {
        get
        {
            long totalTuples = RowCount + DeadTupleCount;
            return totalTuples <= 0 ? 0.0 : (double)DeadTupleCount / totalTuples;
        }
    }
}

public sealed record SysTableFilter(
    string? SchemaName = null,
    string? NameContains = null,
    SysTableKind? Kind = null,
    string? Owner = null,
    long? MinRowCount = null,
    long? MinTotalSizeBytes = null,
    bool IncludeSystemObjects = true);

public sealed record SysTableSummary(
    int TableCount,
    long TotalRows,
    long TotalDataSizeBytes,
    long TotalIndexSizeBytes,
    long TotalDeadTuples,
    double AverageBloatRatio,
    string? LargestTableQualifiedName,
    long LargestTableSizeBytes,
    IReadOnlyDictionary<SysTableKind, int> CountByKind);

public sealed class SysTablesViewProvider
{
    private readonly Dictionary<string, SysTableEntry> _tables = new(StringComparer.OrdinalIgnoreCase);

    public int Count => _tables.Count;

    public void RegisterOrUpdate(SysTableEntry entry)
    {
        ValidateEntry(entry);
        string key = BuildKey(entry.SchemaName, entry.TableName);
        _tables[key] = entry;
    }

    public bool Remove(string schemaName, string tableName)
    {
        string key = BuildKey(schemaName, tableName);
        return _tables.Remove(key);
    }

    public SysTableEntry GetByName(string schemaName, string tableName)
    {
        string key = BuildKey(schemaName, tableName);
        if (!_tables.TryGetValue(key, out SysTableEntry? entry))
        {
            throw new KeyNotFoundException($"Table '{key}' was not found in sys.tables.");
        }

        return entry;
    }

    public bool TryGetByName(string schemaName, string tableName, out SysTableEntry? entry)
    {
        string key = BuildKey(schemaName, tableName);
        return _tables.TryGetValue(key, out entry);
    }

    public IReadOnlyList<string> GetSchemaNames()
    {
        return _tables.Values
            .Select(t => t.SchemaName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public double ComputeBloatRatio(string schemaName, string tableName)
    {
        SysTableEntry entry = GetByName(schemaName, tableName);
        return entry.BloatRatio;
    }

    public IReadOnlyList<SysTableEntry> GetBloatCandidates(double minBloatRatio, long minDeadTuples = 1)
    {
        if (double.IsNaN(minBloatRatio) || double.IsInfinity(minBloatRatio) || minBloatRatio < 0.0 || minBloatRatio > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(minBloatRatio), "Minimum bloat ratio must be between 0.0 and 1.0.");
        }

        if (minDeadTuples < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minDeadTuples), "Minimum dead tuples cannot be negative.");
        }

        return _tables.Values
            .Where(t => t.Kind == SysTableKind.BaseTable || t.Kind == SysTableKind.MaterializedView)
            .Where(t => t.DeadTupleCount >= minDeadTuples && t.BloatRatio >= minBloatRatio)
            .OrderByDescending(t => t.BloatRatio)
            .ThenByDescending(t => t.DeadTupleCount)
            .ThenBy(t => t.QualifiedName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public IReadOnlyList<SysTableEntry> Query(
        SysTableFilter? filter = null,
        SysTableSortField sortBy = SysTableSortField.QualifiedName,
        bool descending = false,
        int? limit = null)
    {
        if (limit.HasValue && limit.Value < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "Limit cannot be negative.");
        }

        IEnumerable<SysTableEntry> query = ApplyFilter(_tables.Values, filter);
        query = ApplySort(query, sortBy, descending);

        if (limit.HasValue)
        {
            query = query.Take(limit.Value);
        }

        return query.ToArray();
    }

    public SysTableSummary BuildSummary(string? schemaFilter = null)
    {
        IEnumerable<SysTableEntry> source = _tables.Values;
        if (!string.IsNullOrWhiteSpace(schemaFilter))
        {
            string trimmedSchema = schemaFilter.Trim();
            source = source.Where(t => string.Equals(t.SchemaName, trimmedSchema, StringComparison.OrdinalIgnoreCase));
        }

        List<SysTableEntry> list = source.ToList();
        if (list.Count == 0)
        {
            return new SysTableSummary(
                0,
                0,
                0,
                0,
                0,
                0.0,
                null,
                0,
                new Dictionary<SysTableKind, int>());
        }

        long totalRows = 0;
        long totalData = 0;
        long totalIndex = 0;
        long totalDead = 0;
        double bloatSum = 0.0;
        SysTableEntry largest = list[0];
        Dictionary<SysTableKind, int> byKind = new();

        foreach (SysTableEntry table in list)
        {
            totalRows += table.RowCount;
            totalData += table.DataSizeBytes;
            totalIndex += table.IndexSizeBytes;
            totalDead += table.DeadTupleCount;
            bloatSum += table.BloatRatio;

            if (table.TotalSizeBytes > largest.TotalSizeBytes)
            {
                largest = table;
            }

            byKind[table.Kind] = byKind.TryGetValue(table.Kind, out int current) ? current + 1 : 1;
        }

        return new SysTableSummary(
            list.Count,
            totalRows,
            totalData,
            totalIndex,
            totalDead,
            bloatSum / list.Count,
            largest.QualifiedName,
            largest.TotalSizeBytes,
            byKind);
    }

    public IReadOnlyList<IReadOnlyDictionary<string, object?>> ExportRows(SysTableFilter? filter = null)
    {
        IReadOnlyList<SysTableEntry> entries = Query(filter);
        List<IReadOnlyDictionary<string, object?>> rows = new(entries.Count);

        foreach (SysTableEntry entry in entries)
        {
            rows.Add(new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["schema_name"] = entry.SchemaName,
                ["table_name"] = entry.TableName,
                ["qualified_name"] = entry.QualifiedName,
                ["table_kind"] = entry.Kind.ToString(),
                ["owner"] = entry.Owner,
                ["column_count"] = entry.ColumnCount,
                ["row_count"] = entry.RowCount,
                ["data_size_bytes"] = entry.DataSizeBytes,
                ["index_size_bytes"] = entry.IndexSizeBytes,
                ["total_size_bytes"] = entry.TotalSizeBytes,
                ["dead_tuple_count"] = entry.DeadTupleCount,
                ["bloat_ratio"] = Math.Round(entry.BloatRatio, 4),
                ["is_system_object"] = entry.IsSystemObject,
                ["created_at_utc"] = entry.CreatedAtUtc,
                ["last_analyzed_at_utc"] = entry.LastAnalyzedAtUtc
            });
        }

        return rows;
    }

    private static IEnumerable<SysTableEntry> ApplyFilter(IEnumerable<SysTableEntry> source, SysTableFilter? filter)
    {
        if (filter is null)
        {
            return source;
        }

        IEnumerable<SysTableEntry> result = source;
        if (!filter.IncludeSystemObjects)
        {
            result = result.Where(t => !t.IsSystemObject);
        }

        if (!string.IsNullOrWhiteSpace(filter.SchemaName))
        {
            string schema = filter.SchemaName.Trim();
            result = result.Where(t => string.Equals(t.SchemaName, schema, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(filter.NameContains))
        {
            string pattern = filter.NameContains.Trim();
            result = result.Where(t => t.TableName.Contains(pattern, StringComparison.OrdinalIgnoreCase));
        }

        if (filter.Kind.HasValue)
        {
            result = result.Where(t => t.Kind == filter.Kind.Value);
        }

        if (!string.IsNullOrWhiteSpace(filter.Owner))
        {
            string owner = filter.Owner.Trim();
            result = result.Where(t => string.Equals(t.Owner, owner, StringComparison.OrdinalIgnoreCase));
        }

        if (filter.MinRowCount.HasValue)
        {
            result = result.Where(t => t.RowCount >= filter.MinRowCount.Value);
        }

        if (filter.MinTotalSizeBytes.HasValue)
        {
            result = result.Where(t => t.TotalSizeBytes >= filter.MinTotalSizeBytes.Value);
        }

        return result;
    }

    private static IEnumerable<SysTableEntry> ApplySort(
        IEnumerable<SysTableEntry> source,
        SysTableSortField sortBy,
        bool descending)
    {
        return sortBy switch
        {
            SysTableSortField.RowCount => descending
                ? source.OrderByDescending(t => t.RowCount).ThenBy(t => t.QualifiedName, StringComparer.OrdinalIgnoreCase)
                : source.OrderBy(t => t.RowCount).ThenBy(t => t.QualifiedName, StringComparer.OrdinalIgnoreCase),
            SysTableSortField.TotalSizeBytes => descending
                ? source.OrderByDescending(t => t.TotalSizeBytes).ThenBy(t => t.QualifiedName, StringComparer.OrdinalIgnoreCase)
                : source.OrderBy(t => t.TotalSizeBytes).ThenBy(t => t.QualifiedName, StringComparer.OrdinalIgnoreCase),
            SysTableSortField.DeadTupleCount => descending
                ? source.OrderByDescending(t => t.DeadTupleCount).ThenBy(t => t.QualifiedName, StringComparer.OrdinalIgnoreCase)
                : source.OrderBy(t => t.DeadTupleCount).ThenBy(t => t.QualifiedName, StringComparer.OrdinalIgnoreCase),
            SysTableSortField.BloatRatio => descending
                ? source.OrderByDescending(t => t.BloatRatio).ThenBy(t => t.QualifiedName, StringComparer.OrdinalIgnoreCase)
                : source.OrderBy(t => t.BloatRatio).ThenBy(t => t.QualifiedName, StringComparer.OrdinalIgnoreCase),
            SysTableSortField.ColumnCount => descending
                ? source.OrderByDescending(t => t.ColumnCount).ThenBy(t => t.QualifiedName, StringComparer.OrdinalIgnoreCase)
                : source.OrderBy(t => t.ColumnCount).ThenBy(t => t.QualifiedName, StringComparer.OrdinalIgnoreCase),
            _ => descending
                ? source.OrderByDescending(t => t.QualifiedName, StringComparer.OrdinalIgnoreCase)
                : source.OrderBy(t => t.QualifiedName, StringComparer.OrdinalIgnoreCase)
        };
    }

    private static void ValidateEntry(SysTableEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        _ = BuildKey(entry.SchemaName, entry.TableName);

        if (string.IsNullOrWhiteSpace(entry.Owner))
        {
            throw new ArgumentException("Table owner cannot be null or whitespace.", nameof(entry));
        }

        if (entry.ColumnCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(entry), "Column count cannot be negative.");
        }

        if (entry.RowCount < 0 || entry.DataSizeBytes < 0 || entry.IndexSizeBytes < 0 || entry.DeadTupleCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(entry), "Row count, sizes, and dead tuple count cannot be negative.");
        }
    }

    private static string BuildKey(string schemaName, string tableName)
    {
        if (string.IsNullOrWhiteSpace(schemaName))
        {
            throw new ArgumentException("Schema name cannot be null or whitespace.", nameof(schemaName));
        }

        if (string.IsNullOrWhiteSpace(tableName))
        {
            throw new ArgumentException("Table name cannot be null or whitespace.", nameof(tableName));
        }

        return $"{schemaName.Trim()}.{tableName.Trim()}";
    }
}
