using System;
using System.Collections.Generic;
using System.Text;
using Strata.Core.Catalog;
using Strata.Core.Sql;

namespace Strata.Core.Optimizer;

public sealed record TableStatistics(
    string TableName,
    long EstimatedRows,
    bool HasPrimaryKeyIndex);

public abstract record PhysicalPlanNode(string OperatorName, double EstimatedCost, long EstimatedRows)
{
    public virtual IReadOnlyList<PhysicalPlanNode> Children => Array.Empty<PhysicalPlanNode>();
}

public sealed record SeqScanPlan(string TableName, double EstimatedCost, long EstimatedRows)
    : PhysicalPlanNode($"SeqScan({TableName})", EstimatedCost, EstimatedRows);

public sealed record IndexSeekPlan(string TableName, long KeyValue, double EstimatedCost, long EstimatedRows)
    : PhysicalPlanNode($"IndexSeek({TableName}, pk={KeyValue})", EstimatedCost, EstimatedRows);

public sealed record FilterPlan(PhysicalPlanNode Input, string Predicate, double EstimatedCost, long EstimatedRows)
    : PhysicalPlanNode($"Filter({Predicate})", EstimatedCost, EstimatedRows)
{
    public override IReadOnlyList<PhysicalPlanNode> Children => new[] { Input };
}

public sealed record HashJoinPlan(PhysicalPlanNode Left, PhysicalPlanNode Right, string Condition, double EstimatedCost, long EstimatedRows)
    : PhysicalPlanNode($"HashJoin({Condition})", EstimatedCost, EstimatedRows)
{
    public override IReadOnlyList<PhysicalPlanNode> Children => new[] { Left, Right };
}

public sealed record AggregatePlan(PhysicalPlanNode Input, IReadOnlyList<string> GroupBy, double EstimatedCost, long EstimatedRows)
    : PhysicalPlanNode($"Aggregate(group=[{string.Join(",", GroupBy)}])", EstimatedCost, EstimatedRows)
{
    public override IReadOnlyList<PhysicalPlanNode> Children => new[] { Input };
}

public sealed record SortLimitPlan(PhysicalPlanNode Input, int? Limit, double EstimatedCost, long EstimatedRows)
    : PhysicalPlanNode(Limit.HasValue ? $"SortLimit(limit={Limit.Value})" : "Sort", EstimatedCost, EstimatedRows)
{
    public override IReadOnlyList<PhysicalPlanNode> Children => new[] { Input };
}

/// <summary>
/// Otimizador baseado em custos e inspetor de planos físicos para consultas SQL.
/// </summary>
public sealed class QueryPlanner
{
    private readonly Dictionary<string, TableStatistics> _stats = new(StringComparer.OrdinalIgnoreCase);

    public void UpdateStatistics(string tableName, long rowCount, bool hasPkIndex)
    {
        _stats[tableName] = new TableStatistics(tableName, Math.Max(1, rowCount), hasPkIndex);
    }

    public PhysicalPlanNode BuildPlan(SelectStmt stmt, SchemaCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(stmt);
        ArgumentNullException.ThrowIfNull(catalog);

        TableSchema fromSchema = catalog.GetTableOrThrow(stmt.FromTable);
        TableStatistics stats = _stats.TryGetValue(stmt.FromTable, out TableStatistics? s)
            ? s
            : new TableStatistics(stmt.FromTable, 100, fromSchema.PrimaryKeyColumn is not null);

        PhysicalPlanNode plan = TryExtractPkLookup(stmt.WhereClause, fromSchema, out long pkKey) && stats.HasPrimaryKeyIndex
            ? new IndexSeekPlan(stmt.FromTable, pkKey, EstimatedCost: 1.5, EstimatedRows: 1)
            : new SeqScanPlan(stmt.FromTable, EstimatedCost: stats.EstimatedRows * 1.0, EstimatedRows: stats.EstimatedRows);

        foreach (JoinClause join in stmt.Joins)
        {
            TableStatistics rightStats = _stats.TryGetValue(join.TableName, out TableStatistics? rs)
                ? rs
                : new TableStatistics(join.TableName, 100, true);
            PhysicalPlanNode rightScan = new SeqScanPlan(join.TableName, rightStats.EstimatedRows, rightStats.EstimatedRows);
            long outRows = Math.Max(1, Math.Min(plan.EstimatedRows, rightScan.EstimatedRows));
            plan = new HashJoinPlan(plan, rightScan, SqlAstPrinter.FormatExpr(join.OnCondition), plan.EstimatedCost + rightScan.EstimatedCost + outRows * 0.5, outRows);
        }

        if (stmt.WhereClause is not null && plan is not IndexSeekPlan)
        {
            long filteredRows = Math.Max(1, plan.EstimatedRows / 4);
            plan = new FilterPlan(plan, SqlAstPrinter.FormatExpr(stmt.WhereClause), plan.EstimatedCost + plan.EstimatedRows * 0.1, filteredRows);
        }

        if (stmt.GroupByColumns.Count > 0 || HasAggregates(stmt.Columns))
        {
            long grpRows = Math.Max(1, plan.EstimatedRows / 5);
            plan = new AggregatePlan(plan, stmt.GroupByColumns, plan.EstimatedCost + plan.EstimatedRows * 0.2, grpRows);
        }

        if (stmt.OrderBy.Count > 0 || stmt.Limit.HasValue)
        {
            long outRows = stmt.Limit.HasValue ? Math.Min(stmt.Limit.Value, plan.EstimatedRows) : plan.EstimatedRows;
            plan = new SortLimitPlan(plan, stmt.Limit, plan.EstimatedCost + plan.EstimatedRows * 0.3, outRows);
        }

        return plan;
    }

    public static string FormatExplainTree(PhysicalPlanNode root)
    {
        StringBuilder sb = new();
        FormatNode(root, 0, sb);
        return sb.ToString().TrimEnd();
    }

    private static void FormatNode(PhysicalPlanNode node, int depth, StringBuilder sb)
    {
        string indent = new(' ', depth * 2);
        sb.AppendLine($"{indent}-> {node.OperatorName} [custo={node.EstimatedCost:F1}, linhas={node.EstimatedRows}]");
        foreach (PhysicalPlanNode child in node.Children)
        {
            FormatNode(child, depth + 1, sb);
        }
    }

    private static bool TryExtractPkLookup(SqlExpr? where, TableSchema schema, out long key)
    {
        key = 0;
        if (schema.PrimaryKeyColumn is null || where is not BinaryExpr { Operator: "=" } bin)
        {
            return false;
        }
        if (bin.Left is ColumnRefExpr col &&
            string.Equals(col.ColumnName, schema.PrimaryKeyColumn.Name, StringComparison.OrdinalIgnoreCase) &&
            bin.Right is LiteralExpr { Type: ColumnType.Int, Value: long v })
        {
            key = v;
            return true;
        }
        return false;
    }

    private static bool HasAggregates(IReadOnlyList<SelectItem> items)
    {
        foreach (SelectItem item in items)
        {
            if (item.Expression is AggregateExpr)
            {
                return true;
            }
        }
        return false;
    }
}
