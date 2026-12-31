using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Optimizer.Cascades;

public sealed record MemoGroupExpression(
    int ExpressionId,
    int GroupId,
    string OperatorKind,
    string Signature,
    IReadOnlyList<int> ChildGroupIds,
    bool IsPhysical)
{
    public string ComputeFingerprint(Func<int, int> canonicalizer)
    {
        ArgumentNullException.ThrowIfNull(canonicalizer);
        var children = ChildGroupIds.Count == 0
            ? string.Empty
            : string.Join(",", ChildGroupIds.Select(canonicalizer));
        var mode = IsPhysical ? "P" : "L";
        return $"{mode}|{OperatorKind}|{Signature}|[{children}]";
    }
}

public sealed record MemoWinningPlan(
    int GroupId,
    string PropertyKey,
    int ExpressionId,
    double TotalCost,
    double EstimatedRows);

public sealed record MemoStatistics(
    int ActiveGroupCount,
    int MergedGroupCount,
    int TotalExpressionCount,
    int PhysicalExpressionCount,
    int WinningPlanCount,
    int DeduplicatedInsertCount);

public sealed class MemoGroup
{
    private readonly List<MemoGroupExpression> _expressions = new();
    private readonly Dictionary<string, MemoWinningPlan> _winners = new(StringComparer.Ordinal);

    public MemoGroup(int groupId, double estimatedRows)
    {
        if (groupId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(groupId), "Group ID must be non-negative.");
        }

        if (double.IsNaN(estimatedRows) || double.IsInfinity(estimatedRows) || estimatedRows < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(estimatedRows), "Estimated rows must be finite and non-negative.");
        }

        GroupId = groupId;
        EstimatedRows = estimatedRows;
    }

    public int GroupId { get; }
    public double EstimatedRows { get; internal set; }
    public IReadOnlyList<MemoGroupExpression> Expressions => _expressions;
    public IReadOnlyDictionary<string, MemoWinningPlan> Winners => _winners;

    internal void AddExpression(MemoGroupExpression expression)
    {
        _expressions.Add(expression);
    }

    internal void ReplaceExpressions(IEnumerable<MemoGroupExpression> expressions)
    {
        _expressions.Clear();
        _expressions.AddRange(expressions);
    }

    internal void SetWinner(MemoWinningPlan winner)
    {
        _winners[winner.PropertyKey] = winner;
    }
}

public sealed class PlanMemoGroupContainer
{
    private readonly Dictionary<int, MemoGroup> _groups = new();
    private readonly Dictionary<int, int> _redirects = new();
    private readonly Dictionary<string, int> _fingerprintToExpressionId = new(StringComparer.Ordinal);
    private readonly Dictionary<int, MemoGroupExpression> _expressionsById = new();
    private int _nextGroupId;
    private int _nextExpressionId;
    private int _deduplicatedInsertCount;

    public int CreateGroup(double estimatedRows = 0.0)
    {
        var id = _nextGroupId++;
        var group = new MemoGroup(id, estimatedRows);
        _groups[id] = group;
        return id;
    }

    public int ResolveCanonicalGroupId(int groupId)
    {
        if (groupId < 0 || groupId >= _nextGroupId)
        {
            throw new KeyNotFoundException($"Memo group {groupId} does not exist.");
        }

        var current = groupId;
        while (_redirects.TryGetValue(current, out var parent))
        {
            current = parent;
        }

        var node = groupId;
        while (_redirects.TryGetValue(node, out var next) && next != current)
        {
            _redirects[node] = current;
            node = next;
        }

        return current;
    }

    public bool TryGetGroup(int groupId, out MemoGroup? group)
    {
        if (groupId < 0 || groupId >= _nextGroupId)
        {
            group = null;
            return false;
        }

        var canonical = ResolveCanonicalGroupId(groupId);
        return _groups.TryGetValue(canonical, out group);
    }

    public MemoGroupExpression InsertExpression(
        int groupId,
        string operatorKind,
        string signature,
        IReadOnlyList<int>? childGroupIds = null,
        bool isPhysical = false)
    {
        if (string.IsNullOrWhiteSpace(operatorKind))
        {
            throw new ArgumentException("Operator kind must not be null or whitespace.", nameof(operatorKind));
        }

        if (signature is null)
        {
            throw new ArgumentNullException(nameof(signature));
        }

        var canonicalGroupId = ResolveCanonicalGroupId(groupId);
        var normalizedChildren = childGroupIds is null || childGroupIds.Count == 0
            ? Array.Empty<int>()
            : childGroupIds.Select(ResolveCanonicalGroupId).ToArray();

        var candidate = new MemoGroupExpression(
            ExpressionId: -1,
            GroupId: canonicalGroupId,
            OperatorKind: operatorKind.Trim(),
            Signature: signature,
            ChildGroupIds: normalizedChildren,
            IsPhysical: isPhysical);

        var fingerprint = candidate.ComputeFingerprint(ResolveCanonicalGroupId);
        if (_fingerprintToExpressionId.TryGetValue(fingerprint, out var existingId) &&
            _expressionsById.TryGetValue(existingId, out var existing))
        {
            _deduplicatedInsertCount++;
            return existing;
        }

        var expressionId = _nextExpressionId++;
        var stored = candidate with { ExpressionId = expressionId };
        _expressionsById[expressionId] = stored;
        _fingerprintToExpressionId[fingerprint] = expressionId;
        _groups[canonicalGroupId].AddExpression(stored);
        return stored;
    }

    public int MergeGroups(int sourceGroupId, int targetGroupId)
    {
        var sourceId = ResolveCanonicalGroupId(sourceGroupId);
        var targetId = ResolveCanonicalGroupId(targetGroupId);
        if (sourceId == targetId)
        {
            return targetId;
        }

        var sourceGroup = _groups[sourceId];
        var targetGroup = _groups[targetId];
        _redirects[sourceId] = targetId;
        _groups.Remove(sourceId);

        if (sourceGroup.EstimatedRows > 0.0 && targetGroup.EstimatedRows == 0.0)
        {
            targetGroup.EstimatedRows = sourceGroup.EstimatedRows;
        }
        else if (sourceGroup.EstimatedRows > 0.0 && targetGroup.EstimatedRows > 0.0)
        {
            targetGroup.EstimatedRows = Math.Min(sourceGroup.EstimatedRows, targetGroup.EstimatedRows);
        }

        foreach (var winner in sourceGroup.Winners.Values)
        {
            var migrated = winner with { GroupId = targetId };
            if (!targetGroup.Winners.TryGetValue(winner.PropertyKey, out var currentWinner) ||
                migrated.TotalCost < currentWinner.TotalCost)
            {
                targetGroup.SetWinner(migrated);
            }
        }

        RecanonicalizeAllExpressions(sourceId, targetId);
        return targetId;
    }

    public void RecordWinner(int groupId, string propertyKey, int expressionId, double totalCost, double estimatedRows)
    {
        if (string.IsNullOrWhiteSpace(propertyKey))
        {
            throw new ArgumentException("Property key must not be null or whitespace.", nameof(propertyKey));
        }

        if (double.IsNaN(totalCost) || double.IsInfinity(totalCost) || totalCost < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(totalCost), "Cost must be finite and non-negative.");
        }

        if (double.IsNaN(estimatedRows) || double.IsInfinity(estimatedRows) || estimatedRows < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(estimatedRows), "Estimated rows must be finite and non-negative.");
        }

        var canonicalGroupId = ResolveCanonicalGroupId(groupId);
        if (!_expressionsById.TryGetValue(expressionId, out var expr) || ResolveCanonicalGroupId(expr.GroupId) != canonicalGroupId)
        {
            throw new InvalidOperationException($"Expression {expressionId} does not belong to group {canonicalGroupId}.");
        }

        var group = _groups[canonicalGroupId];
        if (!group.Winners.TryGetValue(propertyKey, out var existing) || totalCost < existing.TotalCost)
        {
            group.SetWinner(new MemoWinningPlan(canonicalGroupId, propertyKey, expressionId, totalCost, estimatedRows));
        }
    }

    public bool TryGetWinner(int groupId, string propertyKey, out MemoWinningPlan? winner)
    {
        if (string.IsNullOrWhiteSpace(propertyKey) || !TryGetGroup(groupId, out var group) || group is null)
        {
            winner = null;
            return false;
        }

        return group.Winners.TryGetValue(propertyKey, out winner);
    }

    public IReadOnlyList<MemoGroupExpression> GetExpressions(int groupId, bool physicalOnly = false)
    {
        var canonicalGroupId = ResolveCanonicalGroupId(groupId);
        var expressions = _groups[canonicalGroupId].Expressions;
        return physicalOnly ? expressions.Where(e => e.IsPhysical).ToArray() : expressions.ToArray();
    }

    public bool ContainsCycle()
    {
        var state = new Dictionary<int, int>();
        foreach (var groupId in _groups.Keys)
        {
            if (HasCycleDfs(groupId, state))
            {
                return true;
            }
        }

        return false;
    }

    public MemoStatistics ComputeMemoStats()
    {
        var totalExprs = _expressionsById.Count;
        var physicalExprs = _expressionsById.Values.Count(e => e.IsPhysical);
        var winners = _groups.Values.Sum(g => g.Winners.Count);
        return new MemoStatistics(
            ActiveGroupCount: _groups.Count,
            MergedGroupCount: _redirects.Count,
            TotalExpressionCount: totalExprs,
            PhysicalExpressionCount: physicalExprs,
            WinningPlanCount: winners,
            DeduplicatedInsertCount: _deduplicatedInsertCount);
    }

    private void RecanonicalizeAllExpressions(int mergedSourceId, int targetId)
    {
        _fingerprintToExpressionId.Clear();
        var activeGroupIds = _groups.Keys.ToArray();
        foreach (var groupId in activeGroupIds)
        {
            var group = _groups[groupId];
            var updated = new List<MemoGroupExpression>();
            IEnumerable<MemoGroupExpression> sourceExpressions = group.Expressions;
            if (groupId == targetId)
            {
                sourceExpressions = sourceExpressions.Concat(
                    _expressionsById.Values.Where(e => e.GroupId == mergedSourceId));
            }

            foreach (var expr in sourceExpressions)
            {
                var normalizedChildren = expr.ChildGroupIds.Count == 0
                    ? Array.Empty<int>()
                    : expr.ChildGroupIds.Select(ResolveCanonicalGroupId).ToArray();
                var remapped = expr with
                {
                    GroupId = groupId,
                    ChildGroupIds = normalizedChildren
                };
                var fingerprint = remapped.ComputeFingerprint(ResolveCanonicalGroupId);
                if (_fingerprintToExpressionId.ContainsKey(fingerprint))
                {
                    _expressionsById.Remove(expr.ExpressionId);
                    _deduplicatedInsertCount++;
                    continue;
                }

                _fingerprintToExpressionId[fingerprint] = remapped.ExpressionId;
                _expressionsById[remapped.ExpressionId] = remapped;
                updated.Add(remapped);
            }

            group.ReplaceExpressions(updated);
        }
    }

    private bool HasCycleDfs(int groupId, Dictionary<int, int> state)
    {
        if (state.TryGetValue(groupId, out var visitState))
        {
            return visitState == 1;
        }

        state[groupId] = 1;
        if (_groups.TryGetValue(groupId, out var group))
        {
            foreach (var expr in group.Expressions)
            {
                foreach (var childId in expr.ChildGroupIds)
                {
                    var canonicalChild = ResolveCanonicalGroupId(childId);
                    if (HasCycleDfs(canonicalChild, state))
                    {
                        return true;
                    }
                }
            }
        }

        state[groupId] = 2;
        return false;
    }
}
