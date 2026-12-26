using System.Collections.Generic;
using Strata.Core.Catalog;

namespace Strata.Core.Sql;

public abstract record SqlStatement;

public sealed record CreateTableColumnSpec(
    string Name,
    ColumnType Type,
    bool IsPrimaryKey,
    bool IsNullable,
    bool IsUnique);

public sealed record CreateTableStmt(
    string TableName,
    IReadOnlyList<CreateTableColumnSpec> Columns) : SqlStatement;

public sealed record InsertStmt(
    string TableName,
    IReadOnlyList<string>? Columns,
    IReadOnlyList<SqlExpr> Values) : SqlStatement;

public sealed record JoinClause(
    string TableName,
    SqlExpr OnCondition);

public sealed record OrderByItem(
    string ColumnName,
    bool Descending);

public sealed record SelectItem(
    SqlExpr Expression,
    string? Alias);

public sealed record SelectStmt(
    IReadOnlyList<SelectItem> Columns,
    string FromTable,
    IReadOnlyList<JoinClause> Joins,
    SqlExpr? WhereClause,
    IReadOnlyList<string> GroupByColumns,
    IReadOnlyList<OrderByItem> OrderBy,
    int? Limit) : SqlStatement;

public sealed record UpdateAssignment(string ColumnName, SqlExpr Value);

public sealed record UpdateStmt(
    string TableName,
    IReadOnlyList<UpdateAssignment> Assignments,
    SqlExpr? WhereClause) : SqlStatement;

public sealed record DeleteStmt(
    string TableName,
    SqlExpr? WhereClause) : SqlStatement;

public enum TransactionCommandKind
{
    Begin,
    Commit,
    Rollback
}

public sealed record TransactionStmt(TransactionCommandKind Kind) : SqlStatement;

public sealed record ExplainStmt(SqlStatement Inner) : SqlStatement;

public abstract record SqlExpr;

public sealed record LiteralExpr(object? Value, ColumnType? Type) : SqlExpr;

public sealed record ColumnRefExpr(string? TableAlias, string ColumnName) : SqlExpr;

public sealed record StarExpr() : SqlExpr;

public sealed record BinaryExpr(SqlExpr Left, string Operator, SqlExpr Right) : SqlExpr;

public sealed record AggregateExpr(string FunctionName, SqlExpr Argument) : SqlExpr;

public sealed record InSubqueryExpr(SqlExpr Left, SelectStmt Subquery) : SqlExpr;

/// <summary>
/// Formatador estrutural de AST SQL para inspeção e depuração legível.
/// </summary>
public static class SqlAstPrinter
{
    public static string Format(SqlStatement stmt) => stmt switch
    {
        ExplainStmt ex => $"EXPLAIN {Format(ex.Inner)}",
        TransactionStmt tx => tx.Kind.ToString().ToUpperInvariant() + ";",
        CreateTableStmt ct => FormatCreateTable(ct),
        InsertStmt ins => FormatInsert(ins),
        SelectStmt sel => FormatSelect(sel),
        UpdateStmt upd => FormatUpdate(upd),
        DeleteStmt del => FormatDelete(del),
        _ => stmt.ToString() ?? string.Empty
    };

    private static string FormatCreateTable(CreateTableStmt ct)
    {
        List<string> cols = new(ct.Columns.Count);
        foreach (CreateTableColumnSpec c in ct.Columns)
        {
            string flags = c.IsPrimaryKey ? " PRIMARY KEY" : (!c.IsNullable ? " NOT NULL" : string.Empty);
            string uniq = c.IsUnique ? " UNIQUE" : string.Empty;
            cols.Add($"{c.Name} {c.Type.ToString().ToUpperInvariant()}{flags}{uniq}");
        }
        return $"CREATE TABLE {ct.TableName} ({string.Join(", ", cols)});";
    }

    private static string FormatInsert(InsertStmt ins)
    {
        string colList = ins.Columns is null ? string.Empty : $" ({string.Join(", ", ins.Columns)})";
        List<string> vals = new(ins.Values.Count);
        foreach (SqlExpr v in ins.Values)
        {
            vals.Add(FormatExpr(v));
        }
        return $"INSERT INTO {ins.TableName}{colList} VALUES ({string.Join(", ", vals)});";
    }

    private static string FormatSelect(SelectStmt sel)
    {
        List<string> items = new(sel.Columns.Count);
        foreach (SelectItem item in sel.Columns)
        {
            items.Add(item.Alias is null ? FormatExpr(item.Expression) : $"{FormatExpr(item.Expression)} AS {item.Alias}");
        }
        string sql = $"SELECT {string.Join(", ", items)} FROM {sel.FromTable}";
        foreach (JoinClause j in sel.Joins)
        {
            sql += $" INNER JOIN {j.TableName} ON {FormatExpr(j.OnCondition)}";
        }
        if (sel.WhereClause is not null)
        {
            sql += $" WHERE {FormatExpr(sel.WhereClause)}";
        }
        if (sel.GroupByColumns.Count > 0)
        {
            sql += $" GROUP BY {string.Join(", ", sel.GroupByColumns)}";
        }
        if (sel.OrderBy.Count > 0)
        {
            List<string> ord = new(sel.OrderBy.Count);
            foreach (OrderByItem o in sel.OrderBy)
            {
                ord.Add(o.Descending ? $"{o.ColumnName} DESC" : $"{o.ColumnName} ASC");
            }
            sql += $" ORDER BY {string.Join(", ", ord)}";
        }
        if (sel.Limit.HasValue)
        {
            sql += $" LIMIT {sel.Limit.Value}";
        }
        return sql + ";";
    }

    private static string FormatUpdate(UpdateStmt upd)
    {
        List<string> assigns = new(upd.Assignments.Count);
        foreach (UpdateAssignment a in upd.Assignments)
        {
            assigns.Add($"{a.ColumnName} = {FormatExpr(a.Value)}");
        }
        string where = upd.WhereClause is null ? string.Empty : $" WHERE {FormatExpr(upd.WhereClause)}";
        return $"UPDATE {upd.TableName} SET {string.Join(", ", assigns)}{where};";
    }

    private static string FormatDelete(DeleteStmt del)
    {
        string where = del.WhereClause is null ? string.Empty : $" WHERE {FormatExpr(del.WhereClause)}";
        return $"DELETE FROM {del.TableName}{where};";
    }

    public static string FormatExpr(SqlExpr expr) => expr switch
    {
        StarExpr => "*",
        LiteralExpr lit => lit.Value is null ? "NULL" : (lit.Type == ColumnType.Text ? $"'{lit.Value}'" : lit.Value.ToString() ?? "NULL"),
        ColumnRefExpr col => col.TableAlias is null ? col.ColumnName : $"{col.TableAlias}.{col.ColumnName}",
        AggregateExpr agg => $"{agg.FunctionName}({FormatExpr(agg.Argument)})",
        BinaryExpr bin => $"({FormatExpr(bin.Left)} {bin.Operator} {FormatExpr(bin.Right)})",
        InSubqueryExpr sub => $"{FormatExpr(sub.Left)} IN ({FormatSelect(sub.Subquery).TrimEnd(';')})",
        _ => expr.ToString() ?? string.Empty
    };
}
