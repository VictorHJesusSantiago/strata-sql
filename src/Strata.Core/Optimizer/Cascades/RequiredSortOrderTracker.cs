using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Optimizer.Cascades;

public enum SortDirection
{
    Ascending = 0,
    Descending = 1
}

public enum OrderSourceKind
{
    OrderBy = 0,
    GroupBy = 1,
    Distinct = 2,
    MergeJoin = 3,
    Window = 4,
    Propagated = 5
}

public sealed record OrderColumn(string ColumnName, SortDirection Direction = SortDirection.Ascending, bool NullsFirst = false)
{
    public string NormalizedName => ColumnName.Trim().ToLowerInvariant();
}

public sealed record SortOrderRequirement(IReadOnlyList<OrderColumn> Columns)
{
    public string ToSignature()
    {
        return string.Join(
            ",",
            Columns.Select(c => $"{c.NormalizedName}:{(c.Direction == SortDirection.Descending ? "D" : "A")}:{(c.NullsFirst ? "NF" : "NL")}"));
    }
}

public sealed record TrackedOrderEntry(
    int GroupId,
    SortOrderRequirement Requirement,
    OrderSourceKind Source,
    int Priority);

public sealed class RequiredSortOrderTracker
{
    private readonly Dictionary<string, string> _equivalenceParent = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, List<TrackedOrderEntry>> _ordersByGroup = new();

    public void RegisterEquivalence(string leftColumn, string rightColumn)
    {
        if (string.IsNullOrWhiteSpace(leftColumn))
        {
            throw new ArgumentException("Column name must not be empty.", nameof(leftColumn));
        }

        if (string.IsNullOrWhiteSpace(rightColumn))
        {
            throw new ArgumentException("Column name must not be empty.", nameof(rightColumn));
        }

        var leftRoot = FindRoot(leftColumn.Trim());
        var rightRoot = FindRoot(rightColumn.Trim());
        if (!string.Equals(leftRoot, rightRoot, StringComparison.OrdinalIgnoreCase))
        {
            _equivalenceParent[rightRoot] = leftRoot;
        }
    }

    public bool AreEquivalent(string leftColumn, string rightColumn)
    {
        if (string.IsNullOrWhiteSpace(leftColumn) || string.IsNullOrWhiteSpace(rightColumn))
        {
            return false;
        }

        return string.Equals(FindRoot(leftColumn.Trim()), FindRoot(rightColumn.Trim()), StringComparison.OrdinalIgnoreCase);
    }

    public void TrackRequirement(int groupId, SortOrderRequirement requirement, OrderSourceKind source, int priority = 10)
    {
        if (groupId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(groupId));
        }

        ArgumentNullException.ThrowIfNull(requirement);
        if (requirement.Columns.Count == 0)
        {
            throw new ArgumentException("Sort order requirement must contain at least one column.", nameof(requirement));
        }

        if (!_ordersByGroup.TryGetValue(groupId, out var list))
        {
            list = new List<TrackedOrderEntry>();
            _ordersByGroup[groupId] = list;
        }

        var existingIndex = list.FindIndex(e => AreEquivalentOrders(e.Requirement, requirement));
        var entry = new TrackedOrderEntry(groupId, requirement, source, priority);
        if (existingIndex >= 0)
        {
            if (priority > list[existingIndex].Priority)
            {
                list[existingIndex] = entry;
            }
            return;
        }

        list.Add(entry);
    }

    public IReadOnlyList<TrackedOrderEntry> GetInterestingOrders(int groupId)
    {
        if (!_ordersByGroup.TryGetValue(groupId, out var list))
        {
            return Array.Empty<TrackedOrderEntry>();
        }

        return list.OrderByDescending(e => e.Priority).ThenByDescending(e => e.Requirement.Columns.Count).ToArray();
    }

    public bool IsPrefixSatisfied(SortOrderRequirement provided, SortOrderRequirement required)
    {
        ArgumentNullException.ThrowIfNull(provided);
        ArgumentNullException.ThrowIfNull(required);

        if (required.Columns.Count == 0)
        {
            return true;
        }

        if (provided.Columns.Count < required.Columns.Count)
        {
            return false;
        }

        for (var i = 0; i < required.Columns.Count; i++)
        {
            var p = provided.Columns[i];
            var r = required.Columns[i];
            if (p.Direction != r.Direction || p.NullsFirst != r.NullsFirst)
            {
                return false;
            }

            if (!AreEquivalent(p.ColumnName, r.ColumnName))
            {
                return false;
            }
        }

        return true;
    }

    public int PropagateToChild(int parentGroupId, int childGroupId, IReadOnlySet<string> childAvailableColumns)
    {
        if (childGroupId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(childGroupId));
        }

        ArgumentNullException.ThrowIfNull(childAvailableColumns);
        if (!_ordersByGroup.TryGetValue(parentGroupId, out var parentOrders))
        {
            return 0;
        }

        var propagatedCount = 0;
        foreach (var entry in parentOrders)
        {
            var canSatisfy = entry.Requirement.Columns.All(col =>
                childAvailableColumns.Any(avail => AreEquivalent(avail, col.ColumnName)));
            if (!canSatisfy)
            {
                continue;
            }

            var beforeCount = _ordersByGroup.TryGetValue(childGroupId, out var before) ? before.Count : 0;
            TrackRequirement(childGroupId, entry.Requirement, OrderSourceKind.Propagated, Math.Max(1, entry.Priority - 1));
            var afterCount = _ordersByGroup[childGroupId].Count;
            if (afterCount > beforeCount)
            {
                propagatedCount++;
            }
        }

        return propagatedCount;
    }

    public int PruneSubsumedOrders(int groupId)
    {
        if (!_ordersByGroup.TryGetValue(groupId, out var list) || list.Count <= 1)
        {
            return 0;
        }

        var kept = new List<TrackedOrderEntry>();
        var removed = 0;
        foreach (var candidate in list.OrderByDescending(e => e.Requirement.Columns.Count).ThenByDescending(e => e.Priority))
        {
            var isSubsumed = kept.Any(existing => IsPrefixSatisfied(existing.Requirement, candidate.Requirement));
            if (isSubsumed)
            {
                removed++;
                continue;
            }

            kept.Add(candidate);
        }

        _ordersByGroup[groupId] = kept;
        return removed;
    }

    private bool AreEquivalentOrders(SortOrderRequirement left, SortOrderRequirement right)
    {
        if (left.Columns.Count != right.Columns.Count)
        {
            return false;
        }

        return IsPrefixSatisfied(left, right);
    }

    private string FindRoot(string column)
    {
        if (!_equivalenceParent.TryGetValue(column, out var parent))
        {
            return column;
        }

        var root = parent;
        while (_equivalenceParent.TryGetValue(root, out var next) && !string.Equals(next, root, StringComparison.OrdinalIgnoreCase))
        {
            root = next;
        }

        _equivalenceParent[column] = root;
        return root;
    }
}
