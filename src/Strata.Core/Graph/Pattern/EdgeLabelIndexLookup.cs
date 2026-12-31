using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Graph.Pattern;

public sealed record IndexedEdge(
    string EdgeId,
    string SourceId,
    string TargetId,
    string Label,
    IReadOnlyDictionary<string, string>? Properties = null);

public sealed class EdgeLabelIndexLookup
{
    private readonly StringComparer _comparer;
    private readonly Dictionary<string, IndexedEdge> _byId;
    private readonly Dictionary<string, List<IndexedEdge>> _byLabel;
    private readonly Dictionary<string, List<IndexedEdge>> _outgoing;
    private readonly Dictionary<string, List<IndexedEdge>> _incoming;
    private readonly Dictionary<(string NodeId, string Label), List<IndexedEdge>> _outgoingByLabel;
    private readonly Dictionary<(string NodeId, string Label), List<IndexedEdge>> _incomingByLabel;

    public EdgeLabelIndexLookup(StringComparer? comparer = null)
    {
        _comparer = comparer ?? StringComparer.Ordinal;
        var tupleComparer = new NodeLabelComparer(_comparer);
        _byId = new Dictionary<string, IndexedEdge>(_comparer);
        _byLabel = new Dictionary<string, List<IndexedEdge>>(_comparer);
        _outgoing = new Dictionary<string, List<IndexedEdge>>(_comparer);
        _incoming = new Dictionary<string, List<IndexedEdge>>(_comparer);
        _outgoingByLabel = new Dictionary<(string NodeId, string Label), List<IndexedEdge>>(tupleComparer);
        _incomingByLabel = new Dictionary<(string NodeId, string Label), List<IndexedEdge>>(tupleComparer);
    }

    public int TotalEdgeCount => _byId.Count;

    public void Add(IndexedEdge edge)
    {
        ArgumentNullException.ThrowIfNull(edge);
        ValidateIdentifier(edge.EdgeId, nameof(edge.EdgeId));
        ValidateIdentifier(edge.SourceId, nameof(edge.SourceId));
        ValidateIdentifier(edge.TargetId, nameof(edge.TargetId));
        ValidateIdentifier(edge.Label, nameof(edge.Label));

        if (!_byId.TryAdd(edge.EdgeId, edge))
        {
            throw new InvalidOperationException($"Edge '{edge.EdgeId}' is already indexed.");
        }

        AddToBucket(_byLabel, edge.Label, edge);
        AddToBucket(_outgoing, edge.SourceId, edge);
        AddToBucket(_incoming, edge.TargetId, edge);
        AddToBucket(_outgoingByLabel, (edge.SourceId, edge.Label), edge);
        AddToBucket(_incomingByLabel, (edge.TargetId, edge.Label), edge);
    }

    public void AddRange(IEnumerable<IndexedEdge> edges)
    {
        ArgumentNullException.ThrowIfNull(edges);
        foreach (var edge in edges)
        {
            Add(edge);
        }
    }

    public bool Remove(string edgeId)
    {
        ValidateIdentifier(edgeId, nameof(edgeId));
        if (!_byId.Remove(edgeId, out var edge))
        {
            return false;
        }

        RemoveFromBucket(_byLabel, edge.Label, edge);
        RemoveFromBucket(_outgoing, edge.SourceId, edge);
        RemoveFromBucket(_incoming, edge.TargetId, edge);
        RemoveFromBucket(_outgoingByLabel, (edge.SourceId, edge.Label), edge);
        RemoveFromBucket(_incomingByLabel, (edge.TargetId, edge.Label), edge);
        return true;
    }

    public bool TryGetEdge(string edgeId, out IndexedEdge? edge)
    {
        ValidateIdentifier(edgeId, nameof(edgeId));
        return _byId.TryGetValue(edgeId, out edge);
    }

    public IReadOnlyList<IndexedEdge> GetByLabel(string label)
    {
        ValidateIdentifier(label, nameof(label));
        return _byLabel.TryGetValue(label, out var edges) ? edges.ToArray() : Array.Empty<IndexedEdge>();
    }

    public IReadOnlyList<IndexedEdge> GetOutgoing(string sourceId, string? label = null)
    {
        ValidateIdentifier(sourceId, nameof(sourceId));
        if (label is not null)
        {
            ValidateIdentifier(label, nameof(label));
            return _outgoingByLabel.TryGetValue((sourceId, label), out var labeled)
                ? labeled.ToArray()
                : Array.Empty<IndexedEdge>();
        }

        return _outgoing.TryGetValue(sourceId, out var all) ? all.ToArray() : Array.Empty<IndexedEdge>();
    }

    public IReadOnlyList<IndexedEdge> GetIncoming(string targetId, string? label = null)
    {
        ValidateIdentifier(targetId, nameof(targetId));
        if (label is not null)
        {
            ValidateIdentifier(label, nameof(label));
            return _incomingByLabel.TryGetValue((targetId, label), out var labeled)
                ? labeled.ToArray()
                : Array.Empty<IndexedEdge>();
        }

        return _incoming.TryGetValue(targetId, out var all) ? all.ToArray() : Array.Empty<IndexedEdge>();
    }

    public IReadOnlyList<string> GetLabels()
    {
        return _byLabel.Keys.OrderBy(k => k, _comparer).ToArray();
    }

    public int CountByLabel(string label)
    {
        ValidateIdentifier(label, nameof(label));
        return _byLabel.TryGetValue(label, out var edges) ? edges.Count : 0;
    }

    public IReadOnlyList<IndexedEdge> FilterByProperty(string label, string propertyKey, string propertyValue)
    {
        ValidateIdentifier(label, nameof(label));
        ValidateIdentifier(propertyKey, nameof(propertyKey));
        ArgumentNullException.ThrowIfNull(propertyValue);

        if (!_byLabel.TryGetValue(label, out var edges))
        {
            return Array.Empty<IndexedEdge>();
        }

        var result = new List<IndexedEdge>();
        foreach (var edge in edges)
        {
            if (edge.Properties is not null &&
                edge.Properties.TryGetValue(propertyKey, out var actual) &&
                _comparer.Equals(actual, propertyValue))
            {
                result.Add(edge);
            }
        }

        return result;
    }

    public void Clear()
    {
        _byId.Clear();
        _byLabel.Clear();
        _outgoing.Clear();
        _incoming.Clear();
        _outgoingByLabel.Clear();
        _incomingByLabel.Clear();
    }

    private static void ValidateIdentifier(string value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("Value cannot be null, empty, or whitespace.", paramName);
        }
    }

    private static void AddToBucket<TKey>(Dictionary<TKey, List<IndexedEdge>> dict, TKey key, IndexedEdge edge)
        where TKey : notnull
    {
        if (!dict.TryGetValue(key, out var list))
        {
            list = new List<IndexedEdge>();
            dict[key] = list;
        }

        list.Add(edge);
    }

    private static void RemoveFromBucket<TKey>(Dictionary<TKey, List<IndexedEdge>> dict, TKey key, IndexedEdge edge)
        where TKey : notnull
    {
        if (!dict.TryGetValue(key, out var list))
        {
            return;
        }

        list.Remove(edge);
        if (list.Count == 0)
        {
            dict.Remove(key);
        }
    }

    private sealed class NodeLabelComparer : IEqualityComparer<(string NodeId, string Label)>
    {
        private readonly StringComparer _inner;

        public NodeLabelComparer(StringComparer inner)
        {
            _inner = inner;
        }

        public bool Equals((string NodeId, string Label) x, (string NodeId, string Label) y)
        {
            return _inner.Equals(x.NodeId, y.NodeId) && _inner.Equals(x.Label, y.Label);
        }

        public int GetHashCode((string NodeId, string Label) obj)
        {
            return HashCode.Combine(_inner.GetHashCode(obj.NodeId), _inner.GetHashCode(obj.Label));
        }
    }
}
