using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Graph.Traversal;

public sealed record ComponentSummary(
    string Root,
    int Size,
    IReadOnlyList<string> Members);

public sealed class ConnectedComponentsUnionFind
{
    private readonly Dictionary<string, string> _parent;
    private readonly Dictionary<string, int> _rank;
    private readonly Dictionary<string, int> _size;
    private int _componentCount;

    public ConnectedComponentsUnionFind()
    {
        _parent = new Dictionary<string, string>(StringComparer.Ordinal);
        _rank = new Dictionary<string, int>(StringComparer.Ordinal);
        _size = new Dictionary<string, int>(StringComparer.Ordinal);
        _componentCount = 0;
    }

    public int VertexCount => _parent.Count;
    public int ComponentCount => _componentCount;

    public static ConnectedComponentsUnionFind BuildFromEdges(
        IEnumerable<(string Source, string Target)> edges,
        IEnumerable<string>? isolatedVertices = null)
    {
        ArgumentNullException.ThrowIfNull(edges);
        var dsu = new ConnectedComponentsUnionFind();

        if (isolatedVertices is not null)
        {
            foreach (string vertex in isolatedVertices)
            {
                dsu.AddVertex(vertex);
            }
        }

        foreach (var (source, target) in edges)
        {
            dsu.AddEdge(source, target);
        }

        return dsu;
    }

    public bool AddVertex(string vertex)
    {
        ValidateVertex(vertex, nameof(vertex));
        if (_parent.ContainsKey(vertex))
        {
            return false;
        }

        _parent[vertex] = vertex;
        _rank[vertex] = 0;
        _size[vertex] = 1;
        _componentCount++;
        return true;
    }

    public bool AddEdge(string first, string second)
    {
        ValidateVertex(first, nameof(first));
        ValidateVertex(second, nameof(second));

        AddVertex(first);
        AddVertex(second);

        string rootA = FindRootInternal(first);
        string rootB = FindRootInternal(second);
        if (string.Equals(rootA, rootB, StringComparison.Ordinal))
        {
            return false;
        }

        int rankA = _rank[rootA];
        int rankB = _rank[rootB];

        if (rankA < rankB)
        {
            _parent[rootA] = rootB;
            _size[rootB] += _size[rootA];
        }
        else if (rankA > rankB)
        {
            _parent[rootB] = rootA;
            _size[rootA] += _size[rootB];
        }
        else
        {
            string chosenRoot = string.CompareOrdinal(rootA, rootB) <= 0 ? rootA : rootB;
            string mergedRoot = string.Equals(chosenRoot, rootA, StringComparison.Ordinal) ? rootB : rootA;
            _parent[mergedRoot] = chosenRoot;
            _size[chosenRoot] += _size[mergedRoot];
            _rank[chosenRoot]++;
        }

        _componentCount--;
        return true;
    }

    public string Find(string vertex)
    {
        ValidateVertex(vertex, nameof(vertex));
        if (!_parent.ContainsKey(vertex))
        {
            throw new KeyNotFoundException($"Vertex '{vertex}' does not exist in the disjoint set.");
        }

        return FindRootInternal(vertex);
    }

    public bool TryFind(string vertex, out string? root)
    {
        ValidateVertex(vertex, nameof(vertex));
        if (!_parent.ContainsKey(vertex))
        {
            root = null;
            return false;
        }

        root = FindRootInternal(vertex);
        return true;
    }

    public bool AreConnected(string first, string second)
    {
        ValidateVertex(first, nameof(first));
        ValidateVertex(second, nameof(second));

        if (!_parent.ContainsKey(first) || !_parent.ContainsKey(second))
        {
            return false;
        }

        return string.Equals(FindRootInternal(first), FindRootInternal(second), StringComparison.Ordinal);
    }

    public int GetComponentSize(string vertex)
    {
        string root = Find(vertex);
        return _size[root];
    }

    public IReadOnlyList<string> GetComponentMembers(string vertex)
    {
        string targetRoot = Find(vertex);
        var members = new List<string>();

        foreach (string candidate in _parent.Keys)
        {
            if (string.Equals(FindRootInternal(candidate), targetRoot, StringComparison.Ordinal))
            {
                members.Add(candidate);
            }
        }

        members.Sort(StringComparer.Ordinal);
        return members;
    }

    public IReadOnlyList<ComponentSummary> GetAllComponents()
    {
        var grouped = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        foreach (string vertex in _parent.Keys)
        {
            string root = FindRootInternal(vertex);
            if (!grouped.TryGetValue(root, out var members))
            {
                members = new List<string>();
                grouped[root] = members;
            }

            members.Add(vertex);
        }

        var summaries = new List<ComponentSummary>(grouped.Count);
        foreach (var (root, members) in grouped)
        {
            members.Sort(StringComparer.Ordinal);
            summaries.Add(new ComponentSummary(root, members.Count, members));
        }

        summaries.Sort((a, b) =>
        {
            int sizeCmp = b.Size.CompareTo(a.Size);
            return sizeCmp != 0 ? sizeCmp : string.CompareOrdinal(a.Root, b.Root);
        });

        return summaries;
    }

    public IReadOnlyList<(string Source, string Target)> SelectSpanningForestEdges(
        IEnumerable<(string Source, string Target)> candidateEdges)
    {
        ArgumentNullException.ThrowIfNull(candidateEdges);
        var scratch = new ConnectedComponentsUnionFind();

        foreach (string vertex in _parent.Keys)
        {
            scratch.AddVertex(vertex);
        }

        foreach (string vertex in _parent.Keys)
        {
            scratch.AddEdge(vertex, FindRootInternal(vertex));
        }

        var selected = new List<(string Source, string Target)>();
        foreach (var (source, target) in candidateEdges)
        {
            if (scratch.AddEdge(source, target))
            {
                selected.Add((source, target));
            }
        }

        return selected;
    }

    public IReadOnlyDictionary<string, string> ExportPartitionMap()
    {
        var map = new Dictionary<string, string>(_parent.Count, StringComparer.Ordinal);
        foreach (string vertex in _parent.Keys.OrderBy(v => v, StringComparer.Ordinal))
        {
            map[vertex] = FindRootInternal(vertex);
        }

        return map;
    }

    private string FindRootInternal(string vertex)
    {
        string root = vertex;
        while (!string.Equals(_parent[root], root, StringComparison.Ordinal))
        {
            root = _parent[root];
        }

        string current = vertex;
        while (!string.Equals(current, root, StringComparison.Ordinal))
        {
            string next = _parent[current];
            _parent[current] = root;
            current = next;
        }

        return root;
    }

    private static void ValidateVertex(string vertex, string paramName)
    {
        if (string.IsNullOrWhiteSpace(vertex))
        {
            throw new ArgumentException("Vertex identifier cannot be null, empty, or whitespace.", paramName);
        }
    }
}
