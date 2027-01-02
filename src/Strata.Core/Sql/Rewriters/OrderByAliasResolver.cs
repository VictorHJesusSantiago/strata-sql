using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Strata.Core.Sql.Rewriters;

public enum OrderByResolutionKind
{
    DirectColumn,
    AliasToColumn,
    AliasToExpression,
    OrdinalPosition,
    Unresolved
}

public sealed record ResolvedOrderByItem(
    OrderByItem Original,
    OrderByItem Resolved,
    SqlExpr? TargetExpression,
    OrderByResolutionKind Kind);

public sealed record OrderByResolutionResult(
    SelectStmt Statement,
    IReadOnlyList<ResolvedOrderByItem> Resolutions);

/// <summary>
/// Resolves ORDER BY clauses referencing SELECT column aliases or 1-based ordinal
/// positions into canonical column names and expressions, detecting ambiguities.
/// </summary>
public sealed class OrderByAliasResolver
{
    public bool PreserveTableAlias { get; }
    public bool StrictMode { get; }

    public OrderByAliasResolver(bool preserveTableAlias = false, bool strictMode = false)
    {
        PreserveTableAlias = preserveTableAlias;
        StrictMode = strictMode;
    }

    public OrderByResolutionResult Resolve(
        SelectStmt query,
        IReadOnlyCollection<string>? knownColumns = null)
    {
        ArgumentNullException.ThrowIfNull(query);

        List<ResolvedOrderByItem> resolutions = new();
        SelectStmt resolved = ResolveSelect(query, knownColumns, resolutions);
        return new OrderByResolutionResult(resolved, resolutions);
    }

    public SqlStatement ResolveStatement(
        SqlStatement statement,
        IReadOnlyCollection<string>? knownColumns = null)
    {
        ArgumentNullException.ThrowIfNull(statement);

        List<ResolvedOrderByItem> resolutions = new();
        return statement switch
        {
            SelectStmt sel => ResolveSelect(sel, knownColumns, resolutions),
            ExplainStmt ex => new ExplainStmt(ResolveStatement(ex.Inner, knownColumns)),
            _ => statement
        };
    }

    private SelectStmt ResolveSelect(
        SelectStmt query,
        IReadOnlyCollection<string>? knownColumns,
        List<ResolvedOrderByItem> resolutions)
    {
        List<SelectItem> resolvedSelectItems = query.Columns
            .Select(c => c with { Expression = ResolveExpr(c.Expression, knownColumns, resolutions) })
            .ToList();

        List<JoinClause> resolvedJoins = query.Joins
            .Select(j => j with { OnCondition = ResolveExpr(j.OnCondition, knownColumns, resolutions) })
            .ToList();

        SqlExpr? resolvedWhere = query.WhereClause is null
            ? null
            : ResolveExpr(query.WhereClause, knownColumns, resolutions);

        if (query.OrderBy.Count == 0)
        {
            return query with
            {
                Columns = resolvedSelectItems,
                Joins = resolvedJoins,
                WhereClause = resolvedWhere
            };
        }

        Dictionary<string, List<SelectItem>> aliasLookup = BuildAliasLookup(resolvedSelectItems);
        HashSet<string>? knownSet = knownColumns is null
            ? null
            : new HashSet<string>(knownColumns, StringComparer.OrdinalIgnoreCase);

        List<OrderByItem> resolvedOrderBy = new(query.OrderBy.Count);
        foreach (OrderByItem item in query.OrderBy)
        {
            ResolvedOrderByItem resolution = ResolveSingleItem(item, resolvedSelectItems, aliasLookup, knownSet);
            resolutions.Add(resolution);
            resolvedOrderBy.Add(resolution.Resolved);
        }

        return query with
        {
            Columns = resolvedSelectItems,
            Joins = resolvedJoins,
            WhereClause = resolvedWhere,
            OrderBy = resolvedOrderBy
        };
    }

    private ResolvedOrderByItem ResolveSingleItem(
        OrderByItem item,
        IReadOnlyList<SelectItem> selectItems,
        IReadOnlyDictionary<string, List<SelectItem>> aliasLookup,
        HashSet<string>? knownColumns)
    {
        string target = item.ColumnName.Trim();
        if (string.IsNullOrEmpty(target))
        {
            throw new InvalidOperationException("ORDER BY item cannot be empty.");
        }

        if (int.TryParse(target, NumberStyles.Integer, CultureInfo.InvariantCulture, out int ordinal))
        {
            if (ordinal < 1 || ordinal > selectItems.Count)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(item),
                    $"ORDER BY ordinal position {ordinal} is out of range (1..{selectItems.Count}).");
            }

            SelectItem targetItem = selectItems[ordinal - 1];
            string canonical = FormatTargetName(targetItem.Expression, targetItem.Alias);
            return new ResolvedOrderByItem(
                item,
                item with { ColumnName = canonical },
                targetItem.Expression,
                OrderByResolutionKind.OrdinalPosition);
        }

        if (aliasLookup.TryGetValue(target, out List<SelectItem>? matches))
        {
            if (matches.Count > 1)
            {
                throw new InvalidOperationException(
                    $"ORDER BY alias '{target}' is ambiguous across {matches.Count} SELECT items.");
            }

            SelectItem matched = matches[0];
            if (matched.Expression is ColumnRefExpr colRef)
            {
                string resolvedName = FormatColumnRef(colRef);
                return new ResolvedOrderByItem(
                    item,
                    item with { ColumnName = resolvedName },
                    colRef,
                    OrderByResolutionKind.AliasToColumn);
            }

            string exprName = SqlAstPrinter.FormatExpr(matched.Expression);
            return new ResolvedOrderByItem(
                item,
                item with { ColumnName = exprName },
                matched.Expression,
                OrderByResolutionKind.AliasToExpression);
        }

        foreach (SelectItem selectItem in selectItems)
        {
            if (selectItem.Expression is ColumnRefExpr colRef &&
                colRef.ColumnName.Equals(target, StringComparison.OrdinalIgnoreCase))
            {
                return new ResolvedOrderByItem(
                    item,
                    item with { ColumnName = FormatColumnRef(colRef) },
                    colRef,
                    OrderByResolutionKind.DirectColumn);
            }
        }

        if (knownColumns is not null && knownColumns.Contains(target))
        {
            return new ResolvedOrderByItem(
                item,
                item,
                new ColumnRefExpr(null, target),
                OrderByResolutionKind.DirectColumn);
        }

        if (StrictMode)
        {
            throw new InvalidOperationException(
                $"ORDER BY reference '{target}' could not be resolved to any column or alias.");
        }

        return new ResolvedOrderByItem(item, item, null, OrderByResolutionKind.Unresolved);
    }

    private static Dictionary<string, List<SelectItem>> BuildAliasLookup(IReadOnlyList<SelectItem> selectItems)
    {
        Dictionary<string, List<SelectItem>> lookup = new(StringComparer.OrdinalIgnoreCase);
        foreach (SelectItem item in selectItems)
        {
            if (string.IsNullOrWhiteSpace(item.Alias))
            {
                continue;
            }

            if (!lookup.TryGetValue(item.Alias, out List<SelectItem>? list))
            {
                list = new List<SelectItem>();
                lookup[item.Alias] = list;
            }

            list.Add(item);
        }

        return lookup;
    }

    private string FormatTargetName(SqlExpr expr, string? alias) => expr switch
    {
        ColumnRefExpr col => FormatColumnRef(col),
        _ => alias ?? SqlAstPrinter.FormatExpr(expr)
    };

    private string FormatColumnRef(ColumnRefExpr col)
    {
        if (PreserveTableAlias && !string.IsNullOrWhiteSpace(col.TableAlias))
        {
            return $"{col.TableAlias}.{col.ColumnName}";
        }

        return col.ColumnName;
    }

    private SqlExpr ResolveExpr(
        SqlExpr expr,
        IReadOnlyCollection<string>? knownColumns,
        List<ResolvedOrderByItem> resolutions) => expr switch
    {
        BinaryExpr bin => new BinaryExpr(
            ResolveExpr(bin.Left, knownColumns, resolutions),
            bin.Operator,
            ResolveExpr(bin.Right, knownColumns, resolutions)),
        AggregateExpr agg => new AggregateExpr(
            agg.FunctionName,
            ResolveExpr(agg.Argument, knownColumns, resolutions)),
        InSubqueryExpr sub => new InSubqueryExpr(
            ResolveExpr(sub.Left, knownColumns, resolutions),
            ResolveSelect(sub.Subquery, knownColumns, resolutions)),
        _ => expr
    };
}
