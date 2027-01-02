using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Tenancy.Governance;

public enum FilterOperator
{
    Equals,
    Range,
    LikePrefix,
    LikeContains,
    IsNull,
    In,
    FunctionWrap,
    NotEquals
}

public sealed record TableIndexDefinition(
    string IndexName,
    string TableName,
    IReadOnlyList<string> KeyColumns,
    bool IsUnique = false,
    bool IsPartial = false);

public sealed record FilterPredicate(
    string TableName,
    string ColumnName,
    FilterOperator Operator,
    double SelectivityEstimate = 0.1);

public sealed record FilterGuardPolicy(
    long MinRowsToRequireIndex = 10_000,
    bool BlockNonSargableOnLargeTables = true,
    bool RequireLeadingCompositeColumn = true,
    IReadOnlyCollection<string>? ExemptTables = null);

public sealed record FilterFinding(
    string TableName,
    string ColumnName,
    FilterOperator Operator,
    string Issue,
    string? SuggestedIndexColumn);

public sealed record FilterGuardResult(
    bool IsAllowed,
    IReadOnlyList<FilterFinding> Findings,
    int CoveredPredicateCount,
    int UncoveredPredicateCount);

public sealed class UnindexedFilterGuard
{
    private readonly FilterGuardPolicy _policy;
    private readonly Dictionary<string, List<TableIndexDefinition>> _indexesByTable = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _tableRowEstimates = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _exemptTables;

    public UnindexedFilterGuard(FilterGuardPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (policy.MinRowsToRequireIndex < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(policy),
                "MinRowsToRequireIndex cannot be negative.");
        }

        _policy = policy;
        _exemptTables = new HashSet<string>(
            policy.ExemptTables ?? Array.Empty<string>(),
            StringComparer.OrdinalIgnoreCase);
    }

    public FilterGuardPolicy Policy => _policy;

    public void RegisterIndex(TableIndexDefinition index)
    {
        ArgumentNullException.ThrowIfNull(index);
        if (string.IsNullOrWhiteSpace(index.IndexName))
        {
            throw new ArgumentException("IndexName must not be empty.", nameof(index));
        }

        if (string.IsNullOrWhiteSpace(index.TableName))
        {
            throw new ArgumentException("TableName must not be empty.", nameof(index));
        }

        if (index.KeyColumns is null || index.KeyColumns.Count == 0)
        {
            throw new ArgumentException("Index must define at least one key column.", nameof(index));
        }

        if (!_indexesByTable.TryGetValue(index.TableName, out List<TableIndexDefinition>? list))
        {
            list = [];
            _indexesByTable[index.TableName] = list;
        }

        list.RemoveAll(existing => string.Equals(existing.IndexName, index.IndexName, StringComparison.OrdinalIgnoreCase));
        list.Add(index);
    }

    public void RegisterTableRowCount(string tableName, long estimatedRows)
    {
        if (string.IsNullOrWhiteSpace(tableName))
        {
            throw new ArgumentException("TableName must not be empty.", nameof(tableName));
        }

        if (estimatedRows < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(estimatedRows), "Estimated row count cannot be negative.");
        }

        _tableRowEstimates[tableName] = estimatedRows;
    }

    public IReadOnlyList<TableIndexDefinition> GetIndexesForTable(string tableName)
    {
        if (string.IsNullOrWhiteSpace(tableName))
        {
            throw new ArgumentException("TableName must not be empty.", nameof(tableName));
        }

        return _indexesByTable.TryGetValue(tableName, out List<TableIndexDefinition>? list)
            ? list.AsReadOnly()
            : [];
    }

    public static bool IsSargable(FilterOperator op) =>
        op is FilterOperator.Equals
            or FilterOperator.Range
            or FilterOperator.LikePrefix
            or FilterOperator.IsNull
            or FilterOperator.In;

    public static int CountCompositePrefixCoverage(
        TableIndexDefinition index,
        IReadOnlyCollection<string> filteredColumns)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(filteredColumns);

        HashSet<string> filterSet = new(filteredColumns, StringComparer.OrdinalIgnoreCase);
        int matched = 0;
        foreach (string keyColumn in index.KeyColumns)
        {
            if (filterSet.Contains(keyColumn))
            {
                matched++;
            }
            else
            {
                break;
            }
        }

        return matched;
    }

    public FilterGuardResult Evaluate(IReadOnlyList<FilterPredicate> predicates)
    {
        ArgumentNullException.ThrowIfNull(predicates);

        List<FilterFinding> findings = [];
        int covered = 0;
        int uncovered = 0;

        foreach (FilterPredicate predicate in predicates)
        {
            if (string.IsNullOrWhiteSpace(predicate.TableName) || string.IsNullOrWhiteSpace(predicate.ColumnName))
            {
                throw new ArgumentException("Predicate TableName and ColumnName must not be empty.", nameof(predicates));
            }

            if (_exemptTables.Contains(predicate.TableName))
            {
                covered++;
                continue;
            }

            long estimatedRows = _tableRowEstimates.GetValueOrDefault(predicate.TableName, 0);
            if (estimatedRows < _policy.MinRowsToRequireIndex)
            {
                covered++;
                continue;
            }

            if (!IsSargable(predicate.Operator))
            {
                uncovered++;
                if (_policy.BlockNonSargableOnLargeTables)
                {
                    findings.Add(new FilterFinding(
                        predicate.TableName,
                        predicate.ColumnName,
                        predicate.Operator,
                        $"Non-sargable predicate '{predicate.Operator}' on large table '{predicate.TableName}' ({estimatedRows} rows) prevents index seek.",
                        predicate.ColumnName));
                }

                continue;
            }

            if (HasSupportingIndex(predicate.TableName, predicate.ColumnName))
            {
                covered++;
            }
            else
            {
                uncovered++;
                findings.Add(new FilterFinding(
                    predicate.TableName,
                    predicate.ColumnName,
                    predicate.Operator,
                    $"No supporting index covers column '{predicate.ColumnName}' on table '{predicate.TableName}' ({estimatedRows} rows).",
                    predicate.ColumnName));
            }
        }

        return new FilterGuardResult(
            findings.Count == 0,
            findings,
            covered,
            uncovered);
    }

    private bool HasSupportingIndex(string tableName, string columnName)
    {
        if (!_indexesByTable.TryGetValue(tableName, out List<TableIndexDefinition>? indexes))
        {
            return false;
        }

        foreach (TableIndexDefinition index in indexes)
        {
            if (index.KeyColumns.Count == 0)
            {
                continue;
            }

            if (_policy.RequireLeadingCompositeColumn)
            {
                if (string.Equals(index.KeyColumns[0], columnName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            else if (index.KeyColumns.Any(col => string.Equals(col, columnName, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }
}
