using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Graph.Traversal;

public sealed record CycleScanResult(
    bool HasCycle,
    IReadOnlyList<IReadOnlyList<string>> Cycles,
    IReadOnlyList<string> TopologicalOrder);

public sealed class DepthFirstCycleScanner
{
    private const byte Unvisited = 0;
    private const byte Visiting = 1;
    private const byte Visited = 2;

    private readonly Dictionary<string, List<string>> _adjacency;
    private readonly List<string> _vertices;
    private readonly bool _directed;

    public DepthFirstCycleScanner(IEnumerable<(string Source, string Target)> edges, bool directed = true)
    {
        ArgumentNullException.ThrowIfNull(edges);
        _directed = directed;
        var builder = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        foreach (var (source, target) in edges)
        {
            ValidateVertex(source, nameof(edges));
            ValidateVertex(target, nameof(edges));

            EnsureVertex(builder, source).Add(target);
            EnsureVertex(builder, target);

            if (!_directed && !string.Equals(source, target, StringComparison.Ordinal))
            {
                builder[target].Add(source);
            }
        }

        _vertices = builder.Keys.ToList();
        _vertices.Sort(StringComparer.Ordinal);
        _adjacency = new Dictionary<string, List<string>>(builder.Count, StringComparer.Ordinal);
        foreach (string vertex in _vertices)
        {
            var neighbors = builder[vertex].ToList();
            neighbors.Sort(StringComparer.Ordinal);
            _adjacency[vertex] = neighbors;
        }
    }

    public int VertexCount => _vertices.Count;
    public bool IsDirected => _directed;

    public bool HasCycle()
    {
        var state = new Dictionary<string, byte>(_vertices.Count, StringComparer.Ordinal);
        foreach (string vertex in _vertices)
        {
            state[vertex] = Unvisited;
        }

        var stack = new Stack<(string Node, string? Parent, int NextIndex)>();
        foreach (string start in _vertices)
        {
            if (state[start] != Unvisited)
            {
                continue;
            }

            state[start] = Visiting;
            stack.Push((start, null, 0));

            while (stack.Count > 0)
            {
                var (node, parent, nextIndex) = stack.Pop();
                var neighbors = _adjacency[node];
                if (nextIndex >= neighbors.Count)
                {
                    state[node] = Visited;
                    continue;
                }

                stack.Push((node, parent, nextIndex + 1));
                string neighbor = neighbors[nextIndex];

                if (!_directed && string.Equals(neighbor, node, StringComparison.Ordinal))
                {
                    return true;
                }

                if (!_directed && string.Equals(neighbor, parent, StringComparison.Ordinal))
                {
                    continue;
                }

                byte neighborState = state[neighbor];
                if (neighborState == Visiting)
                {
                    return true;
                }

                if (neighborState == Unvisited)
                {
                    state[neighbor] = Visiting;
                    stack.Push((neighbor, node, 0));
                }
            }
        }

        return false;
    }

    public CycleScanResult Scan(int maxCycles = 32)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCycles);

        var state = new Dictionary<string, byte>(_vertices.Count, StringComparer.Ordinal);
        foreach (string vertex in _vertices)
        {
            state[vertex] = Unvisited;
        }

        var cycles = new List<IReadOnlyList<string>>();
        var seenSignatures = new HashSet<string>(StringComparer.Ordinal);
        var postOrder = new List<string>(_vertices.Count);
        var path = new List<string>();
        var pathIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        var stack = new Stack<(string Node, string? Parent, int NextIndex)>();
        bool hasCycle = false;

        foreach (string start in _vertices)
        {
            if (state[start] != Unvisited)
            {
                continue;
            }

            state[start] = Visiting;
            pathIndex[start] = path.Count;
            path.Add(start);
            stack.Push((start, null, 0));

            while (stack.Count > 0)
            {
                var (node, parent, nextIndex) = stack.Pop();
                var neighbors = _adjacency[node];
                if (nextIndex >= neighbors.Count)
                {
                    state[node] = Visited;
                    pathIndex.Remove(node);
                    path.RemoveAt(path.Count - 1);
                    postOrder.Add(node);
                    continue;
                }

                stack.Push((node, parent, nextIndex + 1));
                string neighbor = neighbors[nextIndex];

                if (!_directed && string.Equals(neighbor, parent, StringComparison.Ordinal))
                {
                    continue;
                }

                byte neighborState = state[neighbor];
                if (neighborState == Visiting)
                {
                    hasCycle = true;
                    if (cycles.Count < maxCycles && pathIndex.TryGetValue(neighbor, out int loopStart))
                    {
                        var cycle = ExtractCanonicalCycle(path, loopStart);
                        string sig = string.Join("->", cycle);
                        if (seenSignatures.Add(sig))
                        {
                            cycles.Add(cycle);
                        }
                    }
                }
                else if (neighborState == Unvisited)
                {
                    state[neighbor] = Visiting;
                    pathIndex[neighbor] = path.Count;
                    path.Add(neighbor);
                    stack.Push((neighbor, node, 0));
                }
            }
        }

        IReadOnlyList<string> topo = Array.Empty<string>();
        if (_directed && !hasCycle)
        {
            postOrder.Reverse();
            topo = postOrder;
        }

        return new CycleScanResult(hasCycle, cycles, topo);
    }

    public bool TryGetTopologicalOrder(out IReadOnlyList<string> order)
    {
        if (!_directed)
        {
            order = Array.Empty<string>();
            return false;
        }

        var result = Scan(maxCycles: 1);
        order = result.TopologicalOrder;
        return !result.HasCycle;
    }

    public IReadOnlyList<IReadOnlyList<string>> FindCyclesFrom(string start, int maxCycles = 16)
    {
        ValidateVertex(start, nameof(start));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCycles);

        if (!_adjacency.ContainsKey(start))
        {
            return Array.Empty<IReadOnlyList<string>>();
        }

        var cycles = new List<IReadOnlyList<string>>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var path = new List<string> { start };
        var active = new Dictionary<string, int>(StringComparer.Ordinal) { [start] = 0 };
        var visited = new HashSet<string>(StringComparer.Ordinal);

        void Walk(string current, string? parent)
        {
            foreach (string neighbor in _adjacency[current])
            {
                if (cycles.Count >= maxCycles)
                {
                    return;
                }

                if (!_directed && string.Equals(neighbor, parent, StringComparison.Ordinal))
                {
                    continue;
                }

                if (active.TryGetValue(neighbor, out int loopStart))
                {
                    var cycle = ExtractCanonicalCycle(path, loopStart);
                    string sig = string.Join("->", cycle);
                    if (seen.Add(sig))
                    {
                        cycles.Add(cycle);
                    }
                }
                else if (!visited.Contains(neighbor))
                {
                    active[neighbor] = path.Count;
                    path.Add(neighbor);
                    Walk(neighbor, current);
                    path.RemoveAt(path.Count - 1);
                    active.Remove(neighbor);
                }
            }

            visited.Add(current);
        }

        Walk(start, null);
        return cycles;
    }

    public IReadOnlyList<IReadOnlyList<string>> FindStronglyConnectedComponents()
    {
        int nextIndex = 0;
        var indices = new Dictionary<string, int>(StringComparer.Ordinal);
        var lowLink = new Dictionary<string, int>(StringComparer.Ordinal);
        var onStack = new HashSet<string>(StringComparer.Ordinal);
        var tarjanStack = new Stack<string>();
        var components = new List<IReadOnlyList<string>>();

        void StrongConnect(string vertex)
        {
            indices[vertex] = nextIndex;
            lowLink[vertex] = nextIndex;
            nextIndex++;
            tarjanStack.Push(vertex);
            onStack.Add(vertex);

            foreach (string neighbor in _adjacency[vertex])
            {
                if (!indices.ContainsKey(neighbor))
                {
                    StrongConnect(neighbor);
                    lowLink[vertex] = Math.Min(lowLink[vertex], lowLink[neighbor]);
                }
                else if (onStack.Contains(neighbor))
                {
                    lowLink[vertex] = Math.Min(lowLink[vertex], indices[neighbor]);
                }
            }

            if (lowLink[vertex] == indices[vertex])
            {
                var component = new List<string>();
                while (true)
                {
                    string member = tarjanStack.Pop();
                    onStack.Remove(member);
                    component.Add(member);
                    if (string.Equals(member, vertex, StringComparison.Ordinal))
                    {
                        break;
                    }
                }

                component.Sort(StringComparer.Ordinal);
                components.Add(component);
            }
        }

        foreach (string vertex in _vertices)
        {
            if (!indices.ContainsKey(vertex))
            {
                StrongConnect(vertex);
            }
        }

        return components;
    }

    private static List<string> ExtractCanonicalCycle(List<string> path, int startIndex)
    {
        int length = path.Count - startIndex;
        int minOffset = 0;
        for (int i = 1; i < length; i++)
        {
            if (string.CompareOrdinal(path[startIndex + i], path[startIndex + minOffset]) < 0)
            {
                minOffset = i;
            }
        }

        var cycle = new List<string>(length);
        for (int i = 0; i < length; i++)
        {
            cycle.Add(path[startIndex + ((minOffset + i) % length)]);
        }

        return cycle;
    }

    private static HashSet<string> EnsureVertex(Dictionary<string, HashSet<string>> builder, string vertex)
    {
        if (!builder.TryGetValue(vertex, out var set))
        {
            set = new HashSet<string>(StringComparer.Ordinal);
            builder[vertex] = set;
        }

        return set;
    }

    private static void ValidateVertex(string vertex, string paramName)
    {
        if (string.IsNullOrWhiteSpace(vertex))
        {
            throw new ArgumentException("Vertex identifier cannot be null, empty, or whitespace.", paramName);
        }
    }
}
