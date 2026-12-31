using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Strata.Core.Migrations.Compare;

public sealed record ColumnSnapshot(
    string Name,
    string DataType,
    bool IsNullable,
    string? DefaultValue,
    int Ordinal,
    bool IsPrimaryKey,
    int? MaxLength = null,
    int? Precision = null,
    int? Scale = null);

public sealed record IndexSnapshot(
    string Name,
    string TableName,
    IReadOnlyList<string> Columns,
    bool IsUnique,
    bool IsClustered = false,
    string? FilterExpression = null);

public sealed record ConstraintSnapshot(
    string Name,
    string TableName,
    string Kind,
    IReadOnlyList<string> Columns,
    string? Expression = null,
    string? ReferencedTable = null,
    IReadOnlyList<string>? ReferencedColumns = null,
    string? OnDeleteAction = null);

public sealed record TableSnapshot(
    string Schema,
    string Name,
    IReadOnlyList<ColumnSnapshot> Columns,
    IReadOnlyList<IndexSnapshot> Indexes,
    IReadOnlyList<ConstraintSnapshot> Constraints)
{
    public string FullName => string.IsNullOrWhiteSpace(Schema) ? Name : $"{Schema}.{Name}";
}

public sealed record CatalogSnapshot(
    string Version,
    DateTimeOffset CapturedAtUtc,
    string EngineName,
    IReadOnlyList<TableSnapshot> Tables);

public sealed record CatalogSummary(
    string Version,
    string EngineName,
    int TableCount,
    int ColumnCount,
    int IndexCount,
    int ConstraintCount,
    string Fingerprint);

public sealed class CatalogSnapshotSerializer
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true
    };

    private static readonly JsonSerializerOptions CompactOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true
    };

    public string Serialize(CatalogSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        Validate(snapshot);
        CatalogSnapshot canonical = Canonicalize(snapshot);
        return JsonSerializer.Serialize(canonical, SerializerOptions);
    }

    public CatalogSnapshot Deserialize(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new ArgumentException("Snapshot JSON must not be null or empty.", nameof(json));
        }

        CatalogSnapshot? snapshot = JsonSerializer.Deserialize<CatalogSnapshot>(json, SerializerOptions);
        if (snapshot is null)
        {
            throw new InvalidOperationException("Failed to deserialize catalog snapshot payload.");
        }

        Validate(snapshot);
        return Canonicalize(snapshot);
    }

    public string ComputeFingerprint(CatalogSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        Validate(snapshot);
        CatalogSnapshot normalized = Canonicalize(snapshot) with { CapturedAtUtc = DateTimeOffset.UnixEpoch };
        string json = JsonSerializer.Serialize(normalized, CompactOptions);
        byte[] hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(json));
        return Convert.ToHexStringLower(hashBytes);
    }

    public bool AreStructurallyEqual(CatalogSnapshot left, CatalogSnapshot right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        return string.Equals(ComputeFingerprint(left), ComputeFingerprint(right), StringComparison.Ordinal);
    }

    public CatalogSummary ExtractSummary(CatalogSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        Validate(snapshot);
        int columns = snapshot.Tables.Sum(t => t.Columns.Count);
        int indexes = snapshot.Tables.Sum(t => t.Indexes.Count);
        int constraints = snapshot.Tables.Sum(t => t.Constraints.Count);
        string fingerprint = ComputeFingerprint(snapshot);
        return new CatalogSummary(
            snapshot.Version.Trim(),
            snapshot.EngineName.Trim(),
            snapshot.Tables.Count,
            columns,
            indexes,
            constraints,
            fingerprint);
    }

    public static void Validate(CatalogSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (string.IsNullOrWhiteSpace(snapshot.Version))
        {
            throw new ArgumentException("Snapshot version must not be empty.", nameof(snapshot));
        }

        if (snapshot.Tables is null)
        {
            throw new ArgumentException("Snapshot tables collection must not be null.", nameof(snapshot));
        }

        HashSet<string> tableNames = new(StringComparer.OrdinalIgnoreCase);
        foreach (TableSnapshot table in snapshot.Tables)
        {
            if (string.IsNullOrWhiteSpace(table.Name))
            {
                throw new ArgumentException("Table name must not be empty.", nameof(snapshot));
            }

            if (!tableNames.Add(table.FullName))
            {
                throw new ArgumentException($"Duplicate table '{table.FullName}' found in snapshot.", nameof(snapshot));
            }

            ValidateColumns(table);
            ValidateIndexes(table);
            ValidateConstraints(table);
        }
    }

    private static void ValidateColumns(TableSnapshot table)
    {
        HashSet<string> columnNames = new(StringComparer.OrdinalIgnoreCase);
        foreach (ColumnSnapshot column in table.Columns)
        {
            if (string.IsNullOrWhiteSpace(column.Name))
            {
                throw new ArgumentException($"Column name must not be empty in table '{table.FullName}'.", nameof(table));
            }

            if (string.IsNullOrWhiteSpace(column.DataType))
            {
                throw new ArgumentException($"Column '{column.Name}' in table '{table.FullName}' has an empty data type.", nameof(table));
            }

            if (column.Ordinal < 0)
            {
                throw new ArgumentException($"Column '{column.Name}' in table '{table.FullName}' has a negative ordinal.", nameof(table));
            }

            if (!columnNames.Add(column.Name))
            {
                throw new ArgumentException($"Duplicate column '{column.Name}' in table '{table.FullName}'.", nameof(table));
            }
        }
    }

    private static void ValidateIndexes(TableSnapshot table)
    {
        HashSet<string> indexNames = new(StringComparer.OrdinalIgnoreCase);
        foreach (IndexSnapshot index in table.Indexes)
        {
            if (string.IsNullOrWhiteSpace(index.Name))
            {
                throw new ArgumentException($"Index name must not be empty in table '{table.FullName}'.", nameof(table));
            }

            if (index.Columns.Count == 0)
            {
                throw new ArgumentException($"Index '{index.Name}' in table '{table.FullName}' must specify at least one column.", nameof(table));
            }

            if (!indexNames.Add(index.Name))
            {
                throw new ArgumentException($"Duplicate index '{index.Name}' in table '{table.FullName}'.", nameof(table));
            }
        }
    }

    private static void ValidateConstraints(TableSnapshot table)
    {
        HashSet<string> constraintNames = new(StringComparer.OrdinalIgnoreCase);
        foreach (ConstraintSnapshot constraint in table.Constraints)
        {
            if (string.IsNullOrWhiteSpace(constraint.Name))
            {
                throw new ArgumentException($"Constraint name must not be empty in table '{table.FullName}'.", nameof(table));
            }

            if (string.IsNullOrWhiteSpace(constraint.Kind))
            {
                throw new ArgumentException($"Constraint '{constraint.Name}' in table '{table.FullName}' must specify a kind.", nameof(table));
            }

            if (!constraintNames.Add(constraint.Name))
            {
                throw new ArgumentException($"Duplicate constraint '{constraint.Name}' in table '{table.FullName}'.", nameof(table));
            }
        }
    }

    private static CatalogSnapshot Canonicalize(CatalogSnapshot snapshot)
    {
        List<TableSnapshot> orderedTables = snapshot.Tables
            .Select(table => new TableSnapshot(
                table.Schema.Trim(),
                table.Name.Trim(),
                table.Columns
                    .OrderBy(c => c.Ordinal)
                    .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(c => c with
                    {
                        Name = c.Name.Trim(),
                        DataType = c.DataType.Trim().ToLowerInvariant(),
                        DefaultValue = string.IsNullOrWhiteSpace(c.DefaultValue) ? null : c.DefaultValue.Trim()
                    })
                    .ToList(),
                table.Indexes
                    .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(i => i with
                    {
                        Name = i.Name.Trim(),
                        TableName = i.TableName.Trim(),
                        Columns = i.Columns.Select(c => c.Trim()).ToList(),
                        FilterExpression = string.IsNullOrWhiteSpace(i.FilterExpression) ? null : i.FilterExpression.Trim()
                    })
                    .ToList(),
                table.Constraints
                    .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(c => c with
                    {
                        Name = c.Name.Trim(),
                        TableName = c.TableName.Trim(),
                        Kind = c.Kind.Trim().ToUpperInvariant(),
                        Columns = c.Columns.Select(col => col.Trim()).ToList(),
                        Expression = string.IsNullOrWhiteSpace(c.Expression) ? null : c.Expression.Trim(),
                        ReferencedTable = string.IsNullOrWhiteSpace(c.ReferencedTable) ? null : c.ReferencedTable.Trim(),
                        ReferencedColumns = c.ReferencedColumns?.Select(col => col.Trim()).ToList(),
                        OnDeleteAction = string.IsNullOrWhiteSpace(c.OnDeleteAction) ? null : c.OnDeleteAction.Trim().ToUpperInvariant()
                    })
                    .ToList()))
            .OrderBy(t => t.FullName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new CatalogSnapshot(
            snapshot.Version.Trim(),
            snapshot.CapturedAtUtc.ToUniversalTime(),
            snapshot.EngineName.Trim(),
            orderedTables);
    }
}
