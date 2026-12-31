using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Migrations.Compare;

public enum AuditStatus
{
    Compatible = 0,
    RequiresReview = 1,
    Incompatible = 2
}

public sealed record ConstraintAuditFinding(
    AuditStatus Status,
    string TableName,
    string ConstraintName,
    string ConstraintKind,
    string IssueCode,
    string Description);

public sealed record ConstraintAuditResult(
    IReadOnlyList<ConstraintAuditFinding> Findings)
{
    public int IncompatibleCount => Findings.Count(f => f.Status == AuditStatus.Incompatible);
    public int RequiresReviewCount => Findings.Count(f => f.Status == AuditStatus.RequiresReview);
    public int CompatibleCount => Findings.Count(f => f.Status == AuditStatus.Compatible);
    public bool IsFullyCompatible => IncompatibleCount == 0 && RequiresReviewCount == 0;

    public AuditStatus OverallStatus
    {
        get
        {
            if (IncompatibleCount > 0)
            {
                return AuditStatus.Incompatible;
            }

            if (RequiresReviewCount > 0)
            {
                return AuditStatus.RequiresReview;
            }

            return AuditStatus.Compatible;
        }
    }
}

public sealed class ConstraintCompatibilityAudit
{
    public ConstraintAuditResult Audit(CatalogSnapshot baseline, CatalogSnapshot target)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(target);

        List<ConstraintAuditFinding> findings = new();
        Dictionary<string, TableSnapshot> baselineTables = baseline.Tables.ToDictionary(t => t.FullName, StringComparer.OrdinalIgnoreCase);
        Dictionary<string, TableSnapshot> targetTables = target.Tables.ToDictionary(t => t.FullName, StringComparer.OrdinalIgnoreCase);

        AuditTargetIntegrity(targetTables, findings);

        foreach ((string tableName, TableSnapshot oldTable) in baselineTables.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!targetTables.TryGetValue(tableName, out TableSnapshot? newTable))
            {
                continue;
            }

            AuditTableTransitions(oldTable, newTable, findings);
        }

        List<ConstraintAuditFinding> ordered = findings
            .OrderByDescending(f => f.Status)
            .ThenBy(f => f.TableName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.ConstraintName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.IssueCode, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new ConstraintAuditResult(ordered);
    }

    private static void AuditTargetIntegrity(Dictionary<string, TableSnapshot> targetTables, List<ConstraintAuditFinding> findings)
    {
        foreach (TableSnapshot table in targetTables.Values.OrderBy(t => t.FullName, StringComparer.OrdinalIgnoreCase))
        {
            HashSet<string> localColumns = new(table.Columns.Select(c => c.Name), StringComparer.OrdinalIgnoreCase);
            foreach (ConstraintSnapshot constraint in table.Constraints)
            {
                foreach (string column in constraint.Columns)
                {
                    if (!localColumns.Contains(column))
                    {
                        findings.Add(new ConstraintAuditFinding(
                            AuditStatus.Incompatible,
                            table.FullName,
                            constraint.Name,
                            constraint.Kind,
                            "MISSING_LOCAL_COLUMN",
                            $"Constraint '{constraint.Name}' references non-existent column '{column}' on '{table.FullName}'."));
                    }
                }

                if (string.Equals(constraint.Kind, "FOREIGN KEY", StringComparison.OrdinalIgnoreCase))
                {
                    ValidateForeignKeyTarget(table, constraint, targetTables, findings);
                }
            }
        }
    }

    private static void ValidateForeignKeyTarget(
        TableSnapshot sourceTable,
        ConstraintSnapshot fk,
        Dictionary<string, TableSnapshot> targetTables,
        List<ConstraintAuditFinding> findings)
    {
        if (string.IsNullOrWhiteSpace(fk.ReferencedTable))
        {
            findings.Add(new ConstraintAuditFinding(
                AuditStatus.Incompatible,
                sourceTable.FullName,
                fk.Name,
                fk.Kind,
                "FK_MISSING_TARGET_TABLE",
                $"Foreign key '{fk.Name}' does not specify a referenced table."));
            return;
        }

        if (!targetTables.TryGetValue(fk.ReferencedTable, out TableSnapshot? referencedTable))
        {
            findings.Add(new ConstraintAuditFinding(
                AuditStatus.Incompatible,
                sourceTable.FullName,
                fk.Name,
                fk.Kind,
                "FK_ORPHAN_TABLE",
                $"Foreign key '{fk.Name}' references missing table '{fk.ReferencedTable}'."));
            return;
        }

        IReadOnlyList<string> refCols = fk.ReferencedColumns ?? Array.Empty<string>();
        if (refCols.Count == 0 || refCols.Count != fk.Columns.Count)
        {
            findings.Add(new ConstraintAuditFinding(
                AuditStatus.Incompatible,
                sourceTable.FullName,
                fk.Name,
                fk.Kind,
                "FK_COLUMN_COUNT_MISMATCH",
                $"Foreign key '{fk.Name}' column count ({fk.Columns.Count}) does not match referenced column count ({refCols.Count})."));
            return;
        }

        HashSet<string> targetColumns = new(referencedTable.Columns.Select(c => c.Name), StringComparer.OrdinalIgnoreCase);
        foreach (string refCol in refCols)
        {
            if (!targetColumns.Contains(refCol))
            {
                findings.Add(new ConstraintAuditFinding(
                    AuditStatus.Incompatible,
                    sourceTable.FullName,
                    fk.Name,
                    fk.Kind,
                    "FK_MISSING_TARGET_COLUMN",
                    $"Foreign key '{fk.Name}' references missing column '{referencedTable.FullName}.{refCol}'."));
                return;
            }
        }

        if (!HasUniqueKeyCoverage(referencedTable, refCols))
        {
            findings.Add(new ConstraintAuditFinding(
                AuditStatus.Incompatible,
                sourceTable.FullName,
                fk.Name,
                fk.Kind,
                "FK_TARGET_NOT_UNIQUE",
                $"Referenced columns ({string.Join(", ", refCols)}) on '{referencedTable.FullName}' lack a PK or UNIQUE constraint/index."));
        }
    }

    private static bool HasUniqueKeyCoverage(TableSnapshot table, IReadOnlyList<string> referencedColumns)
    {
        foreach (ConstraintSnapshot constraint in table.Constraints)
        {
            bool isUniqueKind = string.Equals(constraint.Kind, "PRIMARY KEY", StringComparison.OrdinalIgnoreCase)
                || string.Equals(constraint.Kind, "UNIQUE", StringComparison.OrdinalIgnoreCase);
            if (isUniqueKind && ColumnListsEqual(constraint.Columns, referencedColumns))
            {
                return true;
            }
        }

        foreach (IndexSnapshot index in table.Indexes)
        {
            if (index.IsUnique && string.IsNullOrWhiteSpace(index.FilterExpression) && ColumnListsEqual(index.Columns, referencedColumns))
            {
                return true;
            }
        }

        return false;
    }

    private static void AuditTableTransitions(TableSnapshot oldTable, TableSnapshot newTable, List<ConstraintAuditFinding> findings)
    {
        Dictionary<string, ConstraintSnapshot> oldMap = oldTable.Constraints.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        Dictionary<string, ConstraintSnapshot> newMap = newTable.Constraints.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);

        foreach (ConstraintSnapshot oldConstraint in oldTable.Constraints)
        {
            if (!newMap.TryGetValue(oldConstraint.Name, out ConstraintSnapshot? newConstraint))
            {
                bool isPk = string.Equals(oldConstraint.Kind, "PRIMARY KEY", StringComparison.OrdinalIgnoreCase);
                findings.Add(new ConstraintAuditFinding(
                    isPk ? AuditStatus.Incompatible : AuditStatus.RequiresReview,
                    oldTable.FullName,
                    oldConstraint.Name,
                    oldConstraint.Kind,
                    isPk ? "PK_DROPPED" : "CONSTRAINT_DROPPED",
                    $"Constraint '{oldConstraint.Name}' ({oldConstraint.Kind}) was removed from '{oldTable.FullName}'."));
                continue;
            }

            CompareExistingConstraint(oldTable.FullName, oldConstraint, newConstraint, findings);
        }

        foreach (ConstraintSnapshot newConstraint in newTable.Constraints)
        {
            if (oldMap.ContainsKey(newConstraint.Name))
            {
                continue;
            }

            findings.Add(new ConstraintAuditFinding(
                AuditStatus.RequiresReview,
                newTable.FullName,
                newConstraint.Name,
                newConstraint.Kind,
                "CONSTRAINT_ADDED",
                $"New {newConstraint.Kind} constraint '{newConstraint.Name}' requires validation against existing rows in '{newTable.FullName}'."));
        }
    }

    private static void CompareExistingConstraint(
        string tableName,
        ConstraintSnapshot oldConstraint,
        ConstraintSnapshot newConstraint,
        List<ConstraintAuditFinding> findings)
    {
        bool kindChanged = !string.Equals(oldConstraint.Kind, newConstraint.Kind, StringComparison.OrdinalIgnoreCase);
        bool columnsChanged = !ColumnListsEqual(oldConstraint.Columns, newConstraint.Columns);
        bool targetChanged = !string.Equals(oldConstraint.ReferencedTable ?? string.Empty, newConstraint.ReferencedTable ?? string.Empty, StringComparison.OrdinalIgnoreCase)
            || !ColumnListsEqual(oldConstraint.ReferencedColumns ?? Array.Empty<string>(), newConstraint.ReferencedColumns ?? Array.Empty<string>());
        bool expressionChanged = !string.Equals(oldConstraint.Expression ?? string.Empty, newConstraint.Expression ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        bool deleteActionChanged = !string.Equals(oldConstraint.OnDeleteAction ?? string.Empty, newConstraint.OnDeleteAction ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        if (kindChanged || columnsChanged || targetChanged)
        {
            findings.Add(new ConstraintAuditFinding(
                AuditStatus.Incompatible,
                tableName,
                newConstraint.Name,
                newConstraint.Kind,
                "CONSTRAINT_DEFINITION_CHANGED",
                $"Constraint '{newConstraint.Name}' changed its kind, columns, or foreign key target."));
            return;
        }

        if (expressionChanged || deleteActionChanged)
        {
            findings.Add(new ConstraintAuditFinding(
                AuditStatus.RequiresReview,
                tableName,
                newConstraint.Name,
                newConstraint.Kind,
                "CONSTRAINT_RULE_MODIFIED",
                $"Constraint '{newConstraint.Name}' modified its check expression or ON DELETE behavior."));
            return;
        }

        findings.Add(new ConstraintAuditFinding(
            AuditStatus.Compatible,
            tableName,
            newConstraint.Name,
            newConstraint.Kind,
            "UNCHANGED",
            $"Constraint '{newConstraint.Name}' is unchanged and compatible."));
    }

    private static bool ColumnListsEqual(IReadOnlyList<string> left, IReadOnlyList<string> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (int i = 0; i < left.Count; i++)
        {
            if (!string.Equals(left[i].Trim(), right[i].Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }
}
