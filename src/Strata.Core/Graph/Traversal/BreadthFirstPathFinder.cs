using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Graph.Traversal;

public sealed record BfsPathResult(
    IReadOnlyList<string> Path,
    int Hops,
    int ExploredNodes,
    bool Found);

public sealed class BreadthFirstPathFinder
{
    private readonly Dictionary<string, List<string>> _adjacency;
    private readonly bool _directed;
    private readonly int _edgeCount;

    public BreadthFirstPathFinder(IEnumerable<(string Source, string Target)> edges, bool directed = true)
    {
        ArgumentNullException.ThrowIfNull(edges);
        _directed = directed;
        var builder = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        int edgeCount = 0;

        foreach (var (source, target) in edges)
        {
            ValidateVertex(source, nameof(edges));
            ValidateVertex(target, nameof(edges));

            if (AddEdgeInternal(builder, source, target))
            {
                edgeCount++;
            }

            if (!_directed && !string.Equals(source, target, StringComparison.Ordinal))
            {
                AddEdgeInternal(builder, target, source);
            }
        }

        _edgeCount = edgeCount;
        _adjacency = new Dictionary<string, List<string>>(builder.Count, StringComparer.Ordinal);
        foreach (var (vertex, neighbors) in builder)
        {
            var sorted = neighbors.ToList();
            sorted.Sort(StringComparer.Ordinal);
            _adjacency[vertex] = sorted;
        }
    }

    public int VertexCount => _adjacency.Count;
    public int EdgeCount => _edgeCount;
    public bool IsDirected => _directed;

    public bool ContainsVertex(string vertex)
    {
        ValidateVertex(vertex, nameof(vertex));
        return _adjacency.ContainsKey(vertex);
    }

    public IReadOnlyList<string> GetNeighbors(string vertex)
    {
        ValidateVertex(vertex, nameof(vertex));
        if (!_adjacency.TryGetValue(vertex, out var neighbors))
        {
            throw new KeyNotFoundException($"Vertex '{vertex}' does not exist in the graph.");
        }

        return neighbors.AsReadOnly();
    }

    public BfsPathResult FindShortestPath(string start, string goal, int maxDepth = int.MaxValue)
    {
        ValidateVertex(start, nameof(start));
        ValidateVertex(goal, nameof(goal));
        ArgumentOutOfRangeException.ThrowIfNegative(maxDepth);

        if (!_adjacency.ContainsKey(start) || !_adjacency.ContainsKey(goal))
        {
            return new BfsPathResult(Array.Empty<string>(), -1, 0, false);
        }

        if (string.Equals(start, goal, StringComparison.Ordinal))
        {
            return new BfsPathResult(new[] { start }, 0, 1, true);
        }

        var parents = new Dictionary<string, string?>(StringComparer.Ordinal) { [start] = null };
        var depths = new Dictionary<string, int>(StringComparer.Ordinal) { [start] = 0 };
        var queue = new Queue<string>();
        queue.Enqueue(start);
        int explored = 0;

        while (queue.Count > 0)
        {
            string current = queue.Dequeue();
            explored++;
            int currentDepth = depths[current];
            if (currentDepth >= maxDepth)
            {
                continue;
            }

            foreach (string neighbor in _adjacency[current])
            {
                if (parents.ContainsKey(neighbor))
                {
                    continue;
                }

                parents[neighbor] = current;
                depths[neighbor] = currentDepth + 1;

                if (string.Equals(neighbor, goal, StringComparison.Ordinal))
                {
                    var path = ReconstructPath(goal, parents);
                    return new BfsPathResult(path, path.Count - 1, explored, true);
                }

                queue.Enqueue(neighbor);
            }
        }

        return new BfsPathResult(Array.Empty<string>(), -1, explored, false);
    }

    public IReadOnlyList<IReadOnlyList<string>> FindAllShortestPaths(string start, string goal, int maxPaths = 100)
    {
        ValidateVertex(start, nameof(start));
        ValidateVertex(goal, nameof(goal));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPaths);

        if (!_adjacency.ContainsKey(start) || !_adjacency.ContainsKey(goal))
        {
            return Array.Empty<IReadOnlyList<string>>();
        }

        if (string.Equals(start, goal, StringComparison.Ordinal))
        {
            return new[] { new[] { start } };
        }

        var distances = new Dictionary<string, int>(StringComparer.Ordinal) { [start] = 0 };
        var parents = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        queue.Enqueue(start);
        int goalDepth = int.MaxValue;

        while (queue.Count > 0)
        {
            string current = queue.Dequeue();
            int currentDist = distances[current];
            if (currentDist >= goalDepth)
            {
                continue;
            }

            foreach (string neighbor in _adjacency[current])
            {
                int nextDist = currentDist + 1;
                if (!distances.TryGetValue(neighbor, out int existingDist))
                {
                    distances[neighbor] = nextDist;
                    parents[neighbor] = new List<string> { current };
                    if (string.Equals(neighbor, goal, StringComparison.Ordinal))
                    {
                        goalDepth = nextDist;
                    }
                    else
                    {
                        queue.Enqueue(neighbor);
                    }
                }
                else if (nextDist == existingDist)
                {
                    parents[neighbor].Add(current);
                }
            }
        }

        if (goalDepth == int.MaxValue)
        {
            return Array.Empty<IReadOnlyList<string>>();
        }

        var results = new List<IReadOnlyList<string>>();
        var buffer = new List<string> { goal };
        CollectShortestPaths(goal, start, parents, buffer, results, maxPaths);
        return results;
    }

    public IReadOnlyDictionary<string, int> ComputeDistances(string start, int maxDepth = int.MaxValue)
    {
        ValidateVertex(start, nameof(start));
        ArgumentOutOfRangeException.ThrowIfNegative(maxDepth);

        var distances = new Dictionary<string, int>(StringComparer.Ordinal);
        if (!_adjacency.ContainsKey(start))
        {
            return distances;
        }

        distances[start] = 0;
        var queue = new Queue<string>();
        queue.Enqueue(start);

        while (queue.Count > 0)
        {
            string current = queue.Dequeue();
            int currentDist = distances[current];
            if (currentDist >= maxDepth)
            {
                continue;
            }

            foreach (string neighbor in _adjacency[current])
            {
                if (!distances.ContainsKey(neighbor))
                {
                    distances[neighbor] = currentDist + 1;
                    queue.Enqueue(neighbor);
                }
            }
        }

        return distances;
    }

    public IReadOnlyList<string> ReachableWithinHops(string start, int maxHops)
    {
        var distances = ComputeDistances(start, maxHops);
        var vertices = distances.Keys.ToList();
        vertices.Sort(StringComparer.Ordinal);
        return vertices;
    }

    private static bool AddEdgeInternal(Dictionary<string, HashSet<string>> builder, string source, string target)
    {
        if (!builder.TryGetValue(source, out var sourceSet))
        {
            sourceSet = new HashSet<string>(StringComparer.Ordinal);
            builder[source] = sourceSet;
        }

        if (!builder.ContainsKey(target))
        {
            builder[target] = new HashSet<string>(StringComparer.Ordinal);
        }

        return sourceSet.Add(target);
    }

    private static List<string> ReconstructPath(string goal, Dictionary<string, string?> parents)
    {
        var path = new List<string>();
        string? node = goal;
        while (node is not null)
        {
            path.Add(node);
            node = parents[node];
        }

        path.Reverse();
        return path;
    }

    private static void CollectShortestPaths(
        string node,
        string start,
        Dictionary<string, List<string>> parents,
        List<string> buffer,
        List<IReadOnlyList<string>> results,
        int maxPaths)
    {
        if (results.Count >= maxPaths)
        {
            return;
        }

        if (string.Equals(node, start, StringComparison.Ordinal))
        {
            var path = new List<string>(buffer);
            path.Reverse();
            results.Add(path);
            return;
        }

        foreach (string prev in parents[node])
        {
            buffer.Add(prev);
            CollectShortestPaths(prev, start, parents, buffer, results, maxPaths);
            buffer.RemoveAt(buffer.Count - 1);
            if (results.Count >= maxPaths)
            {
                return;
            }
        }
    }

    private static void ValidateVertex(string vertex, string paramName)
    {
        if (string.IsNullOrWhiteSpace(vertex))
        {
            throw new ArgumentException("Vertex identifier cannot be null, empty, or whitespace.", paramName);
        }
    }
}
