using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Sql.Binder;

public enum SqlClause
{
    Select,
    Where,
    GroupBy,
    Having,
    OrderBy,
    Window
}

public enum ExprKind
{
    Column,
    Literal,
    Aggregate,
    WindowFunction,
    Arithmetic,
    FunctionCall
}

public sealed record BoundExpression(
    string Text,
    ExprKind Kind,
    string? ColumnName = null,
    string? Qualifier = null,
    IReadOnlyList<BoundExpression>? Children = null,
    bool IsDistinct = false)
{
    public static BoundExpression Column(string name, string? qualifier = null)
    {
        var text = qualifier is null ? name : $"{qualifier}.{name}";
        return new BoundExpression(text, ExprKind.Column, name, qualifier);
    }

    public static BoundExpression Literal(string value) =>
        new(value, ExprKind.Literal);

    public static BoundExpression Aggregate(string funcName, params BoundExpression[] args) =>
        new($"{funcName.ToUpperInvariant()}({string.Join(", ", args.Select(static a => a.Text))})", ExprKind.Aggregate, funcName, null, args);

    public static BoundExpression Window(string funcName, params BoundExpression[] args) =>
        new($"{funcName.ToUpperInvariant()}({string.Join(", ", args.Select(static a => a.Text))}) OVER (...)", ExprKind.WindowFunction, funcName, null, args);
}

public sealed record ValidationIssue(
    SqlClause Clause,
    string Code,
    string Message,
    string ExpressionText);

public sealed class AggregateGroupingValidator
{
    private static readonly HashSet<string> AggregateFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "COUNT",
        "SUM",
        "AVG",
        "MIN",
        "MAX",
        "STRING_AGG",
        "ARRAY_AGG",
        "JSON_ARRAYAGG",
        "JSON_OBJECTAGG",
        "STDDEV",
        "VARIANCE",
        "BOOL_AND",
        "BOOL_OR"
    };

    public static bool IsAggregateFunction(string functionName)
    {
        return !string.IsNullOrWhiteSpace(functionName) && AggregateFunctions.Contains(functionName.Trim());
    }

    public static bool ContainsAggregate(BoundExpression expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        if (expression.Kind == ExprKind.Aggregate)
        {
            return true;
        }

        if (expression.Children is null)
        {
            return false;
        }

        return expression.Children.Any(ContainsAggregate);
    }

    public static bool HasImplicitGrouping(
        IEnumerable<BoundExpression> selectList,
        IEnumerable<BoundExpression>? havingList = null)
    {
        ArgumentNullException.ThrowIfNull(selectList);
        if (selectList.Any(ContainsAggregate))
        {
            return true;
        }

        return havingList is not null && havingList.Any();
    }

    public IReadOnlyList<ValidationIssue> ValidateQuery(
        IEnumerable<BoundExpression> selectList,
        IEnumerable<BoundExpression> groupByList,
        IEnumerable<BoundExpression>? whereList = null,
        IEnumerable<BoundExpression>? havingList = null,
        IEnumerable<BoundExpression>? orderByList = null)
    {
        ArgumentNullException.ThrowIfNull(selectList);
        ArgumentNullException.ThrowIfNull(groupByList);

        var selects = selectList.ToArray();
        var groupBys = groupByList.ToArray();
        var wheres = whereList?.ToArray() ?? Array.Empty<BoundExpression>();
        var havings = havingList?.ToArray() ?? Array.Empty<BoundExpression>();
        var orderBys = orderByList?.ToArray() ?? Array.Empty<BoundExpression>();

        var issues = new List<ValidationIssue>();

        ValidateForbiddenClauses(wheres, SqlClause.Where, issues);
        ValidateForbiddenClauses(groupBys, SqlClause.GroupBy, issues);

        foreach (var expr in selects)
        {
            CheckNestedAggregates(expr, SqlClause.Select, false, issues);
        }

        foreach (var expr in havings)
        {
            CheckNestedAggregates(expr, SqlClause.Having, false, issues);
            CheckNoWindowFunction(expr, SqlClause.Having, issues);
        }

        foreach (var expr in orderBys)
        {
            CheckNestedAggregates(expr, SqlClause.OrderBy, false, issues);
        }

        var isGrouped = groupBys.Length > 0 || HasImplicitGrouping(selects, havings);
        if (!isGrouped)
        {
            return issues;
        }

        var groupedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var gb in groupBys)
        {
            groupedKeys.Add(NormalizeKey(gb));
            if (gb.Kind == ExprKind.Column && !string.IsNullOrWhiteSpace(gb.ColumnName))
            {
                groupedKeys.Add(gb.ColumnName.Trim());
            }
        }

        foreach (var expr in selects)
        {
            CheckColumnGrouping(expr, SqlClause.Select, groupedKeys, false, issues);
        }

        foreach (var expr in havings)
        {
            CheckColumnGrouping(expr, SqlClause.Having, groupedKeys, false, issues);
        }

        foreach (var expr in orderBys)
        {
            CheckColumnGrouping(expr, SqlClause.OrderBy, groupedKeys, false, issues);
        }

        return issues;
    }

    private static void ValidateForbiddenClauses(
        IReadOnlyList<BoundExpression> expressions,
        SqlClause clause,
        List<ValidationIssue> issues)
    {
        var aggCode = clause == SqlClause.Where ? "AGG_IN_WHERE" : "AGG_IN_GROUP_BY";
        var winCode = clause == SqlClause.Where ? "WINDOW_IN_WHERE" : "WINDOW_IN_GROUP_BY";

        foreach (var expr in expressions)
        {
            if (ContainsAggregate(expr))
            {
                issues.Add(new ValidationIssue(
                    clause,
                    aggCode,
                    $"Aggregate functions are not allowed in the {clause} clause.",
                    expr.Text));
            }

            if (ContainsWindowFunction(expr))
            {
                issues.Add(new ValidationIssue(
                    clause,
                    winCode,
                    $"Window functions are not allowed in the {clause} clause.",
                    expr.Text));
            }
        }
    }

    private static void CheckNestedAggregates(
        BoundExpression expr,
        SqlClause clause,
        bool insideAggregate,
        List<ValidationIssue> issues)
    {
        if (expr.Kind == ExprKind.Aggregate && insideAggregate)
        {
            issues.Add(new ValidationIssue(
                clause,
                "NESTED_AGGREGATE",
                $"Aggregate function '{expr.Text}' cannot be nested inside another aggregate.",
                expr.Text));
            return;
        }

        if (expr.Children is null)
        {
            return;
        }

        var nextInside = insideAggregate || expr.Kind == ExprKind.Aggregate;
        foreach (var child in expr.Children)
        {
            CheckNestedAggregates(child, clause, nextInside, issues);
        }
    }

    private static void CheckNoWindowFunction(
        BoundExpression expr,
        SqlClause clause,
        List<ValidationIssue> issues)
    {
        if (expr.Kind == ExprKind.WindowFunction)
        {
            issues.Add(new ValidationIssue(
                clause,
                "WINDOW_IN_HAVING",
                $"Window function '{expr.Text}' is not allowed in the {clause} clause.",
                expr.Text));
            return;
        }

        if (expr.Children is null)
        {
            return;
        }

        foreach (var child in expr.Children)
        {
            CheckNoWindowFunction(child, clause, issues);
        }
    }

    private static void CheckColumnGrouping(
        BoundExpression expr,
        SqlClause clause,
        HashSet<string> groupedKeys,
        bool insideAggregate,
        List<ValidationIssue> issues)
    {
        if (insideAggregate || expr.Kind == ExprKind.Literal)
        {
            return;
        }

        if (expr.Kind == ExprKind.Aggregate)
        {
            return;
        }

        var key = NormalizeKey(expr);
        if (groupedKeys.Contains(key))
        {
            return;
        }

        if (expr.Kind == ExprKind.Column)
        {
            var colMatch = expr.Qualifier is null && expr.ColumnName is not null && groupedKeys.Contains(expr.ColumnName);
            if (!colMatch)
            {
                issues.Add(new ValidationIssue(
                    clause,
                    "UNGROUPED_COLUMN",
                    $"Column '{expr.Text}' must appear in GROUP BY or be used in an aggregate function.",
                    expr.Text));
            }

            return;
        }

        if (expr.Children is null)
        {
            return;
        }

        foreach (var child in expr.Children)
        {
            CheckColumnGrouping(child, clause, groupedKeys, false, issues);
        }
    }

    private static bool ContainsWindowFunction(BoundExpression expr)
    {
        if (expr.Kind == ExprKind.WindowFunction)
        {
            return true;
        }

        return expr.Children is not null && expr.Children.Any(ContainsWindowFunction);
    }

    private static string NormalizeKey(BoundExpression expr)
    {
        if (expr.Kind == ExprKind.Column && !string.IsNullOrWhiteSpace(expr.ColumnName))
        {
            return string.IsNullOrWhiteSpace(expr.Qualifier)
                ? expr.ColumnName.Trim()
                : $"{expr.Qualifier.Trim()}.{expr.ColumnName.Trim()}";
        }

        return expr.Text.Trim();
    }
}
