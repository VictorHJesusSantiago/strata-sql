using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Sql.Binder;

public enum SubqueryKind
{
    Scalar,
    Exists,
    In,
    DerivedTable,
    Lateral
}

public sealed record CorrelatedReference(
    string? Qualifier,
    string ColumnName,
    int SourceDepth,
    int TargetDepth,
    int DepthDistance,
    bool IsLateralAllowed);

public sealed record SubqueryBindingReport(
    string SubqueryId,
    SubqueryKind Kind,
    bool IsCorrelated,
    string CorrelationLevel,
    IReadOnlyList<CorrelatedReference> References,
    IReadOnlyList<string> Errors);

public sealed class SubqueryCorrelationBinder
{
    private readonly ScopeAliasResolver _scopeResolver;
    private readonly Dictionary<string, IReadOnlyList<CorrelatedReference>> _dependencies = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _graph = new(StringComparer.OrdinalIgnoreCase);

    public SubqueryCorrelationBinder(ScopeAliasResolver scopeResolver, int maxCorrelationDepth = 8)
    {
        _scopeResolver = scopeResolver ?? throw new ArgumentNullException(nameof(scopeResolver));
        if (maxCorrelationDepth < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCorrelationDepth), "Max correlation depth must be at least 1.");
        }

        MaxCorrelationDepth = maxCorrelationDepth;
    }

    public int MaxCorrelationDepth { get; }

    public SubqueryBindingReport BindSubquery(
        string subqueryId,
        SubqueryKind kind,
        int currentDepth,
        IEnumerable<string> columnReferences,
        IEnumerable<string> localAliases,
        IEnumerable<string>? localColumns = null)
    {
        if (string.IsNullOrWhiteSpace(subqueryId))
        {
            throw new ArgumentException("Subquery ID must not be null or whitespace.", nameof(subqueryId));
        }

        ArgumentNullException.ThrowIfNull(columnReferences);
        ArgumentNullException.ThrowIfNull(localAliases);

        var localAliasSet = new HashSet<string>(localAliases.Where(static a => !string.IsNullOrWhiteSpace(a)).Select(static a => a.Trim()), StringComparer.OrdinalIgnoreCase);
        var localColumnSet = new HashSet<string>(
            (localColumns ?? Array.Empty<string>()).Where(static c => !string.IsNullOrWhiteSpace(c)).Select(static c => c.Trim()),
            StringComparer.OrdinalIgnoreCase);

        var correlated = new List<CorrelatedReference>();
        var errors = new List<string>();

        foreach (var rawRef in columnReferences)
        {
            if (string.IsNullOrWhiteSpace(rawRef))
            {
                continue;
            }

            var trimmed = rawRef.Trim();
            var dotIndex = trimmed.IndexOf('.');
            if (dotIndex > 0 && dotIndex < trimmed.Length - 1)
            {
                var qualifier = trimmed[..dotIndex].Trim();
                var column = trimmed[(dotIndex + 1)..].Trim();
                if (localAliasSet.Contains(qualifier))
                {
                    continue;
                }

                BindQualifiedOuterReference(subqueryId, kind, currentDepth, qualifier, column, correlated, errors);
            }
            else if (!localColumnSet.Contains(trimmed))
            {
                BindUnqualifiedOuterReference(subqueryId, kind, currentDepth, trimmed, correlated, errors);
            }
        }

        _dependencies[subqueryId] = correlated;
        _graph.TryAdd(subqueryId, new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        var level = ClassifyCorrelation(correlated);
        return new SubqueryBindingReport(subqueryId, kind, correlated.Count > 0, level, correlated, errors);
    }

    public static string ClassifyCorrelation(IReadOnlyList<CorrelatedReference> references)
    {
        ArgumentNullException.ThrowIfNull(references);
        if (references.Count == 0)
        {
            return "Uncorrelated";
        }

        return references.Any(static r => r.DepthDistance > 1)
            ? "MultiLevelCorrelated"
            : "Correlated";
    }

    public IReadOnlyList<CorrelatedReference> GetOuterDependencies(string subqueryId)
    {
        return _dependencies.TryGetValue(subqueryId, out var refs)
            ? refs
            : Array.Empty<CorrelatedReference>();
    }

    public void RegisterDependency(string fromSubqueryId, string toSubqueryId)
    {
        if (string.IsNullOrWhiteSpace(fromSubqueryId) || string.IsNullOrWhiteSpace(toSubqueryId))
        {
            throw new ArgumentException("Subquery IDs must not be null or whitespace.");
        }

        if (!_graph.TryGetValue(fromSubqueryId, out var edges))
        {
            edges = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _graph[fromSubqueryId] = edges;
        }

        edges.Add(toSubqueryId);
        _graph.TryAdd(toSubqueryId, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
    }

    public bool HasCyclicDependency()
    {
        var state = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in _graph.Keys)
        {
            if (state.GetValueOrDefault(node) == 0 && DfsHasCycle(node, state))
            {
                return true;
            }
        }

        return false;
    }

    public IReadOnlyList<string> BuildExecutionOrder()
    {
        var state = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>(_graph.Count);

        foreach (var node in _graph.Keys.OrderBy(static k => k, StringComparer.OrdinalIgnoreCase))
        {
            if (state.GetValueOrDefault(node) == 0)
            {
                DfsTopological(node, state, order);
            }
        }

        return order;
    }

    public void Clear()
    {
        _dependencies.Clear();
        _graph.Clear();
    }

    private void BindQualifiedOuterReference(
        string subqueryId,
        SubqueryKind kind,
        int currentDepth,
        string qualifier,
        string column,
        List<CorrelatedReference> correlated,
        List<string> errors)
    {
        if (!_scopeResolver.TryResolve(qualifier, out var outerEntry) || outerEntry is null)
        {
            errors.Add($"Subquery '{subqueryId}': unresolved qualifier '{qualifier}' in '{qualifier}.{column}'.");
            return;
        }

        if (outerEntry.Depth >= currentDepth)
        {
            return;
        }

        if (!outerEntry.Columns.Contains(column, StringComparer.OrdinalIgnoreCase))
        {
            errors.Add($"Subquery '{subqueryId}': outer alias '{qualifier}' does not expose column '{column}'.");
            return;
        }

        var distance = currentDepth - outerEntry.Depth;
        ValidateCorrelationRule(subqueryId, kind, $"{qualifier}.{column}", distance, errors);
        correlated.Add(new CorrelatedReference(outerEntry.Alias, column, currentDepth, outerEntry.Depth, distance, kind == SubqueryKind.Lateral));
    }

    private void BindUnqualifiedOuterReference(
        string subqueryId,
        SubqueryKind kind,
        int currentDepth,
        string column,
        List<CorrelatedReference> correlated,
        List<string> errors)
    {
        var matches = _scopeResolver.FindSourcesByColumn(column, includeCurrentScope: false)
            .Where(e => e.Depth < currentDepth)
            .ToArray();

        if (matches.Length == 0)
        {
            errors.Add($"Subquery '{subqueryId}': column '{column}' was not found locally or in any enclosing scope.");
            return;
        }

        var nearestDepth = matches.Max(static m => m.Depth);
        var nearest = matches.Where(m => m.Depth == nearestDepth).ToArray();
        if (nearest.Length > 1)
        {
            errors.Add($"Subquery '{subqueryId}': ambiguous outer column '{column}' at depth {nearestDepth}.");
            return;
        }

        var target = nearest[0];
        var distance = currentDepth - target.Depth;
        ValidateCorrelationRule(subqueryId, kind, column, distance, errors);
        correlated.Add(new CorrelatedReference(target.Alias, column, currentDepth, target.Depth, distance, kind == SubqueryKind.Lateral));
    }

    private void ValidateCorrelationRule(
        string subqueryId,
        SubqueryKind kind,
        string reference,
        int distance,
        List<string> errors)
    {
        if (kind == SubqueryKind.DerivedTable)
        {
            errors.Add($"Subquery '{subqueryId}': non-lateral derived table cannot reference outer column '{reference}'.");
        }

        if (distance > MaxCorrelationDepth)
        {
            errors.Add($"Subquery '{subqueryId}': correlation depth {distance} for '{reference}' exceeds maximum {MaxCorrelationDepth}.");
        }
    }

    private bool DfsHasCycle(string node, Dictionary<string, int> state)
    {
        state[node] = 1;
        if (_graph.TryGetValue(node, out var neighbors))
        {
            foreach (var neighbor in neighbors)
            {
                var neighborState = state.GetValueOrDefault(neighbor);
                if (neighborState == 1 || (neighborState == 0 && DfsHasCycle(neighbor, state)))
                {
                    return true;
                }
            }
        }

        state[node] = 2;
        return false;
    }

    private void DfsTopological(string node, Dictionary<string, int> state, List<string> order)
    {
        state[node] = 1;
        if (_graph.TryGetValue(node, out var neighbors))
        {
            foreach (var neighbor in neighbors.OrderBy(static n => n, StringComparer.OrdinalIgnoreCase))
            {
                var neighborState = state.GetValueOrDefault(neighbor);
                if (neighborState == 1)
                {
                    throw new InvalidOperationException($"Cyclic subquery dependency detected involving '{node}' and '{neighbor}'.");
                }

                if (neighborState == 0)
                {
                    DfsTopological(neighbor, state, order);
                }
            }
        }

        state[node] = 2;
        order.Add(node);
    }
}
