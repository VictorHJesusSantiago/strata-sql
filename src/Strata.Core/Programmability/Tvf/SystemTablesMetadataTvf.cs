using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Programmability.Tvf;

public sealed record SystemColumnInfo(
    string SchemaName,
    string TableName,
    int OrdinalPosition,
    string ColumnName,
    string DataType,
    bool IsNullable,
    bool IsPrimaryKey,
    string? DefaultValue = null,
    int? MaxLength = null);

public sealed record SystemTableInfo(
    string SchemaName,
    string TableName,
    string TableType,
    long EstimatedRowCount,
    long StorageBytes,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? ModifiedAtUtc,
    string? Owner,
    IReadOnlyList<SystemColumnInfo> Columns);

public sealed record SystemTableRow(
    string TableCatalog,
    string TableSchema,
    string TableName,
    string TableType,
    long EstimatedRows,
    long SizeBytes,
    int ColumnCount,
    string PrimaryKeyColumns,
    string? Owner,
    DateTimeOffset CreatedAtUtc);

public sealed record SystemColumnRow(
    string TableSchema,
    string TableName,
    int OrdinalPosition,
    string ColumnName,
    string DataType,
    string IsNullable,
    bool IsPrimaryKey,
    string? ColumnDefault,
    int? CharacterMaxLength);

public sealed record SchemaSummaryRow(
    string SchemaName,
    int TableCount,
    long TotalEstimatedRows,
    long TotalSizeBytes,
    int TotalColumnCount);

public sealed record MetadataFilter(
    string? SchemaPattern = null,
    string? TablePattern = null,
    string? TableType = null,
    long? MinEstimatedRows = null,
    string? Owner = null);

public sealed class SystemTablesMetadataTvf
{
    private readonly Dictionary<(string Schema, string Table), SystemTableInfo> _tables =
        new(new SchemaTableKeyComparer());

    public void RegisterTable(SystemTableInfo table)
    {
        ArgumentNullException.ThrowIfNull(table);
        if (string.IsNullOrWhiteSpace(table.SchemaName))
        {
            throw new ArgumentException("SchemaName cannot be null or whitespace.", nameof(table));
        }

        if (string.IsNullOrWhiteSpace(table.TableName))
        {
            throw new ArgumentException("TableName cannot be null or whitespace.", nameof(table));
        }

        if (table.EstimatedRowCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(table), "EstimatedRowCount cannot be negative.");
        }

        if (table.StorageBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(table), "StorageBytes cannot be negative.");
        }

        _tables[(table.SchemaName, table.TableName)] = table;
    }

    public bool RemoveTable(string schemaName, string tableName) =>
        _tables.Remove((schemaName, tableName));

    public SystemTableInfo? GetTable(string schemaName, string tableName) =>
        _tables.TryGetValue((schemaName, tableName), out SystemTableInfo? info) ? info : null;

    public IReadOnlyList<SystemTableRow> QueryTables(string catalogName, MetadataFilter? filter = null)
    {
        if (string.IsNullOrWhiteSpace(catalogName))
        {
            throw new ArgumentException("Catalog name cannot be null or whitespace.", nameof(catalogName));
        }

        return _tables.Values
            .Where(t => MatchesTableFilter(t, filter))
            .OrderBy(t => t.SchemaName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.TableName, StringComparer.OrdinalIgnoreCase)
            .Select(t => new SystemTableRow(
                catalogName,
                t.SchemaName,
                t.TableName,
                t.TableType,
                t.EstimatedRowCount,
                t.StorageBytes,
                t.Columns.Count,
                string.Join(",", t.Columns.Where(c => c.IsPrimaryKey).OrderBy(c => c.OrdinalPosition).Select(c => c.ColumnName)),
                t.Owner,
                t.CreatedAtUtc))
            .ToList();
    }

    public IReadOnlyList<SystemColumnRow> QueryColumns(MetadataFilter? filter = null, string? columnPattern = null)
    {
        return _tables.Values
            .Where(t => MatchesTableFilter(t, filter))
            .OrderBy(t => t.SchemaName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.TableName, StringComparer.OrdinalIgnoreCase)
            .SelectMany(t => t.Columns.OrderBy(c => c.OrdinalPosition))
            .Where(c => string.IsNullOrEmpty(columnPattern) || MatchesLike(c.ColumnName, columnPattern))
            .Select(c => new SystemColumnRow(
                c.SchemaName,
                c.TableName,
                c.OrdinalPosition,
                c.ColumnName,
                c.DataType,
                c.IsNullable ? "YES" : "NO",
                c.IsPrimaryKey,
                c.DefaultValue,
                c.MaxLength))
            .ToList();
    }

    public IReadOnlyList<SchemaSummaryRow> GetSchemaSummaries()
    {
        return _tables.Values
            .GroupBy(t => t.SchemaName, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => new SchemaSummaryRow(
                g.Key,
                g.Count(),
                g.Sum(t => t.EstimatedRowCount),
                g.Sum(t => t.StorageBytes),
                g.Sum(t => t.Columns.Count)))
            .ToList();
    }

    public static bool MatchesLike(string value, string pattern)
    {
        int vi = 0;
        int pi = 0;
        int starPatternIdx = -1;
        int starValueIdx = 0;

        while (vi < value.Length)
        {
            if (pi < pattern.Length && pattern[pi] == '\\' && pi + 1 < pattern.Length)
            {
                pi++;
                if (char.ToUpperInvariant(value[vi]) == char.ToUpperInvariant(pattern[pi]))
                {
                    vi++;
                    pi++;
                    continue;
                }
            }
            else if (pi < pattern.Length && pattern[pi] == '%')
            {
                starPatternIdx = pi++;
                starValueIdx = vi;
                continue;
            }
            else if (pi < pattern.Length &&
                     (pattern[pi] == '_' || char.ToUpperInvariant(value[vi]) == char.ToUpperInvariant(pattern[pi])))
            {
                vi++;
                pi++;
                continue;
            }

            if (starPatternIdx >= 0)
            {
                pi = starPatternIdx + 1;
                vi = ++starValueIdx;
            }
            else
            {
                return false;
            }
        }

        while (pi < pattern.Length && pattern[pi] == '%')
        {
            pi++;
        }

        return pi == pattern.Length;
    }

    private static bool MatchesTableFilter(SystemTableInfo table, MetadataFilter? filter)
    {
        if (filter is null)
        {
            return true;
        }

        if (!string.IsNullOrEmpty(filter.SchemaPattern) && !MatchesLike(table.SchemaName, filter.SchemaPattern))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(filter.TablePattern) && !MatchesLike(table.TableName, filter.TablePattern))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(filter.TableType) &&
            !string.Equals(table.TableType, filter.TableType, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (filter.MinEstimatedRows.HasValue && table.EstimatedRowCount < filter.MinEstimatedRows.Value)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(filter.Owner) &&
            !string.Equals(table.Owner, filter.Owner, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private sealed class SchemaTableKeyComparer : IEqualityComparer<(string Schema, string Table)>
    {
        public bool Equals((string Schema, string Table) x, (string Schema, string Table) y) =>
            string.Equals(x.Schema, y.Schema, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.Table, y.Table, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Schema, string Table) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Schema),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Table));
    }
}
