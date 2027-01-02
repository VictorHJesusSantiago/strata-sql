using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Sql.ForeignKeys;

public enum AlterColumnLockLevel
{
    MetadataOnly,
    SharedWrite,
    AccessExclusive
}

public enum AlterActionKind
{
    AddColumn,
    DropColumn,
    RenameColumn,
    SetNotNull,
    DropNotNull,
    SetDefault,
    DropDefault
}

public sealed record TableColumnSchema(
    string Name,
    string DataType,
    int Ordinal,
    bool IsNullable,
    string? DefaultExpression,
    bool IsPrimaryKey);

public sealed record TableSchemaSnapshot(
    string TableName,
    IReadOnlyList<TableColumnSchema> Columns,
    IReadOnlyList<string> IndexedColumns,
    IReadOnlyList<string> ForeignKeyColumns,
    IReadOnlyList<string> ReferencedByTables);

public sealed record AlterColumnOperation(
    AlterActionKind Kind,
    string ColumnName,
    string? DataType = null,
    bool IsNullable = true,
    string? DefaultExpression = null,
    string? NewColumnName = null,
    bool Cascade = false);

public sealed record PlannedAlterStep(
    AlterActionKind Kind,
    string ColumnName,
    AlterColumnLockLevel LockLevel,
    bool RequiresTableRewrite,
    bool RequiresBackfill,
    string Description);

public sealed record AlterTablePlan(
    string TableName,
    IReadOnlyList<PlannedAlterStep> Steps,
    IReadOnlyList<TableColumnSchema> ResultingColumns,
    AlterColumnLockLevel HighestLockLevel,
    bool RequiresTableRewrite,
    IReadOnlyList<string> DroppedDependencies);

public sealed class AlterTableAddDropPlanner
{
    private static readonly string[] VolatileTokens =
    {
        "RANDOM(",
        "UUID(",
        "GEN_RANDOM_UUID(",
        "NOW(",
        "CURRENT_TIMESTAMP",
        "NEXTVAL("
    };

    public AlterTablePlan Plan(TableSchemaSnapshot current, IReadOnlyList<AlterColumnOperation> operations)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(operations);

        if (string.IsNullOrWhiteSpace(current.TableName))
        {
            throw new ArgumentException("Table name cannot be null or whitespace.", nameof(current));
        }

        if (operations.Count == 0)
        {
            throw new ArgumentException("At least one ALTER operation is required.", nameof(operations));
        }

        List<TableColumnSchema> columns = current.Columns
            .OrderBy(static c => c.Ordinal)
            .ToList();
        HashSet<string> indexed = new(current.IndexedColumns, StringComparer.OrdinalIgnoreCase);
        HashSet<string> fkColumns = new(current.ForeignKeyColumns, StringComparer.OrdinalIgnoreCase);
        List<PlannedAlterStep> steps = new(operations.Count);
        List<string> droppedDependencies = new();

        AlterColumnLockLevel highestLock = AlterColumnLockLevel.MetadataOnly;
        bool requiresRewrite = false;

        foreach (AlterColumnOperation op in operations)
        {
            if (string.IsNullOrWhiteSpace(op.ColumnName))
            {
                throw new ArgumentException("Operation column name cannot be null or whitespace.", nameof(operations));
            }

            PlannedAlterStep step = op.Kind switch
            {
                AlterActionKind.AddColumn => ApplyAddColumn(columns, op),
                AlterActionKind.DropColumn => ApplyDropColumn(columns, indexed, fkColumns, current.ReferencedByTables, op, droppedDependencies),
                AlterActionKind.RenameColumn => ApplyRenameColumn(columns, indexed, fkColumns, op),
                AlterActionKind.SetNotNull => ApplySetNotNull(columns, op),
                AlterActionKind.DropNotNull => ApplyDropNotNull(columns, op),
                AlterActionKind.SetDefault => ApplySetDefault(columns, op),
                AlterActionKind.DropDefault => ApplyDropDefault(columns, op),
                _ => throw new ArgumentOutOfRangeException(nameof(operations), op.Kind, "Unsupported ALTER action kind.")
            };

            steps.Add(step);
            if (step.LockLevel > highestLock)
            {
                highestLock = step.LockLevel;
            }

            if (step.RequiresTableRewrite)
            {
                requiresRewrite = true;
            }
        }

        List<TableColumnSchema> reindexed = new(columns.Count);
        for (int i = 0; i < columns.Count; i++)
        {
            reindexed.Add(columns[i] with { Ordinal = i });
        }

        return new AlterTablePlan(
            current.TableName,
            steps,
            reindexed,
            highestLock,
            requiresRewrite,
            droppedDependencies);
    }

    public static bool CanExecuteOnline(AlterTablePlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return !plan.RequiresTableRewrite && plan.HighestLockLevel != AlterColumnLockLevel.AccessExclusive;
    }

    private static PlannedAlterStep ApplyAddColumn(List<TableColumnSchema> columns, AlterColumnOperation op)
    {
        if (FindColumnIndex(columns, op.ColumnName) >= 0)
        {
            throw new InvalidOperationException($"Column '{op.ColumnName}' already exists.");
        }

        if (string.IsNullOrWhiteSpace(op.DataType))
        {
            throw new ArgumentException($"ADD COLUMN '{op.ColumnName}' requires a data type.");
        }

        bool hasDefault = !string.IsNullOrWhiteSpace(op.DefaultExpression);
        if (!op.IsNullable && !hasDefault)
        {
            throw new InvalidOperationException(
                $"Cannot add NOT NULL column '{op.ColumnName}' without a DEFAULT expression.");
        }

        bool volatileDefault = hasDefault && IsVolatileDefault(op.DefaultExpression);
        bool rewrite = volatileDefault;
        AlterColumnLockLevel lockLevel = volatileDefault
            ? AlterColumnLockLevel.AccessExclusive
            : AlterColumnLockLevel.MetadataOnly;

        columns.Add(new TableColumnSchema(
            op.ColumnName,
            op.DataType,
            columns.Count,
            op.IsNullable,
            op.DefaultExpression,
            false));

        string desc = hasDefault
            ? (volatileDefault
                ? $"Add column '{op.ColumnName}' with volatile default requiring rewrite."
                : $"Add column '{op.ColumnName}' with constant default (metadata-only backfill).")
            : $"Add nullable column '{op.ColumnName}' as metadata-only change.";

        return new PlannedAlterStep(AlterActionKind.AddColumn, op.ColumnName, lockLevel, rewrite, hasDefault, desc);
    }

    private static PlannedAlterStep ApplyDropColumn(
        List<TableColumnSchema> columns,
        HashSet<string> indexed,
        HashSet<string> fkColumns,
        IReadOnlyList<string> referencedByTables,
        AlterColumnOperation op,
        List<string> droppedDependencies)
    {
        int index = RequireColumnIndex(columns, op.ColumnName);
        if (columns.Count == 1)
        {
            throw new InvalidOperationException($"Cannot drop the last remaining column '{op.ColumnName}'.");
        }

        TableColumnSchema target = columns[index];
        List<string> blockers = new();

        if (target.IsPrimaryKey)
        {
            blockers.Add($"PRIMARY KEY({target.Name})");
            if (referencedByTables.Count > 0)
            {
                blockers.AddRange(referencedByTables.Select(static t => $"REFERENCED_BY({t})"));
            }
        }

        if (indexed.Contains(target.Name))
        {
            blockers.Add($"INDEX({target.Name})");
        }

        if (fkColumns.Contains(target.Name))
        {
            blockers.Add($"FOREIGN_KEY({target.Name})");
        }

        if (blockers.Count > 0 && !op.Cascade)
        {
            throw new InvalidOperationException(
                $"Cannot drop column '{op.ColumnName}' due to dependencies: {string.Join(", ", blockers)}. Use CASCADE to drop.");
        }

        droppedDependencies.AddRange(blockers);
        indexed.Remove(target.Name);
        fkColumns.Remove(target.Name);
        columns.RemoveAt(index);

        AlterColumnLockLevel lockLevel = blockers.Count > 0
            ? AlterColumnLockLevel.AccessExclusive
            : AlterColumnLockLevel.SharedWrite;

        return new PlannedAlterStep(
            AlterActionKind.DropColumn,
            op.ColumnName,
            lockLevel,
            false,
            false,
            blockers.Count > 0
                ? $"Drop column '{op.ColumnName}' with CASCADE ({blockers.Count} dependencies)."
                : $"Mark column '{op.ColumnName}' dropped.");
    }

    private static PlannedAlterStep ApplyRenameColumn(
        List<TableColumnSchema> columns,
        HashSet<string> indexed,
        HashSet<string> fkColumns,
        AlterColumnOperation op)
    {
        int index = RequireColumnIndex(columns, op.ColumnName);
        if (string.IsNullOrWhiteSpace(op.NewColumnName))
        {
            throw new ArgumentException($"RENAME COLUMN '{op.ColumnName}' requires a new column name.");
        }

        if (FindColumnIndex(columns, op.NewColumnName) >= 0)
        {
            throw new InvalidOperationException($"Target column name '{op.NewColumnName}' already exists.");
        }

        TableColumnSchema target = columns[index];
        columns[index] = target with { Name = op.NewColumnName };

        if (indexed.Remove(target.Name))
        {
            indexed.Add(op.NewColumnName);
        }

        if (fkColumns.Remove(target.Name))
        {
            fkColumns.Add(op.NewColumnName);
        }

        return new PlannedAlterStep(
            AlterActionKind.RenameColumn,
            op.ColumnName,
            AlterColumnLockLevel.MetadataOnly,
            false,
            false,
            $"Rename column '{op.ColumnName}' to '{op.NewColumnName}'.");
    }

    private static PlannedAlterStep ApplySetNotNull(List<TableColumnSchema> columns, AlterColumnOperation op)
    {
        int index = RequireColumnIndex(columns, op.ColumnName);
        TableColumnSchema target = columns[index];
        if (!target.IsNullable)
        {
            return new PlannedAlterStep(
                AlterActionKind.SetNotNull,
                op.ColumnName,
                AlterColumnLockLevel.MetadataOnly,
                false,
                false,
                $"Column '{op.ColumnName}' is already NOT NULL (no-op).");
        }

        columns[index] = target with { IsNullable = false };
        return new PlannedAlterStep(
            AlterActionKind.SetNotNull,
            op.ColumnName,
            AlterColumnLockLevel.SharedWrite,
            false,
            false,
            $"Validate existing rows and mark '{op.ColumnName}' NOT NULL.");
    }

    private static PlannedAlterStep ApplyDropNotNull(List<TableColumnSchema> columns, AlterColumnOperation op)
    {
        int index = RequireColumnIndex(columns, op.ColumnName);
        TableColumnSchema target = columns[index];
        if (target.IsPrimaryKey)
        {
            throw new InvalidOperationException($"Cannot drop NOT NULL constraint on primary key column '{op.ColumnName}'.");
        }

        columns[index] = target with { IsNullable = true };
        return new PlannedAlterStep(
            AlterActionKind.DropNotNull,
            op.ColumnName,
            AlterColumnLockLevel.MetadataOnly,
            false,
            false,
            $"Allow NULL values in column '{op.ColumnName}'.");
    }

    private static PlannedAlterStep ApplySetDefault(List<TableColumnSchema> columns, AlterColumnOperation op)
    {
        int index = RequireColumnIndex(columns, op.ColumnName);
        if (string.IsNullOrWhiteSpace(op.DefaultExpression))
        {
            throw new ArgumentException($"SET DEFAULT for column '{op.ColumnName}' requires a default expression.");
        }

        columns[index] = columns[index] with { DefaultExpression = op.DefaultExpression };
        return new PlannedAlterStep(
            AlterActionKind.SetDefault,
            op.ColumnName,
            AlterColumnLockLevel.MetadataOnly,
            false,
            false,
            $"Set default expression for column '{op.ColumnName}'.");
    }

    private static PlannedAlterStep ApplyDropDefault(List<TableColumnSchema> columns, AlterColumnOperation op)
    {
        int index = RequireColumnIndex(columns, op.ColumnName);
        columns[index] = columns[index] with { DefaultExpression = null };
        return new PlannedAlterStep(
            AlterActionKind.DropDefault,
            op.ColumnName,
            AlterColumnLockLevel.MetadataOnly,
            false,
            false,
            $"Drop default expression from column '{op.ColumnName}'.");
    }

    private static int FindColumnIndex(List<TableColumnSchema> columns, string name)
    {
        for (int i = 0; i < columns.Count; i++)
        {
            if (string.Equals(columns[i].Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    private static int RequireColumnIndex(List<TableColumnSchema> columns, string name)
    {
        int index = FindColumnIndex(columns, name);
        if (index < 0)
        {
            throw new KeyNotFoundException($"Column '{name}' does not exist in table.");
        }

        return index;
    }

    private static bool IsVolatileDefault(string? expression)
    {
        if (string.IsNullOrWhiteSpace(expression))
        {
            return false;
        }

        string upper = expression.ToUpperInvariant();
        foreach (string token in VolatileTokens)
        {
            if (upper.Contains(token, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
