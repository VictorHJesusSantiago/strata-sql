using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Strata.Core.Catalog;

namespace Strata.Core.Sql.Rewriters;

public sealed record CastApplication(
    string Context,
    ColumnType FromType,
    ColumnType ToType,
    object? OriginalValue,
    object? ConvertedValue);

public sealed record CastRewriteReport(
    SqlStatement Statement,
    int CastCount,
    IReadOnlyList<CastApplication> AppliedCasts);

/// <summary>
/// Rewrites literal expressions across SQL statements to align with target column
/// types defined in a SchemaCatalog using safe implicit conversion rules.
/// </summary>
public sealed class ImplicitCastRewriter
{
    public bool AllowLossyNumericCast { get; }
    public bool StrictMode { get; }

    public ImplicitCastRewriter(bool allowLossyNumericCast = false, bool strictMode = true)
    {
        AllowLossyNumericCast = allowLossyNumericCast;
        StrictMode = strictMode;
    }

    public CastRewriteReport Rewrite(SqlStatement statement, SchemaCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(statement);
        ArgumentNullException.ThrowIfNull(catalog);

        List<CastApplication> casts = new();
        SqlStatement rewritten = statement switch
        {
            InsertStmt ins => RewriteInsert(ins, catalog, casts),
            UpdateStmt upd => RewriteUpdate(upd, catalog, casts),
            DeleteStmt del => RewriteDelete(del, catalog, casts),
            SelectStmt sel => RewriteSelect(sel, catalog, casts),
            ExplainStmt ex => new ExplainStmt(Rewrite(ex.Inner, catalog).Statement),
            _ => statement
        };

        return new CastRewriteReport(rewritten, casts.Count, casts);
    }

    private InsertStmt RewriteInsert(InsertStmt ins, SchemaCatalog catalog, List<CastApplication> casts)
    {
        if (!catalog.TryGetTable(ins.TableName, out TableSchema? schema) || schema is null)
        {
            return ins;
        }

        IReadOnlyList<string> colNames = ins.Columns ?? schema.Columns.Select(c => c.Name).ToList();
        List<SqlExpr> rewrittenValues = new(ins.Values.Count);

        for (int i = 0; i < ins.Values.Count; i++)
        {
            SqlExpr value = ins.Values[i];
            if (i < colNames.Count &&
                TryFindColumn(schema, colNames[i], out ColumnDefinition? col) &&
                col is not null &&
                value is LiteralExpr lit)
            {
                rewrittenValues.Add(CastLiteral(lit, col.Type, $"INSERT.{ins.TableName}.{col.Name}", casts));
            }
            else
            {
                rewrittenValues.Add(value);
            }
        }

        return ins with { Values = rewrittenValues };
    }

    private UpdateStmt RewriteUpdate(UpdateStmt upd, SchemaCatalog catalog, List<CastApplication> casts)
    {
        if (!catalog.TryGetTable(upd.TableName, out TableSchema? schema) || schema is null)
        {
            return upd;
        }

        List<UpdateAssignment> assignments = new(upd.Assignments.Count);
        foreach (UpdateAssignment assignment in upd.Assignments)
        {
            if (TryFindColumn(schema, assignment.ColumnName, out ColumnDefinition? col) &&
                col is not null &&
                assignment.Value is LiteralExpr lit)
            {
                SqlExpr coerced = CastLiteral(lit, col.Type, $"UPDATE.{upd.TableName}.{col.Name}", casts);
                assignments.Add(assignment with { Value = coerced });
            }
            else
            {
                assignments.Add(assignment);
            }
        }

        SqlExpr? where = upd.WhereClause is null
            ? null
            : RewriteExpr(upd.WhereClause, new[] { schema }, catalog, casts);

        return new UpdateStmt(upd.TableName, assignments, where);
    }

    private DeleteStmt RewriteDelete(DeleteStmt del, SchemaCatalog catalog, List<CastApplication> casts)
    {
        if (!catalog.TryGetTable(del.TableName, out TableSchema? schema) || schema is null)
        {
            return del;
        }

        SqlExpr? where = del.WhereClause is null
            ? null
            : RewriteExpr(del.WhereClause, new[] { schema }, catalog, casts);

        return del with { WhereClause = where };
    }

    private SelectStmt RewriteSelect(SelectStmt sel, SchemaCatalog catalog, List<CastApplication> casts)
    {
        List<TableSchema> tables = new();
        if (catalog.TryGetTable(sel.FromTable, out TableSchema? fromSchema) && fromSchema is not null)
        {
            tables.Add(fromSchema);
        }

        foreach (JoinClause join in sel.Joins)
        {
            if (catalog.TryGetTable(join.TableName, out TableSchema? joinSchema) && joinSchema is not null)
            {
                tables.Add(joinSchema);
            }
        }

        List<SelectItem> columns = sel.Columns
            .Select(c => c with { Expression = RewriteExpr(c.Expression, tables, catalog, casts) })
            .ToList();

        List<JoinClause> joins = sel.Joins
            .Select(j => j with { OnCondition = RewriteExpr(j.OnCondition, tables, catalog, casts) })
            .ToList();

        SqlExpr? where = sel.WhereClause is null
            ? null
            : RewriteExpr(sel.WhereClause, tables, catalog, casts);

        return sel with { Columns = columns, Joins = joins, WhereClause = where };
    }

    private SqlExpr RewriteExpr(
        SqlExpr expr,
        IReadOnlyList<TableSchema> tables,
        SchemaCatalog catalog,
        List<CastApplication> casts)
    {
        return expr switch
        {
            BinaryExpr bin => RewriteBinary(bin, tables, catalog, casts),
            AggregateExpr agg => agg with { Argument = RewriteExpr(agg.Argument, tables, catalog, casts) },
            InSubqueryExpr sub => new InSubqueryExpr(
                RewriteExpr(sub.Left, tables, catalog, casts),
                RewriteSelect(sub.Subquery, catalog, casts)),
            _ => expr
        };
    }

    private BinaryExpr RewriteBinary(
        BinaryExpr bin,
        IReadOnlyList<TableSchema> tables,
        SchemaCatalog catalog,
        List<CastApplication> casts)
    {
        SqlExpr left = RewriteExpr(bin.Left, tables, catalog, casts);
        SqlExpr right = RewriteExpr(bin.Right, tables, catalog, casts);

        if (left is ColumnRefExpr leftCol && right is LiteralExpr rightLit &&
            TryResolveColumnType(leftCol, tables, out ColumnType leftType))
        {
            right = CastLiteral(rightLit, leftType, $"EXPR.{leftCol.ColumnName}", casts);
        }
        else if (right is ColumnRefExpr rightCol && left is LiteralExpr leftLit &&
                 TryResolveColumnType(rightCol, tables, out ColumnType rightType))
        {
            left = CastLiteral(leftLit, rightType, $"EXPR.{rightCol.ColumnName}", casts);
        }
        else if (left is LiteralExpr l1 && right is LiteralExpr r1 &&
                 l1.Type.HasValue && r1.Type.HasValue &&
                 l1.Type.Value != r1.Type.Value)
        {
            if (l1.Type.Value == ColumnType.Int && r1.Type.Value == ColumnType.Real)
            {
                left = CastLiteral(l1, ColumnType.Real, "EXPR.BinaryPromote", casts);
            }
            else if (l1.Type.Value == ColumnType.Real && r1.Type.Value == ColumnType.Int)
            {
                right = CastLiteral(r1, ColumnType.Real, "EXPR.BinaryPromote", casts);
            }
        }

        return new BinaryExpr(left, bin.Operator, right);
    }

    private LiteralExpr CastLiteral(
        LiteralExpr literal,
        ColumnType targetType,
        string context,
        List<CastApplication> casts)
    {
        if (literal.Value is null)
        {
            return new LiteralExpr(null, targetType);
        }

        ColumnType sourceType = literal.Type ?? InferType(literal.Value);
        if (sourceType == targetType)
        {
            return literal;
        }

        object converted = ConvertValue(literal.Value, sourceType, targetType, context);
        casts.Add(new CastApplication(context, sourceType, targetType, literal.Value, converted));
        return new LiteralExpr(converted, targetType);
    }

    private object ConvertValue(object value, ColumnType source, ColumnType target, string context)
    {
        try
        {
            return (source, target) switch
            {
                (ColumnType.Int, ColumnType.Real) => Convert.ToDouble(value, CultureInfo.InvariantCulture),
                (ColumnType.Int, ColumnType.Text) => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
                (ColumnType.Int, ColumnType.Bool) => Convert.ToInt64(value, CultureInfo.InvariantCulture) switch
                {
                    0 => false,
                    1 => true,
                    _ => throw new InvalidCastException($"Cannot implicitly cast integer '{value}' to BOOL in {context}.")
                },
                (ColumnType.Real, ColumnType.Text) => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
                (ColumnType.Real, ColumnType.Int) => ConvertRealToInt(Convert.ToDouble(value, CultureInfo.InvariantCulture), context),
                (ColumnType.Bool, ColumnType.Text) => (bool)value ? "true" : "false",
                (ColumnType.Bool, ColumnType.Int) => (bool)value ? 1L : 0L,
                (ColumnType.Text, ColumnType.Int) => long.Parse(value.ToString() ?? string.Empty, NumberStyles.Integer, CultureInfo.InvariantCulture),
                (ColumnType.Text, ColumnType.Real) => double.Parse(value.ToString() ?? string.Empty, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture),
                (ColumnType.Text, ColumnType.Bool) => ParseBoolean(value.ToString() ?? string.Empty, context),
                _ => throw new InvalidCastException($"Unsupported implicit cast from {source} to {target} in {context}.")
            };
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or InvalidCastException)
        {
            if (StrictMode)
            {
                throw new InvalidOperationException(
                    $"Failed to implicitly cast '{value}' ({source}) to {target} in {context}.", ex);
            }

            return value;
        }
    }

    private long ConvertRealToInt(double number, string context)
    {
        bool isExact = Math.Abs(number - Math.Truncate(number)) < 1e-12;
        if (!isExact && !AllowLossyNumericCast)
        {
            throw new InvalidCastException(
                $"Lossy cast from REAL '{number}' to INT is disabled in {context}.");
        }

        return Convert.ToInt64(Math.Truncate(number));
    }

    private static bool ParseBoolean(string text, string context) => text.Trim().ToLowerInvariant() switch
    {
        "true" or "1" or "yes" => true,
        "false" or "0" or "no" => false,
        _ => throw new FormatException($"Cannot parse '{text}' as BOOL in {context}.")
    };

    private static ColumnType InferType(object value) => value switch
    {
        bool => ColumnType.Bool,
        int or long or short or byte => ColumnType.Int,
        float or double or decimal => ColumnType.Real,
        _ => ColumnType.Text
    };

    private static bool TryResolveColumnType(
        ColumnRefExpr colRef,
        IReadOnlyList<TableSchema> tables,
        out ColumnType type)
    {
        foreach (TableSchema table in tables)
        {
            if (colRef.TableAlias is not null &&
                !table.Name.Equals(colRef.TableAlias, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (TryFindColumn(table, colRef.ColumnName, out ColumnDefinition? col) && col is not null)
            {
                type = col.Type;
                return true;
            }
        }

        type = default;
        return false;
    }

    private static bool TryFindColumn(TableSchema schema, string columnName, out ColumnDefinition? column)
    {
        column = schema.Columns.FirstOrDefault(c => c.Name.Equals(columnName, StringComparison.OrdinalIgnoreCase));
        return column is not null;
    }
}
