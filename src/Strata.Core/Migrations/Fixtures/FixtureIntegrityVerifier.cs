using System;
using System.Collections.Generic;

namespace Strata.Core.Migrations.Fixtures;

public sealed record IntegrityViolation(
    string Code,
    string TableName,
    string? ColumnName,
    int? RowIndex,
    string Message);

public sealed class IntegrityVerificationReport
{
    public IntegrityVerificationReport(
        IReadOnlyList<IntegrityViolation> violations,
        IReadOnlyDictionary<string, int> tableRowCounts,
        int checkedForeignKeys,
        string computedDigest)
    {
        ArgumentNullException.ThrowIfNull(violations);
        ArgumentNullException.ThrowIfNull(tableRowCounts);
        ArgumentException.ThrowIfNullOrWhiteSpace(computedDigest);

        Violations = violations;
        TableRowCounts = tableRowCounts;
        CheckedForeignKeys = checkedForeignKeys;
        ComputedDigest = computedDigest;
    }

    public bool IsValid => Violations.Count == 0;

    public IReadOnlyList<IntegrityViolation> Violations { get; }

    public IReadOnlyDictionary<string, int> TableRowCounts { get; }

    public int CheckedForeignKeys { get; }

    public string ComputedDigest { get; }
}

public sealed class FixtureIntegrityVerifier
{
    private readonly SnapshotFixtureExporter _exporter = new();

    public IntegrityVerificationReport Verify(FixtureDataset dataset, string? expectedDigest = null)
    {
        ArgumentNullException.ThrowIfNull(dataset);
        List<IntegrityViolation> violations = [];
        Dictionary<string, int> rowCounts = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> seenTables = new(StringComparer.OrdinalIgnoreCase);

        foreach (FixtureTableData table in dataset.Tables)
        {
            if (!seenTables.Add(table.TableName))
            {
                violations.Add(new IntegrityViolation(
                    "DUPLICATE_TABLE",
                    table.TableName,
                    null,
                    null,
                    $"Table '{table.TableName}' appears more than once in dataset."));
                continue;
            }

            rowCounts[table.TableName] = table.Rows.Count;
            VerifyTableStructureAndConstraints(table, violations);
        }

        int checkedFks = 0;
        foreach (FixtureForeignKeySpec fk in dataset.ForeignKeys)
        {
            checkedFks++;
            VerifyForeignKey(dataset, fk, violations);
        }

        string computedDigest = _exporter.ComputeCanonicalDigest(dataset);
        if (expectedDigest is not null && !string.Equals(expectedDigest, computedDigest, StringComparison.OrdinalIgnoreCase))
        {
            violations.Add(new IntegrityViolation(
                "DIGEST_MISMATCH",
                "<dataset>",
                null,
                null,
                $"Expected digest '{expectedDigest}', but computed '{computedDigest}'."));
        }

        return new IntegrityVerificationReport(violations, rowCounts, checkedFks, computedDigest);
    }

    public bool HasOrphanReferences(FixtureDataset dataset)
    {
        ArgumentNullException.ThrowIfNull(dataset);
        IntegrityVerificationReport report = Verify(dataset);
        foreach (IntegrityViolation violation in report.Violations)
        {
            if (violation.Code == "ORPHAN_FK")
            {
                return true;
            }
        }

        return false;
    }

    private static void VerifyTableStructureAndConstraints(FixtureTableData table, List<IntegrityViolation> violations)
    {
        HashSet<string> seenColumns = new(StringComparer.OrdinalIgnoreCase);
        List<int> primaryKeyIndices = [];

        for (int colIndex = 0; colIndex < table.Columns.Count; colIndex++)
        {
            FixtureColumnSpec col = table.Columns[colIndex];
            if (!seenColumns.Add(col.Name))
            {
                violations.Add(new IntegrityViolation(
                    "DUPLICATE_COLUMN",
                    table.TableName,
                    col.Name,
                    null,
                    $"Duplicate column '{col.Name}' in table '{table.TableName}'."));
            }

            if (col.IsPrimaryKey)
            {
                primaryKeyIndices.Add(colIndex);
            }
        }

        HashSet<object> primaryKeyValues = [];
        for (int rowIndex = 0; rowIndex < table.Rows.Count; rowIndex++)
        {
            object?[] row = table.Rows[rowIndex];
            if (row.Length != table.Columns.Count)
            {
                violations.Add(new IntegrityViolation(
                    "ROW_WIDTH_MISMATCH",
                    table.TableName,
                    null,
                    rowIndex,
                    $"Expected {table.Columns.Count} columns in row {rowIndex}, found {row.Length}."));
                continue;
            }

            for (int colIndex = 0; colIndex < table.Columns.Count; colIndex++)
            {
                FixtureColumnSpec col = table.Columns[colIndex];
                object? value = row[colIndex];
                if (value is null)
                {
                    if (!col.IsNullable || col.IsPrimaryKey)
                    {
                        violations.Add(new IntegrityViolation(
                            "NULL_CONSTRAINT",
                            table.TableName,
                            col.Name,
                            rowIndex,
                            $"Null value found in non-nullable column '{table.TableName}.{col.Name}'."));
                    }

                    continue;
                }

                if (col.Kind != FixtureColumnKind.ForeignKey && !IsCompatibleValue(col.Kind, value))
                {
                    violations.Add(new IntegrityViolation(
                        "TYPE_MISMATCH",
                        table.TableName,
                        col.Name,
                        rowIndex,
                        $"Value '{value.GetType().Name}' is incompatible with column kind '{col.Kind}'."));
                }
            }

            if (primaryKeyIndices.Count == 1)
            {
                object? pkVal = row[primaryKeyIndices[0]];
                if (pkVal is not null && !primaryKeyValues.Add(pkVal))
                {
                    violations.Add(new IntegrityViolation(
                        "DUPLICATE_PK",
                        table.TableName,
                        table.Columns[primaryKeyIndices[0]].Name,
                        rowIndex,
                        $"Duplicate primary key value '{pkVal}' in table '{table.TableName}'."));
                }
            }
        }
    }

    private static void VerifyForeignKey(
        FixtureDataset dataset,
        FixtureForeignKeySpec fk,
        List<IntegrityViolation> violations)
    {
        FixtureTableData? child = dataset.GetTable(fk.ChildTable);
        FixtureTableData? parent = dataset.GetTable(fk.ParentTable);
        if (child is null || parent is null)
        {
            violations.Add(new IntegrityViolation(
                "MISSING_FK_TABLE",
                fk.ChildTable,
                fk.ChildColumn,
                null,
                $"Foreign key references missing table '{(child is null ? fk.ChildTable : fk.ParentTable)}'."));
            return;
        }

        int childCol = child.FindColumnIndex(fk.ChildColumn);
        int parentCol = parent.FindColumnIndex(fk.ParentColumn);
        if (childCol < 0 || parentCol < 0)
        {
            violations.Add(new IntegrityViolation(
                "MISSING_FK_COLUMN",
                fk.ChildTable,
                fk.ChildColumn,
                null,
                $"Foreign key references missing column in '{fk.ChildTable}.{fk.ChildColumn}' -> '{fk.ParentTable}.{fk.ParentColumn}'."));
            return;
        }

        HashSet<object> parentKeys = [];
        foreach (object?[] parentRow in parent.Rows)
        {
            if (parentCol < parentRow.Length && parentRow[parentCol] is object key)
            {
                parentKeys.Add(key);
            }
        }

        for (int rowIndex = 0; rowIndex < child.Rows.Count; rowIndex++)
        {
            object?[] childRow = child.Rows[rowIndex];
            if (childCol >= childRow.Length)
            {
                continue;
            }

            object? fkValue = childRow[childCol];
            if (fkValue is not null && !parentKeys.Contains(fkValue))
            {
                violations.Add(new IntegrityViolation(
                    "ORPHAN_FK",
                    fk.ChildTable,
                    fk.ChildColumn,
                    rowIndex,
                    $"Value '{fkValue}' does not exist in parent '{fk.ParentTable}.{fk.ParentColumn}'."));
            }
        }
    }

    private static bool IsCompatibleValue(FixtureColumnKind kind, object value)
    {
        return kind switch
        {
            FixtureColumnKind.Int64 => value is long or int,
            FixtureColumnKind.String => value is string,
            FixtureColumnKind.Email => value is string,
            FixtureColumnKind.Decimal => value is decimal,
            FixtureColumnKind.Boolean => value is bool,
            FixtureColumnKind.DateTimeOffset => value is DateTimeOffset,
            FixtureColumnKind.Bytes => value is byte[],
            FixtureColumnKind.ForeignKey => true,
            _ => false
        };
    }
}
