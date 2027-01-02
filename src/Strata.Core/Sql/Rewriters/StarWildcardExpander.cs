using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Catalog;

namespace Strata.Core.Sql.Rewriters;

public sealed record StarExpansionOptions(
    bool QualifyWithTableWhenJoined = true,
    bool AlwaysQualifyColumns = false,
    bool DeduplicateColumnNames = false);

public sealed record StarExpansionResult(
    SelectStmt Statement,
    int ExpandedStarCount,
    IReadOnlyList<string> ResolvedColumns);

/// <summary>
/// Expands SELECT * wildcard projections into explicit column reference lists
/// using table definitions from a SchemaCatalog while preserving COUNT(*).
/// </summary>
public sealed class StarWildcardExpander
{
    private readonly StarExpansionOptions _options;

    public StarWildcardExpander(StarExpansionOptions? options = null)
    {
        _options = options ?? new StarExpansionOptions();
    }

    public StarExpansionResult Expand(
        SelectStmt query,
        SchemaCatalog catalog,
        IReadOnlyDictionary<string, string>? tableAliases = null)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(catalog);

        int expandedCount = 0;
        List<string> resolvedColumns = new();
        SelectStmt rewritten = ExpandSelect(query, catalog, tableAliases, ref expandedCount, resolvedColumns);
        return new StarExpansionResult(rewritten, expandedCount, resolvedColumns);
    }

    public SqlStatement ExpandStatement(
        SqlStatement statement,
        SchemaCatalog catalog,
        IReadOnlyDictionary<string, string>? tableAliases = null)
    {
        ArgumentNullException.ThrowIfNull(statement);
        ArgumentNullException.ThrowIfNull(catalog);

        int expandedCount = 0;
        List<string> resolvedColumns = new();

        return statement switch
        {
            SelectStmt sel => ExpandSelect(sel, catalog, tableAliases, ref expandedCount, resolvedColumns),
            ExplainStmt ex => new ExplainStmt(ExpandStatement(ex.Inner, catalog, tableAliases)),
            UpdateStmt upd => upd with
            {
                WhereClause = upd.WhereClause is null
                    ? null
                    : ExpandExpr(upd.WhereClause, catalog, tableAliases, ref expandedCount, resolvedColumns)
            },
            DeleteStmt del => del with
            {
                WhereClause = del.WhereClause is null
                    ? null
                    : ExpandExpr(del.WhereClause, catalog, tableAliases, ref expandedCount, resolvedColumns)
            },
            _ => statement
        };
    }

    private SelectStmt ExpandSelect(
        SelectStmt query,
        SchemaCatalog catalog,
        IReadOnlyDictionary<string, string>? tableAliases,
        ref int expandedCount,
        List<string> resolvedColumns)
    {
        bool hasStar = query.Columns.Any(c => c.Expression is StarExpr);
        List<SelectItem> expandedItems = new();

        IReadOnlyList<TableSchema> involvedTables = hasStar
            ? ResolveInvolvedTables(query, catalog)
            : Array.Empty<TableSchema>();

        bool qualify = _options.AlwaysQualifyColumns ||
                       (_options.QualifyWithTableWhenJoined && query.Joins.Count > 0);

        HashSet<string> emittedNames = new(StringComparer.OrdinalIgnoreCase);

        foreach (SelectItem item in query.Columns)
        {
            if (item.Expression is StarExpr)
            {
                if (!string.IsNullOrWhiteSpace(item.Alias))
                {
                    throw new InvalidOperationException(
                        $"Cannot assign alias '{item.Alias}' to wildcard '*'.");
                }

                expandedCount++;
                foreach (TableSchema schema in involvedTables)
                {
                    string qualifier = ResolveQualifier(schema.Name, tableAliases);
                    foreach (ColumnDefinition col in schema.Columns)
                    {
                        if (_options.DeduplicateColumnNames && !emittedNames.Add(col.Name))
                        {
                            continue;
                        }

                        string? tableAlias = qualify ? qualifier : null;
                        expandedItems.Add(new SelectItem(new ColumnRefExpr(tableAlias, col.Name), null));
                        resolvedColumns.Add(qualify ? $"{qualifier}.{col.Name}" : col.Name);
                    }
                }

                continue;
            }

            SqlExpr rewrittenExpr = ExpandExpr(item.Expression, catalog, tableAliases, ref expandedCount, resolvedColumns);
            expandedItems.Add(item with { Expression = rewrittenExpr });
            if (item.Expression is ColumnRefExpr colRef)
            {
                emittedNames.Add(colRef.ColumnName);
            }
        }

        List<JoinClause> rewrittenJoins = new(query.Joins.Count);
        foreach (JoinClause join in query.Joins)
        {
            rewrittenJoins.Add(join with
            {
                OnCondition = ExpandExpr(join.OnCondition, catalog, tableAliases, ref expandedCount, resolvedColumns)
            });
        }

        SqlExpr? rewrittenWhere = query.WhereClause is null
            ? null
            : ExpandExpr(query.WhereClause, catalog, tableAliases, ref expandedCount, resolvedColumns);

        return query with
        {
            Columns = expandedItems,
            Joins = rewrittenJoins,
            WhereClause = rewrittenWhere
        };
    }

    private static IReadOnlyList<TableSchema> ResolveInvolvedTables(SelectStmt query, SchemaCatalog catalog)
    {
        List<TableSchema> schemas = new();
        schemas.Add(GetRequiredTable(catalog, query.FromTable));

        foreach (JoinClause join in query.Joins)
        {
            schemas.Add(GetRequiredTable(catalog, join.TableName));
        }

        return schemas;
    }

    private static TableSchema GetRequiredTable(SchemaCatalog catalog, string tableName)
    {
        if (!catalog.TryGetTable(tableName, out TableSchema? schema) || schema is null)
        {
            throw new InvalidOperationException(
                $"Cannot expand '*' because table '{tableName}' was not found in schema catalog.");
        }

        if (schema.Columns.Count == 0)
        {
            throw new InvalidOperationException(
                $"Cannot expand '*' because table '{tableName}' has no defined columns.");
        }

        return schema;
    }

    private static string ResolveQualifier(
        string tableName,
        IReadOnlyDictionary<string, string>? tableAliases)
    {
        if (tableAliases is not null &&
            tableAliases.TryGetValue(tableName, out string? alias) &&
            !string.IsNullOrWhiteSpace(alias))
        {
            return alias;
        }

        return tableName;
    }

    private SqlExpr ExpandExpr(
        SqlExpr expr,
        SchemaCatalog catalog,
        IReadOnlyDictionary<string, string>? tableAliases,
        ref int expandedCount,
        List<string> resolvedColumns) => expr switch
    {
        BinaryExpr bin => new BinaryExpr(
            ExpandExpr(bin.Left, catalog, tableAliases, ref expandedCount, resolvedColumns),
            bin.Operator,
            ExpandExpr(bin.Right, catalog, tableAliases, ref expandedCount, resolvedColumns)),
        AggregateExpr agg => agg.Argument is StarExpr &&
            agg.FunctionName.Equals("COUNT", StringComparison.OrdinalIgnoreCase)
            ? agg
            : new AggregateExpr(
                agg.FunctionName,
                ExpandExpr(agg.Argument, catalog, tableAliases, ref expandedCount, resolvedColumns)),
        InSubqueryExpr sub => new InSubqueryExpr(
            ExpandExpr(sub.Left, catalog, tableAliases, ref expandedCount, resolvedColumns),
            ExpandSelect(sub.Subquery, catalog, tableAliases, ref expandedCount, resolvedColumns)),
        _ => expr
    };
}
