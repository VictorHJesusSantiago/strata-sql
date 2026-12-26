using System;
using System.Collections.Generic;
using Strata.Core.Catalog;
using Strata.Core.Engine;
using Strata.Core.Storage;

namespace Strata.Core.Constraints;

public enum CheckOperator
{
    GreaterThan,
    GreaterOrEqual,
    LessThan,
    LessOrEqual,
    NotEqual,
    Equal
}

public sealed record CheckConstraintRule(
    string Name,
    string ColumnName,
    CheckOperator Operator,
    long ThresholdInt);

public sealed record TableConstraintSet(
    IReadOnlySet<string> UniqueColumns,
    IReadOnlyList<CheckConstraintRule> CheckRules);

/// <summary>
/// Validador de restrições relacionais (NOT NULL, tipo de dado, PRIMARY KEY, UNIQUE e CHECK)
/// antes de aplicar mutações em disco.
/// </summary>
public sealed class ConstraintValidator
{
    private readonly Dictionary<string, TableConstraintSet> _tableRules = new(StringComparer.OrdinalIgnoreCase);

    public void RegisterRules(string tableName, TableConstraintSet rules)
    {
        if (string.IsNullOrWhiteSpace(tableName))
        {
            throw new StrataStorageException("ST1001", "Nome de tabela inválido para registro de restrições.");
        }
        _tableRules[tableName] = rules ?? throw new ArgumentNullException(nameof(rules));
    }

    public void ValidateInsert(
        TableSchema schema,
        IReadOnlyList<DbValue> newRow,
        IReadOnlyList<DbValue[]> existingRows)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(newRow);
        ArgumentNullException.ThrowIfNull(existingRows);

        if (newRow.Count != schema.Columns.Count)
        {
            throw new StrataStorageException("ST1002", $"Quantidade de valores ({newRow.Count}) diverge do esquema ({schema.Columns.Count}).");
        }

        for (int i = 0; i < schema.Columns.Count; i++)
        {
            ColumnDefinition col = schema.Columns[i];
            DbValue val = newRow[i];

            if (!col.IsNullable && val.IsNull)
            {
                throw new StrataStorageException("ST0202", $"Coluna '{col.Name}' viola restrição NOT NULL.");
            }
            if (!val.IsNull && val.Type != col.Type)
            {
                throw new StrataStorageException("ST0203", $"Coluna '{col.Name}' espera {col.Type}, recebido {val.Type}.");
            }

            if (col.IsPrimaryKey)
            {
                EnsureUniqueColumn(col.Name, i, val, existingRows, "PRIMARY KEY");
            }
        }

        if (_tableRules.TryGetValue(schema.Name, out TableConstraintSet? rules))
        {
            foreach (string uniqueCol in rules.UniqueColumns)
            {
                int colIdx = FindColumnIndex(schema, uniqueCol);
                if (colIdx >= 0 && !newRow[colIdx].IsNull)
                {
                    EnsureUniqueColumn(uniqueCol, colIdx, newRow[colIdx], existingRows, "UNIQUE");
                }
            }

            foreach (CheckConstraintRule check in rules.CheckRules)
            {
                int colIdx = FindColumnIndex(schema, check.ColumnName);
                if (colIdx >= 0 && !newRow[colIdx].IsNull && !EvaluateCheck(newRow[colIdx], check))
                {
                    throw new StrataStorageException(
                        "ST1004",
                        $"Restrição CHECK '{check.Name}' violada na coluna '{check.ColumnName}' (valor={newRow[colIdx].FormatDisplay()}).");
                }
            }
        }
    }

    private static void EnsureUniqueColumn(
        string colName,
        int colIdx,
        DbValue candidate,
        IReadOnlyList<DbValue[]> existingRows,
        string constraintLabel)
    {
        foreach (DbValue[] existing in existingRows)
        {
            if (colIdx < existing.Length && AreEqual(candidate, existing[colIdx]))
            {
                throw new StrataStorageException(
                    "ST1003",
                    $"Violação de {constraintLabel} na coluna '{colName}': valor duplicado '{candidate.FormatDisplay()}'.");
            }
        }
    }

    private static bool AreEqual(DbValue a, DbValue b)
    {
        if (a.IsNull || b.IsNull || a.Type != b.Type)
        {
            return false;
        }
        return a.Type switch
        {
            ColumnType.Int => a.IntValue == b.IntValue,
            ColumnType.Text => string.Equals(a.TextValue, b.TextValue, StringComparison.Ordinal),
            ColumnType.Bool => a.BoolValue == b.BoolValue,
            ColumnType.Real => Math.Abs(a.RealValue - b.RealValue) < 1e-12,
            _ => false
        };
    }

    private static bool EvaluateCheck(DbValue val, CheckConstraintRule rule)
    {
        if (val.Type != ColumnType.Int)
        {
            return true;
        }
        long v = val.IntValue;
        return rule.Operator switch
        {
            CheckOperator.GreaterThan => v > rule.ThresholdInt,
            CheckOperator.GreaterOrEqual => v >= rule.ThresholdInt,
            CheckOperator.LessThan => v < rule.ThresholdInt,
            CheckOperator.LessOrEqual => v <= rule.ThresholdInt,
            CheckOperator.Equal => v == rule.ThresholdInt,
            CheckOperator.NotEqual => v != rule.ThresholdInt,
            _ => false
        };
    }

    private static int FindColumnIndex(TableSchema schema, string colName)
    {
        for (int i = 0; i < schema.Columns.Count; i++)
        {
            if (string.Equals(schema.Columns[i].Name, colName, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }
        return -1;
    }
}
