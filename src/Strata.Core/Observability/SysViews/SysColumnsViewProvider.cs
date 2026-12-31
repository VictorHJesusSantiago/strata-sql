using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Observability.SysViews;

public enum SysColumnSortField
{
    OrdinalPosition = 0,
    ColumnName = 1,
    DataType = 2,
    NullFraction = 3,
    DistinctCount = 4,
    MaxLength = 5
}

public sealed record SysColumnEntry(
    string SchemaName,
    string TableName,
    string ColumnName,
    int OrdinalPosition,
    string DataType,
    bool IsNullable,
    bool IsPrimaryKey = false,
    bool IsIdentity = false,
    bool IsComputed = false,
    bool IsIndexed = false,
    int? MaxLength = null,
    int? NumericPrecision = null,
    int? NumericScale = null,
    string? DefaultExpression = null,
    long? DistinctCount = null,
    double NullFraction = 0.0)
{
    public string TableQualifiedName => $"{SchemaName}.{TableName}";

    public string FullQualifiedName => $"{SchemaName}.{TableName}.{ColumnName}";
}

public sealed record SysColumnFilter(
    string? SchemaName = null,
    string? TableName = null,
    string? ColumnNameContains = null,
    string? DataType = null,
    bool? IsNullable = null,
    bool? IsPrimaryKey = null,
    bool? IsComputed = null,
    bool? IsIndexed = null,
    int? MinMaxLength = null);

public sealed record SysColumnTableProfile(
    string TableQualifiedName,
    int TotalColumns,
    int NullableColumns,
    int PrimaryKeyColumns,
    int IdentityColumns,
    int ComputedColumns,
    int IndexedColumns,
    long EstimatedFixedWidthBytes,
    double MaxNullFraction);

public sealed record SysOrdinalValidationResult(
    string TableQualifiedName,
    bool IsContiguous,
    IReadOnlyList<int> MissingOrdinals,
    IReadOnlyList<int> DuplicateOrdinals);

public sealed class SysColumnsViewProvider
{
    private readonly Dictionary<string, Dictionary<string, SysColumnEntry>> _columnsByTable =
        new(StringComparer.OrdinalIgnoreCase);

    public int TableCount => _columnsByTable.Count;

    public int TotalColumnCount => _columnsByTable.Values.Sum(map => map.Count);

    public void RegisterOrUpdateColumn(SysColumnEntry entry)
    {
        ValidateEntry(entry);
        string tableKey = BuildTableKey(entry.SchemaName, entry.TableName);

        if (!_columnsByTable.TryGetValue(tableKey, out Dictionary<string, SysColumnEntry>? tableColumns))
        {
            tableColumns = new Dictionary<string, SysColumnEntry>(StringComparer.OrdinalIgnoreCase);
            _columnsByTable[tableKey] = tableColumns;
        }

        tableColumns[entry.ColumnName.Trim()] = entry;
    }

    public void RegisterTableColumns(string schemaName, string tableName, IEnumerable<SysColumnEntry> columns)
    {
        ArgumentNullException.ThrowIfNull(columns);
        string tableKey = BuildTableKey(schemaName, tableName);

        Dictionary<string, SysColumnEntry> staged = new(StringComparer.OrdinalIgnoreCase);
        HashSet<int> ordinals = new();

        foreach (SysColumnEntry col in columns)
        {
            ValidateEntry(col);
            string colTableKey = BuildTableKey(col.SchemaName, col.TableName);
            if (!string.Equals(colTableKey, tableKey, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"Column '{col.FullQualifiedName}' does not belong to table '{tableKey}'.", nameof(columns));
            }

            if (!ordinals.Add(col.OrdinalPosition))
            {
                throw new InvalidOperationException($"Duplicate ordinal position {col.OrdinalPosition} detected in table '{tableKey}'.");
            }

            string colName = col.ColumnName.Trim();
            if (!staged.TryAdd(colName, col))
            {
                throw new InvalidOperationException($"Duplicate column '{colName}' detected in table '{tableKey}'.");
            }
        }

        _columnsByTable[tableKey] = staged;
    }

    public bool RemoveColumn(string schemaName, string tableName, string columnName)
    {
        string tableKey = BuildTableKey(schemaName, tableName);
        if (string.IsNullOrWhiteSpace(columnName))
        {
            throw new ArgumentException("Column name cannot be null or whitespace.", nameof(columnName));
        }

        if (!_columnsByTable.TryGetValue(tableKey, out Dictionary<string, SysColumnEntry>? tableColumns))
        {
            return false;
        }

        bool removed = tableColumns.Remove(columnName.Trim());
        if (tableColumns.Count == 0)
        {
            _columnsByTable.Remove(tableKey);
        }

        return removed;
    }

    public bool RemoveTableColumns(string schemaName, string tableName)
    {
        string tableKey = BuildTableKey(schemaName, tableName);
        return _columnsByTable.Remove(tableKey);
    }

    public IReadOnlyList<SysColumnEntry> GetColumnsForTable(string schemaName, string tableName)
    {
        string tableKey = BuildTableKey(schemaName, tableName);
        if (!_columnsByTable.TryGetValue(tableKey, out Dictionary<string, SysColumnEntry>? tableColumns))
        {
            return Array.Empty<SysColumnEntry>();
        }

        return tableColumns.Values
            .OrderBy(c => c.OrdinalPosition)
            .ThenBy(c => c.ColumnName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public IReadOnlyList<SysColumnEntry> FindByColumnName(string columnName)
    {
        if (string.IsNullOrWhiteSpace(columnName))
        {
            throw new ArgumentException("Column name cannot be null or whitespace.", nameof(columnName));
        }

        string target = columnName.Trim();
        List<SysColumnEntry> matches = new();

        foreach (Dictionary<string, SysColumnEntry> tableMap in _columnsByTable.Values)
        {
            if (tableMap.TryGetValue(target, out SysColumnEntry? col))
            {
                matches.Add(col);
            }
        }

        return matches
            .OrderBy(c => c.TableQualifiedName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.OrdinalPosition)
            .ToArray();
    }

    public IReadOnlyList<SysColumnEntry> Query(
        SysColumnFilter? filter = null,
        SysColumnSortField sortBy = SysColumnSortField.OrdinalPosition,
        bool descending = false,
        int? limit = null)
    {
        if (limit.HasValue && limit.Value < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "Limit cannot be negative.");
        }

        IEnumerable<SysColumnEntry> source = _columnsByTable.Values.SelectMany(map => map.Values);
        source = ApplyFilter(source, filter);
        source = ApplySort(source, sortBy, descending);

        if (limit.HasValue)
        {
            source = source.Take(limit.Value);
        }

        return source.ToArray();
    }

    public SysColumnTableProfile BuildTableProfile(string schemaName, string tableName)
    {
        string tableKey = BuildTableKey(schemaName, tableName);
        IReadOnlyList<SysColumnEntry> columns = GetColumnsForTable(schemaName, tableName);
        if (columns.Count == 0)
        {
            throw new KeyNotFoundException($"No columns registered for table '{tableKey}'.");
        }

        int nullable = 0;
        int pk = 0;
        int identity = 0;
        int computed = 0;
        int indexed = 0;
        long estimatedWidth = 0;
        double maxNullFraction = 0.0;

        foreach (SysColumnEntry col in columns)
        {
            if (col.IsNullable)
            {
                nullable++;
            }
            if (col.IsPrimaryKey)
            {
                pk++;
            }
            if (col.IsIdentity)
            {
                identity++;
            }
            if (col.IsComputed)
            {
                computed++;
            }
            if (col.IsIndexed)
            {
                indexed++;
            }
            if (col.NullFraction > maxNullFraction)
            {
                maxNullFraction = col.NullFraction;
            }

            estimatedWidth += EstimateColumnWidthBytes(col);
        }

        return new SysColumnTableProfile(
            tableKey,
            columns.Count,
            nullable,
            pk,
            identity,
            computed,
            indexed,
            estimatedWidth,
            maxNullFraction);
    }

    public SysOrdinalValidationResult ValidateOrdinalContiguity(string schemaName, string tableName)
    {
        string tableKey = BuildTableKey(schemaName, tableName);
        IReadOnlyList<SysColumnEntry> columns = GetColumnsForTable(schemaName, tableName);

        if (columns.Count == 0)
        {
            return new SysOrdinalValidationResult(tableKey, true, Array.Empty<int>(), Array.Empty<int>());
        }

        Dictionary<int, int> counts = new();
        int maxOrdinal = 0;

        foreach (SysColumnEntry col in columns)
        {
            counts[col.OrdinalPosition] = counts.TryGetValue(col.OrdinalPosition, out int c) ? c + 1 : 1;
            if (col.OrdinalPosition > maxOrdinal)
            {
                maxOrdinal = col.OrdinalPosition;
            }
        }

        List<int> duplicates = counts
            .Where(kv => kv.Value > 1)
            .Select(kv => kv.Key)
            .OrderBy(v => v)
            .ToList();

        List<int> missing = new();
        for (int ordinal = 1; ordinal <= maxOrdinal; ordinal++)
        {
            if (!counts.ContainsKey(ordinal))
            {
                missing.Add(ordinal);
            }
        }

        bool contiguous = duplicates.Count == 0 && missing.Count == 0;
        return new SysOrdinalValidationResult(tableKey, contiguous, missing, duplicates);
    }

    public IReadOnlyList<IReadOnlyDictionary<string, object?>> ExportRows(SysColumnFilter? filter = null)
    {
        IReadOnlyList<SysColumnEntry> entries = Query(filter);
        List<IReadOnlyDictionary<string, object?>> rows = new(entries.Count);

        foreach (SysColumnEntry col in entries)
        {
            rows.Add(new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["schema_name"] = col.SchemaName,
                ["table_name"] = col.TableName,
                ["column_name"] = col.ColumnName,
                ["ordinal_position"] = col.OrdinalPosition,
                ["data_type"] = col.DataType,
                ["is_nullable"] = col.IsNullable,
                ["is_primary_key"] = col.IsPrimaryKey,
                ["is_identity"] = col.IsIdentity,
                ["is_computed"] = col.IsComputed,
                ["is_indexed"] = col.IsIndexed,
                ["max_length"] = col.MaxLength,
                ["numeric_precision"] = col.NumericPrecision,
                ["numeric_scale"] = col.NumericScale,
                ["default_expression"] = col.DefaultExpression,
                ["distinct_count"] = col.DistinctCount,
                ["null_fraction"] = Math.Round(col.NullFraction, 4)
            });
        }

        return rows;
    }

    private static IEnumerable<SysColumnEntry> ApplyFilter(IEnumerable<SysColumnEntry> source, SysColumnFilter? filter)
    {
        if (filter is null)
        {
            return source;
        }

        IEnumerable<SysColumnEntry> result = source;
        if (!string.IsNullOrWhiteSpace(filter.SchemaName))
        {
            string schema = filter.SchemaName.Trim();
            result = result.Where(c => string.Equals(c.SchemaName, schema, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(filter.TableName))
        {
            string table = filter.TableName.Trim();
            result = result.Where(c => string.Equals(c.TableName, table, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(filter.ColumnNameContains))
        {
            string pattern = filter.ColumnNameContains.Trim();
            result = result.Where(c => c.ColumnName.Contains(pattern, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(filter.DataType))
        {
            string dataType = filter.DataType.Trim();
            result = result.Where(c => string.Equals(c.DataType, dataType, StringComparison.OrdinalIgnoreCase));
        }

        if (filter.IsNullable.HasValue)
        {
            result = result.Where(c => c.IsNullable == filter.IsNullable.Value);
        }

        if (filter.IsPrimaryKey.HasValue)
        {
            result = result.Where(c => c.IsPrimaryKey == filter.IsPrimaryKey.Value);
        }

        if (filter.IsComputed.HasValue)
        {
            result = result.Where(c => c.IsComputed == filter.IsComputed.Value);
        }

        if (filter.IsIndexed.HasValue)
        {
            result = result.Where(c => c.IsIndexed == filter.IsIndexed.Value);
        }

        if (filter.MinMaxLength.HasValue)
        {
            result = result.Where(c => c.MaxLength.HasValue && c.MaxLength.Value >= filter.MinMaxLength.Value);
        }

        return result;
    }

    private static IEnumerable<SysColumnEntry> ApplySort(
        IEnumerable<SysColumnEntry> source,
        SysColumnSortField sortBy,
        bool descending)
    {
        return sortBy switch
        {
            SysColumnSortField.ColumnName => descending
                ? source.OrderByDescending(c => c.ColumnName, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.TableQualifiedName, StringComparer.OrdinalIgnoreCase)
                : source.OrderBy(c => c.ColumnName, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.TableQualifiedName, StringComparer.OrdinalIgnoreCase),
            SysColumnSortField.DataType => descending
                ? source.OrderByDescending(c => c.DataType, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.FullQualifiedName, StringComparer.OrdinalIgnoreCase)
                : source.OrderBy(c => c.DataType, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.FullQualifiedName, StringComparer.OrdinalIgnoreCase),
            SysColumnSortField.NullFraction => descending
                ? source.OrderByDescending(c => c.NullFraction).ThenBy(c => c.FullQualifiedName, StringComparer.OrdinalIgnoreCase)
                : source.OrderBy(c => c.NullFraction).ThenBy(c => c.FullQualifiedName, StringComparer.OrdinalIgnoreCase),
            SysColumnSortField.DistinctCount => descending
                ? source.OrderByDescending(c => c.DistinctCount ?? -1).ThenBy(c => c.FullQualifiedName, StringComparer.OrdinalIgnoreCase)
                : source.OrderBy(c => c.DistinctCount ?? long.MaxValue).ThenBy(c => c.FullQualifiedName, StringComparer.OrdinalIgnoreCase),
            SysColumnSortField.MaxLength => descending
                ? source.OrderByDescending(c => c.MaxLength ?? -1).ThenBy(c => c.FullQualifiedName, StringComparer.OrdinalIgnoreCase)
                : source.OrderBy(c => c.MaxLength ?? int.MaxValue).ThenBy(c => c.FullQualifiedName, StringComparer.OrdinalIgnoreCase),
            _ => descending
                ? source.OrderByDescending(c => c.TableQualifiedName, StringComparer.OrdinalIgnoreCase).ThenByDescending(c => c.OrdinalPosition)
                : source.OrderBy(c => c.TableQualifiedName, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.OrdinalPosition)
        };
    }

    private static long EstimateColumnWidthBytes(SysColumnEntry col)
    {
        string normalized = col.DataType.Trim().ToUpperInvariant();
        return normalized switch
        {
            "BOOL" or "BOOLEAN" or "TINYINT" or "INT8" => 1,
            "SMALLINT" or "INT16" => 2,
            "INT" or "INTEGER" or "INT32" or "FLOAT" or "REAL" or "DATE" => 4,
            "BIGINT" or "INT64" or "DOUBLE" or "TIMESTAMP" or "TIMESTAMPTZ" => 8,
            "UUID" or "GUID" or "DECIMAL" or "NUMERIC" => 16,
            _ => col.MaxLength.HasValue && col.MaxLength.Value > 0 ? Math.Min(col.MaxLength.Value, 4096) : 32
        };
    }

    private static void ValidateEntry(SysColumnEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        _ = BuildTableKey(entry.SchemaName, entry.TableName);

        if (string.IsNullOrWhiteSpace(entry.ColumnName))
        {
            throw new ArgumentException("Column name cannot be null or whitespace.", nameof(entry));
        }

        if (entry.OrdinalPosition < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(entry), "Ordinal position must be >= 1.");
        }

        if (string.IsNullOrWhiteSpace(entry.DataType))
        {
            throw new ArgumentException("Data type cannot be null or whitespace.", nameof(entry));
        }

        if (entry.MaxLength.HasValue && entry.MaxLength.Value < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(entry), "MaxLength cannot be negative.");
        }

        if (entry.DistinctCount.HasValue && entry.DistinctCount.Value < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(entry), "DistinctCount cannot be negative.");
        }

        if (double.IsNaN(entry.NullFraction) || double.IsInfinity(entry.NullFraction) || entry.NullFraction < 0.0 || entry.NullFraction > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(entry), "NullFraction must be within [0.0, 1.0].");
        }
    }

    private static string BuildTableKey(string schemaName, string tableName)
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
