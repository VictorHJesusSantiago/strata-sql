using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Strata.Cli.BulkIo;

public enum SchemaChangeSeverity
{
    Info,
    NonBreaking,
    Breaking
}

public enum SchemaChangeKind
{
    TableAdded,
    TableDropped,
    ColumnAdded,
    ColumnDropped,
    ColumnTypeChanged,
    ColumnNullabilityChanged,
    ColumnDefaultChanged,
    ColumnPrimaryKeyChanged,
    IndexAdded,
    IndexDropped,
    IndexDefinitionChanged
}

public sealed record MigrationColumnSnapshot(
    string Name,
    string SqlType,
    bool IsNullable = true,
    string? DefaultValue = null,
    bool IsPrimaryKey = false);

public sealed record MigrationIndexSnapshot(
    string Name,
    IReadOnlyList<string> Columns,
    bool IsUnique = false);

public sealed record MigrationTableSnapshot(
    string Name,
    IReadOnlyList<MigrationColumnSnapshot> Columns,
    IReadOnlyList<MigrationIndexSnapshot>? Indexes = null);

public sealed record MigrationDatabaseSnapshot(
    string Version,
    IReadOnlyList<MigrationTableSnapshot> Tables);

public sealed record SchemaDifference(
    SchemaChangeKind Kind,
    SchemaChangeSeverity Severity,
    string TableName,
    string? ObjectName,
    string Description);

public sealed record MigrationComparisonReport(
    string BaselineVersion,
    string TargetVersion,
    IReadOnlyList<SchemaDifference> Differences)
{
    public bool HasChanges => Differences.Count > 0;
    public int BreakingCount => Differences.Count(d => d.Severity == SchemaChangeSeverity.Breaking);
    public int NonBreakingCount => Differences.Count(d => d.Severity == SchemaChangeSeverity.NonBreaking);
    public int InfoCount => Differences.Count(d => d.Severity == SchemaChangeSeverity.Info);
    public bool IsBreaking => BreakingCount > 0;
}

public sealed class MigrationSnapshotComparator
{
    public MigrationComparisonReport Compare(
        MigrationDatabaseSnapshot baseline,
        MigrationDatabaseSnapshot target,
        bool ignoreCase = true)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(target);

        StringComparer comparer = ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var diffs = new List<SchemaDifference>();

        var baseTables = IndexTables(baseline.Tables, comparer, nameof(baseline));
        var targetTables = IndexTables(target.Tables, comparer, nameof(target));

        foreach (MigrationTableSnapshot table in targetTables.Values.OrderBy(t => t.Name, comparer))
        {
            if (!baseTables.ContainsKey(table.Name))
            {
                diffs.Add(new SchemaDifference(
                    SchemaChangeKind.TableAdded,
                    SchemaChangeSeverity.NonBreaking,
                    table.Name,
                    null,
                    $"Table '{table.Name}' added with {table.Columns.Count} column(s)."));
            }
        }

        foreach (MigrationTableSnapshot baseTable in baseTables.Values.OrderBy(t => t.Name, comparer))
        {
            if (!targetTables.TryGetValue(baseTable.Name, out MigrationTableSnapshot? targetTable))
            {
                diffs.Add(new SchemaDifference(
                    SchemaChangeKind.TableDropped,
                    SchemaChangeSeverity.Breaking,
                    baseTable.Name,
                    null,
                    $"Table '{baseTable.Name}' dropped."));
                continue;
            }

            CompareColumns(baseTable, targetTable, comparer, diffs);
            CompareIndexes(baseTable, targetTable, comparer, diffs);
        }

        return new MigrationComparisonReport(baseline.Version, target.Version, diffs);
    }

    public string FormatReport(MigrationComparisonReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var sb = new StringBuilder();
        sb.AppendLine($"Migration Comparison: {report.BaselineVersion} -> {report.TargetVersion}");
        sb.AppendLine($"Changes: {report.Differences.Count} (Breaking: {report.BreakingCount}, NonBreaking: {report.NonBreakingCount}, Info: {report.InfoCount})");

        if (!report.HasChanges)
        {
            sb.AppendLine("No schema differences detected.");
            return sb.ToString();
        }

        foreach (SchemaDifference diff in report.Differences)
        {
            string tag = diff.Severity switch
            {
                SchemaChangeSeverity.Breaking => "[BREAKING]",
                SchemaChangeSeverity.NonBreaking => "[SAFE]",
                _ => "[INFO]"
            };
            sb.AppendLine($"  {tag} {diff.Kind}: {diff.Description}");
        }

        return sb.ToString();
    }

    private static Dictionary<string, MigrationTableSnapshot> IndexTables(
        IReadOnlyList<MigrationTableSnapshot> tables,
        StringComparer comparer,
        string paramName)
    {
        var map = new Dictionary<string, MigrationTableSnapshot>(comparer);
        foreach (MigrationTableSnapshot table in tables)
        {
            if (string.IsNullOrWhiteSpace(table.Name))
            {
                throw new ArgumentException("Table name cannot be null or whitespace.", paramName);
            }

            if (!map.TryAdd(table.Name, table))
            {
                throw new ArgumentException($"Duplicate table '{table.Name}' in snapshot.", paramName);
            }
        }

        return map;
    }

    private static void CompareColumns(
        MigrationTableSnapshot baseTable,
        MigrationTableSnapshot targetTable,
        StringComparer comparer,
        List<SchemaDifference> diffs)
    {
        var baseCols = baseTable.Columns.ToDictionary(c => c.Name, comparer);
        var targetCols = targetTable.Columns.ToDictionary(c => c.Name, comparer);

        foreach (MigrationColumnSnapshot targetCol in targetCols.Values.OrderBy(c => c.Name, comparer))
        {
            if (!baseCols.ContainsKey(targetCol.Name))
            {
                SchemaChangeSeverity severity = !targetCol.IsNullable && targetCol.DefaultValue is null
                    ? SchemaChangeSeverity.Breaking
                    : SchemaChangeSeverity.NonBreaking;

                diffs.Add(new SchemaDifference(
                    SchemaChangeKind.ColumnAdded,
                    severity,
                    baseTable.Name,
                    targetCol.Name,
                    $"Column '{baseTable.Name}.{targetCol.Name}' ({targetCol.SqlType}) added."));
            }
        }

        foreach (MigrationColumnSnapshot baseCol in baseCols.Values.OrderBy(c => c.Name, comparer))
        {
            if (!targetCols.TryGetValue(baseCol.Name, out MigrationColumnSnapshot? targetCol))
            {
                diffs.Add(new SchemaDifference(
                    SchemaChangeKind.ColumnDropped,
                    SchemaChangeSeverity.Breaking,
                    baseTable.Name,
                    baseCol.Name,
                    $"Column '{baseTable.Name}.{baseCol.Name}' dropped."));
                continue;
            }

            if (!string.Equals(baseCol.SqlType, targetCol.SqlType, StringComparison.OrdinalIgnoreCase))
            {
                diffs.Add(new SchemaDifference(
                    SchemaChangeKind.ColumnTypeChanged,
                    SchemaChangeSeverity.Breaking,
                    baseTable.Name,
                    baseCol.Name,
                    $"Column '{baseTable.Name}.{baseCol.Name}' type changed from '{baseCol.SqlType}' to '{targetCol.SqlType}'."));
            }

            if (baseCol.IsNullable != targetCol.IsNullable)
            {
                SchemaChangeSeverity severity = baseCol.IsNullable && !targetCol.IsNullable
                    ? SchemaChangeSeverity.Breaking
                    : SchemaChangeSeverity.NonBreaking;

                diffs.Add(new SchemaDifference(
                    SchemaChangeKind.ColumnNullabilityChanged,
                    severity,
                    baseTable.Name,
                    baseCol.Name,
                    $"Column '{baseTable.Name}.{baseCol.Name}' nullability changed from {(baseCol.IsNullable ? "NULL" : "NOT NULL")} to {(targetCol.IsNullable ? "NULL" : "NOT NULL")}."));
            }

            if (!string.Equals(baseCol.DefaultValue, targetCol.DefaultValue, StringComparison.Ordinal))
            {
                diffs.Add(new SchemaDifference(
                    SchemaChangeKind.ColumnDefaultChanged,
                    SchemaChangeSeverity.Info,
                    baseTable.Name,
                    baseCol.Name,
                    $"Column '{baseTable.Name}.{baseCol.Name}' default changed from '{baseCol.DefaultValue ?? "<none>"}' to '{targetCol.DefaultValue ?? "<none>"}'."));
            }

            if (baseCol.IsPrimaryKey != targetCol.IsPrimaryKey)
            {
                diffs.Add(new SchemaDifference(
                    SchemaChangeKind.ColumnPrimaryKeyChanged,
                    SchemaChangeSeverity.Breaking,
                    baseTable.Name,
                    baseCol.Name,
                    $"Column '{baseTable.Name}.{baseCol.Name}' primary key flag changed from {baseCol.IsPrimaryKey} to {targetCol.IsPrimaryKey}."));
            }
        }
    }

    private static void CompareIndexes(
        MigrationTableSnapshot baseTable,
        MigrationTableSnapshot targetTable,
        StringComparer comparer,
        List<SchemaDifference> diffs)
    {
        IReadOnlyList<MigrationIndexSnapshot> baseList = baseTable.Indexes ?? [];
        IReadOnlyList<MigrationIndexSnapshot> targetList = targetTable.Indexes ?? [];

        var baseIdx = baseList.ToDictionary(i => i.Name, comparer);
        var targetIdx = targetList.ToDictionary(i => i.Name, comparer);

        foreach (MigrationIndexSnapshot idx in targetIdx.Values.OrderBy(i => i.Name, comparer))
        {
            if (!baseIdx.ContainsKey(idx.Name))
            {
                diffs.Add(new SchemaDifference(
                    SchemaChangeKind.IndexAdded,
                    idx.IsUnique ? SchemaChangeSeverity.Breaking : SchemaChangeSeverity.NonBreaking,
                    baseTable.Name,
                    idx.Name,
                    $"Index '{idx.Name}' added on '{baseTable.Name}' ({string.Join(", ", idx.Columns)})."));
            }
        }

        foreach (MigrationIndexSnapshot baseIndex in baseIdx.Values.OrderBy(i => i.Name, comparer))
        {
            if (!targetIdx.TryGetValue(baseIndex.Name, out MigrationIndexSnapshot? targetIndex))
            {
                diffs.Add(new SchemaDifference(
                    SchemaChangeKind.IndexDropped,
                    SchemaChangeSeverity.Info,
                    baseTable.Name,
                    baseIndex.Name,
                    $"Index '{baseIndex.Name}' dropped from '{baseTable.Name}'."));
                continue;
            }

            bool sameColumns = baseIndex.Columns.SequenceEqual(targetIndex.Columns, comparer);
            if (!sameColumns || baseIndex.IsUnique != targetIndex.IsUnique)
            {
                diffs.Add(new SchemaDifference(
                    SchemaChangeKind.IndexDefinitionChanged,
                    targetIndex.IsUnique && !baseIndex.IsUnique ? SchemaChangeSeverity.Breaking : SchemaChangeSeverity.NonBreaking,
                    baseTable.Name,
                    baseIndex.Name,
                    $"Index '{baseIndex.Name}' on '{baseTable.Name}' definition changed."));
            }
        }
    }
}
