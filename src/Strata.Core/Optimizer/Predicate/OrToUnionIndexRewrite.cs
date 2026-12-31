using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Optimizer.Predicate;

public sealed record OrBranchPredicate(
    string ColumnName,
    string Operator,
    string? LiteralValue,
    double Selectivity,
    bool IsNullCheck = false);

public sealed record AvailableIndexSpec(
    string IndexName,
    IReadOnlyList<string> LeadingColumns,
    bool IsUnique = false);

public sealed record UnionBranchPlan(
    string IndexName,
    string ColumnName,
    string Operator,
    string? LiteralValue,
    double EstimatedRows,
    double EstimatedCost);

public sealed record OrRewriteResult(
    string TableName,
    bool ShouldRewrite,
    bool UseUnionAll,
    IReadOnlyList<UnionBranchPlan> Branches,
    double EstimatedCost,
    double FullScanCost,
    double CostSavings,
    string Reason);

public sealed class OrToUnionIndexRewrite
{
    private static readonly HashSet<string> SargableOperators = new(StringComparer.OrdinalIgnoreCase)
    {
        "=", "<", "<=", ">", ">=", "IN", "BETWEEN", "IS NULL"
    };

    private const double RandomPageFactor = 0.08;
    private const double MinSeekCost = 1.0;

    public OrRewriteResult Evaluate(
        string tableName,
        IReadOnlyList<OrBranchPredicate> branches,
        IReadOnlyList<AvailableIndexSpec> indexes,
        double fullScanCost,
        double unionDedupCostPerRow,
        long estimatedTableRows)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentNullException.ThrowIfNull(branches);
        ArgumentNullException.ThrowIfNull(indexes);

        if (branches.Count == 0)
        {
            throw new ArgumentException("At least one OR branch predicate is required.", nameof(branches));
        }

        if (fullScanCost < 0 || double.IsNaN(fullScanCost))
        {
            throw new ArgumentOutOfRangeException(nameof(fullScanCost), "Full scan cost must be non-negative.");
        }

        if (unionDedupCostPerRow < 0 || double.IsNaN(unionDedupCostPerRow))
        {
            throw new ArgumentOutOfRangeException(nameof(unionDedupCostPerRow), "Dedup cost per row must be non-negative.");
        }

        if (estimatedTableRows < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(estimatedTableRows), "Estimated table rows cannot be negative.");
        }

        var deduplicated = DeduplicateBranches(branches);
        var plannedBranches = new List<UnionBranchPlan>(deduplicated.Count);

        foreach (var branch in deduplicated)
        {
            ValidateBranch(branch);
            if (!IsSargable(branch))
            {
                return BuildRejected(
                    tableName,
                    fullScanCost,
                    $"Branch on '{branch.ColumnName}' with operator '{branch.Operator}' is not index-sargable.");
            }

            var matchingIndex = FindBestIndex(branch.ColumnName, indexes);
            if (matchingIndex is null)
            {
                return BuildRejected(
                    tableName,
                    fullScanCost,
                    $"No index with leading column '{branch.ColumnName}' is available.");
            }

            var branchRows = estimatedTableRows * branch.Selectivity;
            var seekCost = estimatedTableRows > 0
                ? Math.Max(MinSeekCost, Math.Log2(estimatedTableRows + 1))
                : MinSeekCost;
            var fetchCost = branchRows * RandomPageFactor;
            if (matchingIndex.IsUnique && string.Equals(branch.Operator, "=", StringComparison.Ordinal))
            {
                fetchCost = Math.Min(fetchCost, 1.0);
            }

            plannedBranches.Add(new UnionBranchPlan(
                matchingIndex.IndexName,
                branch.ColumnName,
                branch.Operator.ToUpperInvariant(),
                branch.LiteralValue,
                branchRows,
                seekCost + fetchCost));
        }

        bool useUnionAll = AreBranchesDisjoint(deduplicated);
        double totalBranchCost = plannedBranches.Sum(b => b.EstimatedCost);
        double totalRows = plannedBranches.Sum(b => b.EstimatedRows);
        double dedupCost = useUnionAll ? 0.0 : totalRows * unionDedupCostPerRow;
        double unionTotalCost = totalBranchCost + dedupCost;
        double savings = fullScanCost - unionTotalCost;
        bool shouldRewrite = unionTotalCost < fullScanCost;
        string reason = shouldRewrite
            ? $"OR-to-{(useUnionAll ? "UNION ALL" : "UNION")} beats full scan by {savings:F2}."
            : $"Full scan ({fullScanCost:F2}) is cheaper than or equal to union plan ({unionTotalCost:F2}).";

        return new OrRewriteResult(
            tableName,
            shouldRewrite,
            useUnionAll,
            plannedBranches,
            unionTotalCost,
            fullScanCost,
            Math.Max(0.0, savings),
            reason);
    }

    public static bool AreBranchesDisjoint(IReadOnlyList<OrBranchPredicate> branches)
    {
        ArgumentNullException.ThrowIfNull(branches);
        if (branches.Count <= 1)
        {
            return true;
        }

        string targetColumn = branches[0].ColumnName;
        var seenValues = new HashSet<string>(StringComparer.Ordinal);
        bool sawNullCheck = false;

        foreach (var branch in branches)
        {
            if (!string.Equals(branch.ColumnName, targetColumn, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (branch.IsNullCheck || string.Equals(branch.Operator, "IS NULL", StringComparison.OrdinalIgnoreCase))
            {
                if (sawNullCheck)
                {
                    return false;
                }

                sawNullCheck = true;
                continue;
            }

            if (!string.Equals(branch.Operator, "=", StringComparison.Ordinal) || branch.LiteralValue is null)
            {
                return false;
            }

            if (!seenValues.Add(branch.LiteralValue))
            {
                return false;
            }
        }

        return true;
    }

    private static List<OrBranchPredicate> DeduplicateBranches(IReadOnlyList<OrBranchPredicate> branches)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<OrBranchPredicate>(branches.Count);

        foreach (var branch in branches)
        {
            string key = $"{branch.ColumnName}|{branch.Operator}|{branch.LiteralValue ?? "<NULL>"}|{branch.IsNullCheck}";
            if (seen.Add(key))
            {
                result.Add(branch);
            }
        }

        return result;
    }

    private static void ValidateBranch(OrBranchPredicate branch)
    {
        ArgumentNullException.ThrowIfNull(branch);
        ArgumentException.ThrowIfNullOrWhiteSpace(branch.ColumnName);
        ArgumentException.ThrowIfNullOrWhiteSpace(branch.Operator);

        if (branch.Selectivity < 0.0 || branch.Selectivity > 1.0 || double.IsNaN(branch.Selectivity))
        {
            throw new ArgumentOutOfRangeException(
                nameof(branch),
                $"Selectivity for column '{branch.ColumnName}' must be within [0, 1].");
        }
    }

    private static bool IsSargable(OrBranchPredicate branch)
    {
        if (branch.IsNullCheck)
        {
            return true;
        }

        if (SargableOperators.Contains(branch.Operator.Trim()))
        {
            return true;
        }

        if (string.Equals(branch.Operator.Trim(), "LIKE", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrEmpty(branch.LiteralValue) &&
            !branch.LiteralValue.StartsWith('%') &&
            !branch.LiteralValue.StartsWith('_'))
        {
            return true;
        }

        return false;
    }

    private static AvailableIndexSpec? FindBestIndex(
        string columnName,
        IReadOnlyList<AvailableIndexSpec> indexes)
    {
        AvailableIndexSpec? best = null;
        foreach (var index in indexes)
        {
            if (index.LeadingColumns.Count == 0)
            {
                continue;
            }

            if (!string.Equals(index.LeadingColumns[0], columnName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (best is null || (index.IsUnique && !best.IsUnique) ||
                (index.IsUnique == best.IsUnique && index.LeadingColumns.Count < best.LeadingColumns.Count))
            {
                best = index;
            }
        }

        return best;
    }

    private static OrRewriteResult BuildRejected(string tableName, double fullScanCost, string reason)
    {
        return new OrRewriteResult(
            tableName,
            ShouldRewrite: false,
            UseUnionAll: false,
            Branches: Array.Empty<UnionBranchPlan>(),
            EstimatedCost: fullScanCost,
            FullScanCost: fullScanCost,
            CostSavings: 0.0,
            Reason: reason);
    }
}
