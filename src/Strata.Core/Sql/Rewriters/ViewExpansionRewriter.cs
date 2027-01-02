using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Sql.Rewriters;

public sealed record ViewExpansionResult(
    SelectStmt Statement,
    IReadOnlyList<string> ExpandedViews,
    int MaxDepthReached);

/// <summary>
/// Rewrites SQL statements by expanding registered view definitions inline while
/// detecting cyclic references and enforcing maximum expansion depth.
/// </summary>
public sealed class ViewExpansionRewriter
{
    private readonly Dictionary<string, SelectStmt> _views = new(StringComparer.OrdinalIgnoreCase);

    public int MaxExpansionDepth { get; }

    public IReadOnlyCollection<string> ViewNames => _views.Keys;

    public ViewExpansionRewriter(int maxExpansionDepth = 16)
    {
        if (maxExpansionDepth <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxExpansionDepth),
                "Max expansion depth must be greater than zero.");
        }

        MaxExpansionDepth = maxExpansionDepth;
    }

    public void RegisterView(string viewName, SelectStmt definition, bool replace = false)
    {
        if (string.IsNullOrWhiteSpace(viewName))
        {
            throw new ArgumentException("View name cannot be null or empty.", nameof(viewName));
        }

        ArgumentNullException.ThrowIfNull(definition);

        if (!replace && _views.ContainsKey(viewName))
        {
            throw new InvalidOperationException($"View '{viewName}' is already registered.");
        }

        _views[viewName] = definition;
    }

    public bool RemoveView(string viewName)
    {
        if (string.IsNullOrWhiteSpace(viewName))
        {
            return false;
        }

        return _views.Remove(viewName);
    }

    public bool HasView(string viewName)
    {
        return !string.IsNullOrWhiteSpace(viewName) && _views.ContainsKey(viewName);
    }

    public bool TryGetView(string viewName, out SelectStmt? definition)
    {
        if (string.IsNullOrWhiteSpace(viewName))
        {
            definition = null;
            return false;
        }

        return _views.TryGetValue(viewName, out definition);
    }

    public ViewExpansionResult Rewrite(SelectStmt query)
    {
        ArgumentNullException.ThrowIfNull(query);
        HashSet<string> activeStack = new(StringComparer.OrdinalIgnoreCase);
        List<string> expanded = new();
        int maxDepth = 0;

        SelectStmt rewritten = ExpandSelect(query, activeStack, expanded, depth: 0, ref maxDepth);
        return new ViewExpansionResult(rewritten, expanded, maxDepth);
    }

    public SqlStatement RewriteStatement(SqlStatement statement)
    {
        ArgumentNullException.ThrowIfNull(statement);
        HashSet<string> activeStack = new(StringComparer.OrdinalIgnoreCase);
        List<string> expanded = new();
        int maxDepth = 0;

        return statement switch
        {
            SelectStmt sel => ExpandSelect(sel, activeStack, expanded, 0, ref maxDepth),
            ExplainStmt ex => new ExplainStmt(RewriteStatement(ex.Inner)),
            UpdateStmt upd => upd with
            {
                Assignments = upd.Assignments
                    .Select(a => a with { Value = RewriteExpr(a.Value, activeStack, expanded, 0, ref maxDepth) })
                    .ToList(),
                WhereClause = upd.WhereClause is null
                    ? null
                    : RewriteExpr(upd.WhereClause, activeStack, expanded, 0, ref maxDepth)
            },
            DeleteStmt del => del with
            {
                WhereClause = del.WhereClause is null
                    ? null
                    : RewriteExpr(del.WhereClause, activeStack, expanded, 0, ref maxDepth)
            },
            _ => statement
        };
    }

    private SelectStmt ExpandSelect(
        SelectStmt query,
        HashSet<string> activeStack,
        List<string> expanded,
        int depth,
        ref int maxDepth)
    {
        if (depth > MaxExpansionDepth)
        {
            throw new InvalidOperationException(
                $"View expansion exceeded maximum depth of {MaxExpansionDepth}.");
        }

        if (depth > maxDepth)
        {
            maxDepth = depth;
        }

        List<SelectItem> rewrittenColumns = new(query.Columns.Count);
        foreach (SelectItem c in query.Columns)
        {
            rewrittenColumns.Add(c with { Expression = RewriteExpr(c.Expression, activeStack, expanded, depth, ref maxDepth) });
        }

        List<JoinClause> rewrittenJoins = new(query.Joins.Count);
        foreach (JoinClause j in query.Joins)
        {
            rewrittenJoins.Add(j with { OnCondition = RewriteExpr(j.OnCondition, activeStack, expanded, depth, ref maxDepth) });
        }

        SelectStmt working = query with
        {
            Columns = rewrittenColumns,
            Joins = rewrittenJoins,
            WhereClause = query.WhereClause is null
                ? null
                : RewriteExpr(query.WhereClause, activeStack, expanded, depth, ref maxDepth)
        };

        if (!_views.TryGetValue(working.FromTable, out SelectStmt? viewDef))
        {
            return working;
        }

        if (!activeStack.Add(working.FromTable))
        {
            throw new InvalidOperationException(
                $"Circular view reference detected involving view '{working.FromTable}'.");
        }

        try
        {
            expanded.Add(working.FromTable);
            SelectStmt expandedView = ExpandSelect(viewDef, activeStack, expanded, depth + 1, ref maxDepth);
            return ComposeSelectOverView(working, expandedView);
        }
        finally
        {
            activeStack.Remove(working.FromTable);
        }
    }

    private static SelectStmt ComposeSelectOverView(SelectStmt outer, SelectStmt view)
    {
        Dictionary<string, SelectItem> projectionMap = BuildProjectionMap(view.Columns);

        List<SelectItem> mergedColumns = new();
        foreach (SelectItem outerItem in outer.Columns)
        {
            if (outerItem.Expression is StarExpr)
            {
                mergedColumns.AddRange(view.Columns);
                continue;
            }

            SqlExpr mappedExpr = SubstituteExpr(outerItem.Expression, projectionMap);
            mergedColumns.Add(outerItem with { Expression = mappedExpr });
        }

        List<JoinClause> mergedJoins = new(view.Joins.Count + outer.Joins.Count);
        mergedJoins.AddRange(view.Joins);
        foreach (JoinClause join in outer.Joins)
        {
            mergedJoins.Add(join with { OnCondition = SubstituteExpr(join.OnCondition, projectionMap) });
        }

        SqlExpr? mergedWhere = MergePredicates(
            view.WhereClause,
            outer.WhereClause is null ? null : SubstituteExpr(outer.WhereClause, projectionMap));

        IReadOnlyList<string> mergedGroupBy = outer.GroupByColumns.Count > 0
            ? outer.GroupByColumns.Select(g => MapColumnName(g, projectionMap)).ToList()
            : view.GroupByColumns;

        IReadOnlyList<OrderByItem> mergedOrderBy = outer.OrderBy.Count > 0
            ? outer.OrderBy.Select(o => o with { ColumnName = MapColumnName(o.ColumnName, projectionMap) }).ToList()
            : view.OrderBy;

        int? mergedLimit = (view.Limit.HasValue, outer.Limit.HasValue) switch
        {
            (true, true) => Math.Min(view.Limit!.Value, outer.Limit!.Value),
            (true, false) => view.Limit,
            (false, true) => outer.Limit,
            _ => null
        };

        return new SelectStmt(
            mergedColumns,
            view.FromTable,
            mergedJoins,
            mergedWhere,
            mergedGroupBy,
            mergedOrderBy,
            mergedLimit);
    }

    private static Dictionary<string, SelectItem> BuildProjectionMap(IReadOnlyList<SelectItem> viewColumns)
    {
        Dictionary<string, SelectItem> map = new(StringComparer.OrdinalIgnoreCase);
        foreach (SelectItem item in viewColumns)
        {
            if (!string.IsNullOrWhiteSpace(item.Alias))
            {
                map[item.Alias] = item;
            }
            else if (item.Expression is ColumnRefExpr col)
            {
                map[col.ColumnName] = item;
            }
        }

        return map;
    }

    private static string MapColumnName(string columnName, IReadOnlyDictionary<string, SelectItem> projectionMap)
    {
        if (projectionMap.TryGetValue(columnName, out SelectItem? item) &&
            item.Expression is ColumnRefExpr col)
        {
            return col.ColumnName;
        }

        return columnName;
    }

    private static SqlExpr? MergePredicates(SqlExpr? first, SqlExpr? second)
    {
        if (first is null)
        {
            return second;
        }

        if (second is null)
        {
            return first;
        }

        return new BinaryExpr(first, "AND", second);
    }

    private static SqlExpr SubstituteExpr(SqlExpr expr, IReadOnlyDictionary<string, SelectItem> projectionMap) => expr switch
    {
        ColumnRefExpr col when projectionMap.TryGetValue(col.ColumnName, out SelectItem? mapped) => mapped.Expression,
        BinaryExpr bin => new BinaryExpr(
            SubstituteExpr(bin.Left, projectionMap),
            bin.Operator,
            SubstituteExpr(bin.Right, projectionMap)),
        AggregateExpr agg => new AggregateExpr(
            agg.FunctionName,
            SubstituteExpr(agg.Argument, projectionMap)),
        InSubqueryExpr sub => new InSubqueryExpr(
            SubstituteExpr(sub.Left, projectionMap),
            sub.Subquery),
        _ => expr
    };

    private SqlExpr RewriteExpr(
        SqlExpr expr,
        HashSet<string> activeStack,
        List<string> expanded,
        int depth,
        ref int maxDepth) => expr switch
    {
        BinaryExpr bin => new BinaryExpr(
            RewriteExpr(bin.Left, activeStack, expanded, depth, ref maxDepth),
            bin.Operator,
            RewriteExpr(bin.Right, activeStack, expanded, depth, ref maxDepth)),
        AggregateExpr agg => new AggregateExpr(
            agg.FunctionName,
            RewriteExpr(agg.Argument, activeStack, expanded, depth, ref maxDepth)),
        InSubqueryExpr sub => new InSubqueryExpr(
            RewriteExpr(sub.Left, activeStack, expanded, depth, ref maxDepth),
            ExpandSelect(sub.Subquery, activeStack, expanded, depth + 1, ref maxDepth)),
        _ => expr
    };
}
