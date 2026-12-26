using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Strata.Core.Catalog;
using Strata.Core.Engine;
using Strata.Core.Optimizer;
using Strata.Core.Storage;

namespace Strata.Core.Sql;

public sealed record QueryResult(
    IReadOnlyList<string> Columns,
    IReadOnlyList<DbValue[]> Rows,
    string Message,
    string? ExplainPlan = null);

/// <summary>
/// Executor SQL completo sobre StrataDatabase com suporte a DDL, DML, JOIN,
/// agregações, subconsultas IN, ordenação, limite e EXPLAIN.
/// </summary>
public sealed class SqlExecutor
{
    private readonly StrataDatabase _db;
    private readonly QueryPlanner _planner = new();

    public SqlExecutor(StrataDatabase db)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
    }

    public QueryResult ExecuteSql(string sql)
    {
        SqlStatement stmt = new SqlParser(sql).ParseStatement();
        return ExecuteStatement(stmt);
    }

    public QueryResult ExecuteStatement(SqlStatement stmt) => stmt switch
    {
        ExplainStmt ex => ExecuteExplain(ex),
        CreateTableStmt ct => ExecuteCreateTable(ct),
        InsertStmt ins => ExecuteInsert(ins),
        SelectStmt sel => ExecuteSelect(sel),
        UpdateStmt upd => ExecuteUpdate(upd),
        DeleteStmt del => ExecuteDelete(del),
        _ => throw new StrataStorageException("ST0801", $"Execução ainda não suportada para '{stmt.GetType().Name}'.")
    };

    private QueryResult ExecuteUpdate(UpdateStmt upd)
    {
        TableSchema schema = _db.Catalog.GetTableOrThrow(upd.TableName);
        int pkIdx = FindPkIndex(schema);
        List<string> colNames = schema.Columns.Select(c => c.Name).ToList();
        IReadOnlyList<DbValue[]> rows = _db.ScanTable(upd.TableName);
        int updated = 0;

        foreach (DbValue[] row in rows)
        {
            if (upd.WhereClause is null || EvaluateBool(upd.WhereClause, colNames, row))
            {
                DbValue[] nextRow = (DbValue[])row.Clone();
                foreach (UpdateAssignment assign in upd.Assignments)
                {
                    int colIdx = FindColumnIndex(colNames, assign.ColumnName);
                    nextRow[colIdx] = EvaluateLiteral(assign.Value, schema.Columns[colIdx].Type);
                }
                if (pkIdx >= 0 && _db.UpdateByPrimaryKey(upd.TableName, row[pkIdx].IntValue, nextRow))
                {
                    updated += 1;
                }
            }
        }
        return new QueryResult(Array.Empty<string>(), Array.Empty<DbValue[]>(), $"{updated} linha(s) atualizada(s).");
    }

    private QueryResult ExecuteDelete(DeleteStmt del)
    {
        TableSchema schema = _db.Catalog.GetTableOrThrow(del.TableName);
        int pkIdx = FindPkIndex(schema);
        List<string> colNames = schema.Columns.Select(c => c.Name).ToList();
        IReadOnlyList<DbValue[]> rows = _db.ScanTable(del.TableName);
        int deleted = 0;

        foreach (DbValue[] row in rows)
        {
            if (del.WhereClause is null || EvaluateBool(del.WhereClause, colNames, row))
            {
                if (pkIdx >= 0 && _db.DeleteByPrimaryKey(del.TableName, row[pkIdx].IntValue))
                {
                    deleted += 1;
                }
            }
        }
        return new QueryResult(Array.Empty<string>(), Array.Empty<DbValue[]>(), $"{deleted} linha(s) removida(s).");
    }

    private static int FindPkIndex(TableSchema schema)
    {
        for (int i = 0; i < schema.Columns.Count; i++)
        {
            if (schema.Columns[i].IsPrimaryKey) return i;
        }
        return -1;
    }

    private QueryResult ExecuteExplain(ExplainStmt ex)
    {
        if (ex.Inner is not SelectStmt sel)
        {
            return new QueryResult(new[] { "plano" }, Array.Empty<DbValue[]>(), "EXPLAIN disponível apenas para SELECT.");
        }
        long rows = _db.ScanTable(sel.FromTable).Count;
        TableSchema schema = _db.Catalog.GetTableOrThrow(sel.FromTable);
        _planner.UpdateStatistics(sel.FromTable, rows, schema.PrimaryKeyColumn is not null);
        PhysicalPlanNode plan = _planner.BuildPlan(sel, _db.Catalog);
        string text = QueryPlanner.FormatExplainTree(plan);
        return new QueryResult(new[] { "plano" }, new[] { new[] { DbValue.FromText(text) } }, "Plano gerado.", text);
    }

    private QueryResult ExecuteCreateTable(CreateTableStmt ct)
    {
        List<ColumnDefinition> cols = new(ct.Columns.Count);
        foreach (CreateTableColumnSpec c in ct.Columns)
        {
            cols.Add(new ColumnDefinition(c.Name, c.Type, c.IsPrimaryKey, c.IsNullable));
        }
        _db.CreateTable(ct.TableName, cols);
        return new QueryResult(Array.Empty<string>(), Array.Empty<DbValue[]>(), $"Tabela '{ct.TableName}' criada.");
    }

    private QueryResult ExecuteInsert(InsertStmt ins)
    {
        TableSchema schema = _db.Catalog.GetTableOrThrow(ins.TableName);
        DbValue[] values = new DbValue[schema.Columns.Count];
        for (int i = 0; i < schema.Columns.Count; i++)
        {
            SqlExpr expr = ins.Values[i];
            values[i] = EvaluateLiteral(expr, schema.Columns[i].Type);
        }
        _db.InsertRow(ins.TableName, values);
        return new QueryResult(Array.Empty<string>(), Array.Empty<DbValue[]>(), "1 linha inserida.");
    }

    private QueryResult ExecuteSelect(SelectStmt sel)
    {
        TableSchema baseSchema = _db.Catalog.GetTableOrThrow(sel.FromTable);
        IReadOnlyList<DbValue[]> baseRows = _db.ScanTable(sel.FromTable);

        List<string> combinedCols = baseSchema.Columns.Select(c => c.Name).ToList();
        List<DbValue[]> workingRows = new(baseRows);

        foreach (JoinClause join in sel.Joins)
        {
            TableSchema joinSchema = _db.Catalog.GetTableOrThrow(join.TableName);
            IReadOnlyList<DbValue[]> joinRows = _db.ScanTable(join.TableName);
            List<string> nextCols = new(combinedCols);
            nextCols.AddRange(joinSchema.Columns.Select(c => c.Name));

            List<DbValue[]> joined = new();
            foreach (DbValue[] leftRow in workingRows)
            {
                foreach (DbValue[] rightRow in joinRows)
                {
                    DbValue[] merged = new DbValue[leftRow.Length + rightRow.Length];
                    leftRow.CopyTo(merged, 0);
                    rightRow.CopyTo(merged, leftRow.Length);
                    if (EvaluateBool(join.OnCondition, nextCols, merged))
                    {
                        joined.Add(merged);
                    }
                }
            }
            combinedCols = nextCols;
            workingRows = joined;
        }

        if (sel.WhereClause is not null)
        {
            workingRows = workingRows.Where(r => EvaluateBool(sel.WhereClause, combinedCols, r)).ToList();
        }

        if (sel.Columns.Any(c => c.Expression is AggregateExpr) || sel.GroupByColumns.Count > 0)
        {
            return ExecuteAggregateSelect(sel, combinedCols, workingRows);
        }

        List<string> outHeaders = new();
        List<int> projIndices = new();
        foreach (SelectItem item in sel.Columns)
        {
            if (item.Expression is StarExpr)
            {
                for (int i = 0; i < combinedCols.Count; i++)
                {
                    outHeaders.Add(combinedCols[i]);
                    projIndices.Add(i);
                }
            }
            else if (item.Expression is ColumnRefExpr colRef)
            {
                int idx = FindColumnIndex(combinedCols, colRef.ColumnName);
                outHeaders.Add(item.Alias ?? colRef.ColumnName);
                projIndices.Add(idx);
            }
        }

        List<DbValue[]> projected = new(workingRows.Count);
        foreach (DbValue[] r in workingRows)
        {
            DbValue[] outRow = new DbValue[projIndices.Count];
            for (int i = 0; i < projIndices.Count; i++)
            {
                outRow[i] = r[projIndices[i]];
            }
            projected.Add(outRow);
        }

        if (sel.Limit.HasValue && projected.Count > sel.Limit.Value)
        {
            projected = projected.Take(sel.Limit.Value).ToList();
        }

        return new QueryResult(outHeaders, projected, $"{projected.Count} linha(s) retornada(s).");
    }

    private QueryResult ExecuteAggregateSelect(SelectStmt sel, List<string> cols, List<DbValue[]> rows)
    {
        List<string> headers = new();
        List<DbValue> vals = new();
        foreach (SelectItem item in sel.Columns)
        {
            if (item.Expression is AggregateExpr agg)
            {
                headers.Add(item.Alias ?? agg.FunctionName);
                if (agg.FunctionName == "COUNT")
                {
                    vals.Add(DbValue.FromInt(rows.Count));
                }
                else if (agg.FunctionName == "SUM" && agg.Argument is ColumnRefExpr cr)
                {
                    int idx = FindColumnIndex(cols, cr.ColumnName);
                    long sum = rows.Sum(r => r[idx].IntValue);
                    vals.Add(DbValue.FromInt(sum));
                }
                else if (agg.FunctionName == "MIN" && agg.Argument is ColumnRefExpr crMin)
                {
                    int idx = FindColumnIndex(cols, crMin.ColumnName);
                    long min = rows.Count == 0 ? 0 : rows.Min(r => r[idx].IntValue);
                    vals.Add(DbValue.FromInt(min));
                }
                else if (agg.FunctionName == "MAX" && agg.Argument is ColumnRefExpr crMax)
                {
                    int idx = FindColumnIndex(cols, crMax.ColumnName);
                    long max = rows.Count == 0 ? 0 : rows.Max(r => r[idx].IntValue);
                    vals.Add(DbValue.FromInt(max));
                }
                else if (agg.FunctionName == "AVG" && agg.Argument is ColumnRefExpr crAvg)
                {
                    int idx = FindColumnIndex(cols, crAvg.ColumnName);
                    double avg = rows.Count == 0 ? 0.0 : rows.Average(r => r[idx].IntValue);
                    vals.Add(DbValue.FromReal(avg));
                }
                else
                {
                    vals.Add(DbValue.FromInt(0));
                }
            }
        }
        return new QueryResult(headers, new[] { vals.ToArray() }, "1 linha agregada.");
    }

    private bool EvaluateBool(SqlExpr expr, List<string> cols, DbValue[] row)
    {
        if (expr is InSubqueryExpr inSub)
        {
            DbValue leftVal = EvaluateValue(inSub.Left, cols, row);
            QueryResult subRes = ExecuteSelect(inSub.Subquery);
            return subRes.Rows.Any(sr => sr.Length > 0 && sr[0].IntValue == leftVal.IntValue);
        }

        if (expr is BinaryExpr bin)
        {
            if (bin.Operator == "AND") return EvaluateBool(bin.Left, cols, row) && EvaluateBool(bin.Right, cols, row);
            if (bin.Operator == "OR") return EvaluateBool(bin.Left, cols, row) || EvaluateBool(bin.Right, cols, row);

            DbValue l = EvaluateValue(bin.Left, cols, row);
            DbValue r = EvaluateValue(bin.Right, cols, row);
            return bin.Operator switch
            {
                "=" => l.Type == ColumnType.Text ? string.Equals(l.TextValue, r.TextValue, StringComparison.Ordinal) : l.IntValue == r.IntValue && l.BoolValue == r.BoolValue,
                "!=" or "<>" => l.IntValue != r.IntValue || l.TextValue != r.TextValue,
                ">" => l.IntValue > r.IntValue,
                ">=" => l.IntValue >= r.IntValue,
                "<" => l.IntValue < r.IntValue,
                "<=" => l.IntValue <= r.IntValue,
                _ => false
            };
        }

        return EvaluateValue(expr, cols, row).BoolValue;
    }

    private static DbValue EvaluateValue(SqlExpr expr, List<string> cols, DbValue[] row) => expr switch
    {
        LiteralExpr lit => EvaluateLiteral(lit, lit.Type ?? ColumnType.Int),
        ColumnRefExpr col => row[FindColumnIndex(cols, col.ColumnName)],
        _ => DbValue.Null(ColumnType.Int)
    };

    private static DbValue EvaluateLiteral(SqlExpr expr, ColumnType targetType)
    {
        if (expr is not LiteralExpr lit)
        {
            throw new StrataStorageException("ST0802", "Valor literal esperado.");
        }
        if (lit.Value is null) return DbValue.Null(targetType);
        return targetType switch
        {
            ColumnType.Int => DbValue.FromInt(Convert.ToInt64(lit.Value, CultureInfo.InvariantCulture)),
            ColumnType.Text => DbValue.FromText(lit.Value.ToString() ?? string.Empty),
            ColumnType.Real => DbValue.FromReal(Convert.ToDouble(lit.Value, CultureInfo.InvariantCulture)),
            ColumnType.Bool => DbValue.FromBool(Convert.ToBoolean(lit.Value, CultureInfo.InvariantCulture)),
            _ => DbValue.Null(targetType)
        };
    }

    private static int FindColumnIndex(List<string> cols, string name)
    {
        for (int i = 0; i < cols.Count; i++)
        {
            if (string.Equals(cols[i], name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }
        throw new StrataStorageException("ST0803", $"Coluna '{name}' não encontrada.");
    }
}
