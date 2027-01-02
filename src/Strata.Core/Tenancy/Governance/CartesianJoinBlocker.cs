using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Tenancy.Governance;

public enum JoinType
{
    Inner,
    Left,
    Right,
    Full,
    Cross,
    Semi,
    Anti
}

public sealed record JoinNode(
    string LeftTable,
    string RightTable,
    JoinType Type,
    bool HasEqualityPredicate,
    IReadOnlyList<string> PredicateColumns,
    long EstimatedLeftRows,
    long EstimatedRightRows);

public sealed record CartesianPolicy(
    bool BlockExplicitCrossJoin = true,
    bool BlockPredicateLessJoin = true,
    long MaxAllowedProductRows = 100_000,
    bool AllowSingleRowDimensionCross = true);

public sealed record CartesianViolation(
    string LeftTable,
    string RightTable,
    JoinType JoinType,
    long EstimatedProductRows,
    string Reason);

public sealed record CartesianCheckResult(
    bool IsAllowed,
    IReadOnlyList<CartesianViolation> Violations,
    int ConnectedComponents,
    IReadOnlyList<string> DisconnectedTables);

public sealed class CartesianJoinBlocker
{
    private readonly CartesianPolicy _policy;
    private readonly HashSet<string> _allowedPairs = new(StringComparer.OrdinalIgnoreCase);

    public CartesianJoinBlocker(CartesianPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (policy.MaxAllowedProductRows < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(policy),
                "MaxAllowedProductRows cannot be negative.");
        }

        _policy = policy;
    }

    public CartesianPolicy Policy => _policy;

    public void AllowTablePair(string tableA, string tableB)
    {
        ValidateTableName(tableA, nameof(tableA));
        ValidateTableName(tableB, nameof(tableB));
        _allowedPairs.Add(BuildCanonicalPairKey(tableA, tableB));
    }

    public bool RevokeTablePair(string tableA, string tableB)
    {
        ValidateTableName(tableA, nameof(tableA));
        ValidateTableName(tableB, nameof(tableB));
        return _allowedPairs.Remove(BuildCanonicalPairKey(tableA, tableB));
    }

    public bool IsTablePairAllowed(string tableA, string tableB)
    {
        ValidateTableName(tableA, nameof(tableA));
        ValidateTableName(tableB, nameof(tableB));
        return _allowedPairs.Contains(BuildCanonicalPairKey(tableA, tableB));
    }

    public CartesianCheckResult Evaluate(IReadOnlyList<string> tables, IReadOnlyList<JoinNode> joins)
    {
        ArgumentNullException.ThrowIfNull(tables);
        ArgumentNullException.ThrowIfNull(joins);

        List<string> normalizedTables = [];
        HashSet<string> tableSet = new(StringComparer.OrdinalIgnoreCase);
        foreach (string table in tables)
        {
            ValidateTableName(table, nameof(tables));
            if (tableSet.Add(table))
            {
                normalizedTables.Add(table);
            }
        }

        Dictionary<string, HashSet<string>> adjacency = new(StringComparer.OrdinalIgnoreCase);
        foreach (string table in normalizedTables)
        {
            adjacency[table] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        List<CartesianViolation> violations = [];

        foreach (JoinNode join in joins)
        {
            ValidateTableName(join.LeftTable, nameof(joins));
            ValidateTableName(join.RightTable, nameof(joins));
            if (join.EstimatedLeftRows < 0 || join.EstimatedRightRows < 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(joins),
                    $"Estimated row counts for join '{join.LeftTable}' x '{join.RightTable}' cannot be negative.");
            }

            if (tableSet.Add(join.LeftTable))
            {
                normalizedTables.Add(join.LeftTable);
                adjacency[join.LeftTable] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }

            if (tableSet.Add(join.RightTable))
            {
                normalizedTables.Add(join.RightTable);
                adjacency[join.RightTable] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }

            long productRows = EstimateProductRows(join.EstimatedLeftRows, join.EstimatedRightRows);
            bool pairWhitelisted = IsTablePairAllowed(join.LeftTable, join.RightTable);
            bool singleRowDimension = _policy.AllowSingleRowDimensionCross &&
                                      (join.EstimatedLeftRows <= 1 || join.EstimatedRightRows <= 1);
            bool lacksPredicate = !join.HasEqualityPredicate && (join.PredicateColumns is null || join.PredicateColumns.Count == 0);
            bool isExplicitCross = join.Type == JoinType.Cross;

            bool blocked = false;
            string? reason = null;

            if (!pairWhitelisted && !singleRowDimension)
            {
                if (isExplicitCross && _policy.BlockExplicitCrossJoin)
                {
                    blocked = true;
                    reason = $"Explicit CROSS JOIN between '{join.LeftTable}' and '{join.RightTable}' is blocked.";
                }
                else if (lacksPredicate && _policy.BlockPredicateLessJoin)
                {
                    blocked = true;
                    reason = $"Join between '{join.LeftTable}' and '{join.RightTable}' lacks any join predicate.";
                }
                else if ((isExplicitCross || lacksPredicate) && productRows > _policy.MaxAllowedProductRows)
                {
                    blocked = true;
                    reason = $"Cartesian product of {productRows} rows exceeds limit {_policy.MaxAllowedProductRows}.";
                }
            }

            if (blocked && reason is not null)
            {
                violations.Add(new CartesianViolation(join.LeftTable, join.RightTable, join.Type, productRows, reason));
            }
            else
            {
                adjacency[join.LeftTable].Add(join.RightTable);
                adjacency[join.RightTable].Add(join.LeftTable);
            }
        }

        (int components, List<string> disconnected) = AnalyzeConnectivity(normalizedTables, adjacency);
        if (components > 1 && disconnected.Count > 0 && violations.Count == 0)
        {
            violations.Add(new CartesianViolation(
                normalizedTables[0],
                disconnected[0],
                JoinType.Cross,
                0,
                $"Query graph contains {components} disconnected table components."));
        }

        return new CartesianCheckResult(
            violations.Count == 0,
            violations,
            components,
            disconnected);
    }

    public static long EstimateProductRows(long leftRows, long rightRows)
    {
        if (leftRows < 0 || rightRows < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(leftRows), "Row estimates must be non-negative.");
        }

        if (leftRows == 0 || rightRows == 0)
        {
            return 0;
        }

        return leftRows > long.MaxValue / rightRows ? long.MaxValue : leftRows * rightRows;
    }

    private static (int Components, List<string> Disconnected) AnalyzeConnectivity(
        List<string> tables,
        Dictionary<string, HashSet<string>> adjacency)
    {
        if (tables.Count == 0)
        {
            return (0, []);
        }

        HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase);
        List<List<string>> componentList = [];

        foreach (string table in tables)
        {
            if (!visited.Add(table))
            {
                continue;
            }

            List<string> component = [];
            Queue<string> queue = new();
            queue.Enqueue(table);

            while (queue.Count > 0)
            {
                string current = queue.Dequeue();
                component.Add(current);
                foreach (string neighbor in adjacency[current])
                {
                    if (visited.Add(neighbor))
                    {
                        queue.Enqueue(neighbor);
                    }
                }
            }

            componentList.Add(component);
        }

        if (componentList.Count <= 1)
        {
            return (componentList.Count, []);
        }

        List<string> largest = componentList.OrderByDescending(static c => c.Count).First();
        HashSet<string> mainSet = new(largest, StringComparer.OrdinalIgnoreCase);
        List<string> disconnected = tables.Where(t => !mainSet.Contains(t)).ToList();
        return (componentList.Count, disconnected);
    }

    private static string BuildCanonicalPairKey(string tableA, string tableB)
    {
        string a = tableA.Trim().ToUpperInvariant();
        string b = tableB.Trim().ToUpperInvariant();
        return string.CompareOrdinal(a, b) <= 0 ? $"{a}::{b}" : $"{b}::{a}";
    }

    private static void ValidateTableName(string value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("Table name must not be null or whitespace.", paramName);
        }
    }
}
