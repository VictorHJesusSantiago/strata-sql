using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Migrations.Compare;

public enum ChangeSeverity
{
    Info = 0,
    Warning = 1,
    Breaking = 2
}

public sealed record BreakingChangeFinding(
    ChangeSeverity Severity,
    string Category,
    string TargetObject,
    string Message,
    string Remediation);

public sealed record BreakingChangeReport(
    string FromVersion,
    string ToVersion,
    IReadOnlyList<BreakingChangeFinding> Findings)
{
    public bool HasBreakingChanges => Findings.Any(f => f.Severity == ChangeSeverity.Breaking);
    public int BreakingCount => Findings.Count(f => f.Severity == ChangeSeverity.Breaking);
    public int WarningCount => Findings.Count(f => f.Severity == ChangeSeverity.Warning);
    public int InfoCount => Findings.Count(f => f.Severity == ChangeSeverity.Info);
}

public sealed class BreakingChangeDetector
{
    private static readonly Dictionary<string, (string Family, int Rank)> TypeRankMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["tinyint"] = ("int", 1),
        ["smallint"] = ("int", 2),
        ["int2"] = ("int", 2),
        ["int"] = ("int", 3),
        ["integer"] = ("int", 3),
        ["int4"] = ("int", 3),
        ["bigint"] = ("int", 4),
        ["int8"] = ("int", 4),
        ["real"] = ("float", 1),
        ["float4"] = ("float", 1),
        ["float"] = ("float", 2),
        ["double"] = ("float", 2),
        ["double precision"] = ("float", 2),
        ["float8"] = ("float", 2),
        ["decimal"] = ("decimal", 1),
        ["numeric"] = ("decimal", 1),
        ["char"] = ("text", 1),
        ["varchar"] = ("text", 2),
        ["character varying"] = ("text", 2),
        ["nvarchar"] = ("text", 2),
        ["text"] = ("text", 3),
        ["date"] = ("temporal", 1),
        ["timestamp"] = ("temporal", 2),
        ["timestamptz"] = ("temporal", 3),
        ["datetime2"] = ("temporal", 3),
        ["boolean"] = ("bool", 1),
        ["bool"] = ("bool", 1),
        ["bit"] = ("bool", 1),
        ["uuid"] = ("uuid", 1),
        ["uniqueidentifier"] = ("uuid", 1)
    };

    public BreakingChangeReport Analyze(CatalogSnapshot baseline, CatalogSnapshot target)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(target);

        List<BreakingChangeFinding> findings = new();
        Dictionary<string, TableSnapshot> baselineTables = baseline.Tables.ToDictionary(t => t.FullName, StringComparer.OrdinalIgnoreCase);
        Dictionary<string, TableSnapshot> targetTables = target.Tables.ToDictionary(t => t.FullName, StringComparer.OrdinalIgnoreCase);

        foreach ((string tableName, TableSnapshot oldTable) in baselineTables)
        {
            if (!targetTables.TryGetValue(tableName, out TableSnapshot? newTable))
            {
                findings.Add(new BreakingChangeFinding(
                    ChangeSeverity.Breaking,
                    "Table",
                    oldTable.FullName,
                    $"Table '{oldTable.FullName}' was dropped.",
                    "Deprecate the table first and archive data before dropping it."));
                continue;
            }

            CompareColumns(oldTable, newTable, findings);
            CompareIndexes(oldTable, newTable, findings);
            CompareConstraints(oldTable, newTable, findings);
        }

        foreach ((string tableName, TableSnapshot newTable) in targetTables)
        {
            if (!baselineTables.ContainsKey(tableName))
            {
                findings.Add(new BreakingChangeFinding(
                    ChangeSeverity.Info,
                    "Table",
                    newTable.FullName,
                    $"Table '{newTable.FullName}' was added.",
                    "No action required for backward compatibility."));
            }
        }

        List<BreakingChangeFinding> ordered = findings
            .OrderByDescending(f => f.Severity)
            .ThenBy(f => f.Category, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.TargetObject, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new BreakingChangeReport(baseline.Version, target.Version, ordered);
    }

    private static void CompareColumns(TableSnapshot oldTable, TableSnapshot newTable, List<BreakingChangeFinding> findings)
    {
        Dictionary<string, ColumnSnapshot> oldCols = oldTable.Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        Dictionary<string, ColumnSnapshot> newCols = newTable.Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);

        foreach ((string colName, ColumnSnapshot oldCol) in oldCols)
        {
            string targetId = $"{oldTable.FullName}.{oldCol.Name}";
            if (!newCols.TryGetValue(colName, out ColumnSnapshot? newCol))
            {
                findings.Add(new BreakingChangeFinding(
                    ChangeSeverity.Breaking,
                    "Column",
                    targetId,
                    $"Column '{targetId}' was dropped.",
                    "Use a multi-step expand-and-contract migration or confirm no readers depend on this column."));
                continue;
            }

            if (oldCol.IsNullable && !newCol.IsNullable)
            {
                findings.Add(new BreakingChangeFinding(
                    ChangeSeverity.Breaking,
                    "ColumnNullability",
                    targetId,
                    $"Column '{targetId}' changed from NULL to NOT NULL.",
                    "Backfill null values and deploy writers that always populate the column before tightening."));
            }
            else if (!oldCol.IsNullable && newCol.IsNullable)
            {
                findings.Add(new BreakingChangeFinding(
                    ChangeSeverity.Info,
                    "ColumnNullability",
                    targetId,
                    $"Column '{targetId}' was relaxed from NOT NULL to NULL.",
                    "Verify downstream consumers handle null values."));
            }

            if (oldCol.IsPrimaryKey != newCol.IsPrimaryKey)
            {
                findings.Add(new BreakingChangeFinding(
                    ChangeSeverity.Breaking,
                    "PrimaryKey",
                    targetId,
                    $"Primary key membership changed for column '{targetId}'.",
                    "Recreate dependent foreign keys and coordinate downtime if required."));
            }

            EvaluateTypeChange(targetId, oldCol, newCol, findings);
        }

        foreach ((string colName, ColumnSnapshot newCol) in newCols)
        {
            if (oldCols.ContainsKey(colName))
            {
                continue;
            }

            string targetId = $"{newTable.FullName}.{newCol.Name}";
            if (!newCol.IsNullable && string.IsNullOrWhiteSpace(newCol.DefaultValue))
            {
                findings.Add(new BreakingChangeFinding(
                    ChangeSeverity.Breaking,
                    "Column",
                    targetId,
                    $"Non-nullable column '{targetId}' was added without a default value.",
                    "Add the column as nullable or supply a default value before enforcing NOT NULL."));
            }
            else if (!newCol.IsNullable)
            {
                findings.Add(new BreakingChangeFinding(
                    ChangeSeverity.Warning,
                    "Column",
                    targetId,
                    $"Non-nullable column '{targetId}' was added with default '{newCol.DefaultValue}'.",
                    "Verify table rewrite/lock duration on large tables."));
            }
            else
            {
                findings.Add(new BreakingChangeFinding(
                    ChangeSeverity.Info,
                    "Column",
                    targetId,
                    $"Nullable column '{targetId}' was added.",
                    "No action required for backward compatibility."));
            }
        }
    }

    private static void EvaluateTypeChange(string targetId, ColumnSnapshot oldCol, ColumnSnapshot newCol, List<BreakingChangeFinding> findings)
    {
        bool baseTypeSame = string.Equals(oldCol.DataType, newCol.DataType, StringComparison.OrdinalIgnoreCase);
        bool lengthChanged = oldCol.MaxLength != newCol.MaxLength;
        bool precisionChanged = oldCol.Precision != newCol.Precision || oldCol.Scale != newCol.Scale;
        if (baseTypeSame && !lengthChanged && !precisionChanged)
        {
            return;
        }

        if (baseTypeSame && oldCol.MaxLength.HasValue && newCol.MaxLength.HasValue)
        {
            ChangeSeverity severity = newCol.MaxLength.Value < oldCol.MaxLength.Value ? ChangeSeverity.Breaking : ChangeSeverity.Info;
            string verb = severity == ChangeSeverity.Breaking ? "narrowed" : "widened";
            findings.Add(new BreakingChangeFinding(
                severity,
                "ColumnType",
                targetId,
                $"Column '{targetId}' length was {verb} from {oldCol.MaxLength} to {newCol.MaxLength}.",
                severity == ChangeSeverity.Breaking ? "Verify no existing rows exceed the new length." : "No data loss expected."));
            return;
        }

        if (baseTypeSame && oldCol.Precision.HasValue && newCol.Precision.HasValue)
        {
            int oldScale = oldCol.Scale ?? 0;
            int newScale = newCol.Scale ?? 0;
            bool narrows = newCol.Precision.Value < oldCol.Precision.Value || newScale < oldScale;
            findings.Add(new BreakingChangeFinding(
                narrows ? ChangeSeverity.Breaking : ChangeSeverity.Info,
                "ColumnType",
                targetId,
                $"Column '{targetId}' precision/scale changed from ({oldCol.Precision},{oldScale}) to ({newCol.Precision},{newScale}).",
                narrows ? "Confirm numeric truncation or rounding is acceptable." : "No data loss expected."));
            return;
        }

        if (TypeRankMap.TryGetValue(oldCol.DataType, out var oldInfo) &&
            TypeRankMap.TryGetValue(newCol.DataType, out var newInfo) &&
            string.Equals(oldInfo.Family, newInfo.Family, StringComparison.OrdinalIgnoreCase))
        {
            ChangeSeverity severity = newInfo.Rank < oldInfo.Rank ? ChangeSeverity.Breaking : ChangeSeverity.Warning;
            findings.Add(new BreakingChangeFinding(
                severity,
                "ColumnType",
                targetId,
                $"Column '{targetId}' type changed from '{oldCol.DataType}' to '{newCol.DataType}'.",
                severity == ChangeSeverity.Breaking
                    ? "Narrowing conversion may fail or truncate data."
                    : "Widening conversion may trigger a table rewrite or affect ORM mappings."));
            return;
        }

        findings.Add(new BreakingChangeFinding(
            ChangeSeverity.Breaking,
            "ColumnType",
            targetId,
            $"Column '{targetId}' changed incompatibly from '{oldCol.DataType}' to '{newCol.DataType}'.",
            "Use a shadow column with dual writes and backfill instead of altering in place."));
    }

    private static void CompareIndexes(TableSnapshot oldTable, TableSnapshot newTable, List<BreakingChangeFinding> findings)
    {
        Dictionary<string, IndexSnapshot> newIndexes = newTable.Indexes.ToDictionary(i => i.Name, StringComparer.OrdinalIgnoreCase);
        foreach (IndexSnapshot oldIndex in oldTable.Indexes)
        {
            if (!newIndexes.ContainsKey(oldIndex.Name))
            {
                ChangeSeverity severity = oldIndex.IsUnique ? ChangeSeverity.Warning : ChangeSeverity.Info;
                findings.Add(new BreakingChangeFinding(
                    severity,
                    "Index",
                    $"{oldTable.FullName}.{oldIndex.Name}",
                    $"{(oldIndex.IsUnique ? "Unique index" : "Index")} '{oldIndex.Name}' was dropped from '{oldTable.FullName}'.",
                    oldIndex.IsUnique
                        ? "Ensure uniqueness is enforced elsewhere or application logic does not rely on it."
                        : "Verify query latency does not regress after dropping the index."));
            }
        }
    }

    private static void CompareConstraints(TableSnapshot oldTable, TableSnapshot newTable, List<BreakingChangeFinding> findings)
    {
        Dictionary<string, ConstraintSnapshot> newConstraints = newTable.Constraints.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        foreach (ConstraintSnapshot oldConstraint in oldTable.Constraints)
        {
            if (!newConstraints.ContainsKey(oldConstraint.Name))
            {
                ChangeSeverity severity = string.Equals(oldConstraint.Kind, "PRIMARY KEY", StringComparison.OrdinalIgnoreCase)
                    ? ChangeSeverity.Breaking
                    : ChangeSeverity.Warning;
                findings.Add(new BreakingChangeFinding(
                    severity,
                    "Constraint",
                    $"{oldTable.FullName}.{oldConstraint.Name}",
                    $"Constraint '{oldConstraint.Name}' ({oldConstraint.Kind}) was dropped from '{oldTable.FullName}'.",
                    "Confirm integrity guarantees remain satisfied."));
            }
        }
    }
}
