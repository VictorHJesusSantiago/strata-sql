using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Graph.Traversal;

public sealed record DijkstraPathResult(
    IReadOnlyList<string> Path,
    double TotalCost,
    int SettledNodes,
    bool Found);

public sealed class DijkstraShortestPath
{
    private readonly Dictionary<string, List<(string Target, double Weight)>> _adjacency;
    private readonly bool _directed;
    private readonly int _edgeCount;

    public DijkstraShortestPath(
        IEnumerable<(string Source, string Target, double Weight)> edges,
        bool directed = true)
    {
        ArgumentNullException.ThrowIfNull(edges);
        _directed = directed;
        _adjacency = new Dictionary<string, List<(string Target, double Weight)>>(StringComparer.Ordinal);
        int edgeCount = 0;

        foreach (var (source, target, weight) in edges)
        {
            ValidateVertex(source, nameof(edges));
            ValidateVertex(target, nameof(edges));
            ValidateWeight(weight, nameof(edges));

            EnsureVertex(source).Add((target, weight));
            EnsureVertex(target);
            edgeCount++;

            if (!_directed && !string.Equals(source, target, StringComparison.Ordinal))
            {
                _adjacency[target].Add((source, weight));
            }
        }

        _edgeCount = edgeCount;
        foreach (var list in _adjacency.Values)
        {
            list.Sort((a, b) =>
            {
                int cmp = string.CompareOrdinal(a.Target, b.Target);
                return cmp != 0 ? cmp : a.Weight.CompareTo(b.Weight);
            });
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

    public DijkstraPathResult FindShortestPath(
        string start,
        string goal,
        double maxCost = double.PositiveInfinity)
    {
        ValidateVertex(start, nameof(start));
        ValidateVertex(goal, nameof(goal));
        ValidateCostLimit(maxCost, nameof(maxCost));

        if (!_adjacency.ContainsKey(start) || !_adjacency.ContainsKey(goal))
        {
            return new DijkstraPathResult(Array.Empty<string>(), double.PositiveInfinity, 0, false);
        }

        if (string.Equals(start, goal, StringComparison.Ordinal))
        {
            return new DijkstraPathResult(new[] { start }, 0.0, 1, true);
        }

        var distances = new Dictionary<string, double>(StringComparer.Ordinal) { [start] = 0.0 };
        var predecessors = new Dictionary<string, string?>(StringComparer.Ordinal) { [start] = null };
        var queue = new PriorityQueue<string, double>();
        queue.Enqueue(start, 0.0);
        int settled = 0;

        while (queue.TryDequeue(out string? current, out double currentDist))
        {
            if (currentDist > distances[current])
            {
                continue;
            }

            if (currentDist > maxCost)
            {
                break;
            }

            settled++;
            if (string.Equals(current, goal, StringComparison.Ordinal))
            {
                var path = ReconstructPath(start, goal, predecessors);
                return new DijkstraPathResult(path, currentDist, settled, true);
            }

            foreach (var (neighbor, weight) in _adjacency[current])
            {
                double candidate = currentDist + weight;
                if (candidate > maxCost)
                {
                    continue;
                }

                if (!distances.TryGetValue(neighbor, out double best) || candidate < best)
                {
                    distances[neighbor] = candidate;
                    predecessors[neighbor] = current;
                    queue.Enqueue(neighbor, candidate);
                }
            }
        }

        return new DijkstraPathResult(Array.Empty<string>(), double.PositiveInfinity, settled, false);
    }

    public (IReadOnlyDictionary<string, double> Distances, IReadOnlyDictionary<string, string?> Predecessors)
        ComputeSingleSourceDistances(string start, double maxCost = double.PositiveInfinity)
    {
        ValidateVertex(start, nameof(start));
        ValidateCostLimit(maxCost, nameof(maxCost));

        var distances = new Dictionary<string, double>(StringComparer.Ordinal);
        var predecessors = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (!_adjacency.ContainsKey(start))
        {
            return (distances, predecessors);
        }

        distances[start] = 0.0;
        predecessors[start] = null;
        var queue = new PriorityQueue<string, double>();
        queue.Enqueue(start, 0.0);

        while (queue.TryDequeue(out string? current, out double currentDist))
        {
            if (currentDist > distances[current])
            {
                continue;
            }

            if (currentDist > maxCost)
            {
                break;
            }

            foreach (var (neighbor, weight) in _adjacency[current])
            {
                double candidate = currentDist + weight;
                if (candidate > maxCost)
                {
                    continue;
                }

                if (!distances.TryGetValue(neighbor, out double best) || candidate < best)
                {
                    distances[neighbor] = candidate;
                    predecessors[neighbor] = current;
                    queue.Enqueue(neighbor, candidate);
                }
            }
        }

        return (distances, predecessors);
    }

    public DijkstraPathResult FindMultiTargetNearest(
        string start,
        IEnumerable<string> targets,
        double maxCost = double.PositiveInfinity)
    {
        ValidateVertex(start, nameof(start));
        ArgumentNullException.ThrowIfNull(targets);
        ValidateCostLimit(maxCost, nameof(maxCost));

        var targetSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (string target in targets)
        {
            ValidateVertex(target, nameof(targets));
            if (_adjacency.ContainsKey(target))
            {
                targetSet.Add(target);
            }
        }

        if (!_adjacency.ContainsKey(start) || targetSet.Count == 0)
        {
            return new DijkstraPathResult(Array.Empty<string>(), double.PositiveInfinity, 0, false);
        }

        if (targetSet.Contains(start))
        {
            return new DijkstraPathResult(new[] { start }, 0.0, 1, true);
        }

        var distances = new Dictionary<string, double>(StringComparer.Ordinal) { [start] = 0.0 };
        var predecessors = new Dictionary<string, string?>(StringComparer.Ordinal) { [start] = null };
        var queue = new PriorityQueue<string, double>();
        queue.Enqueue(start, 0.0);
        int settled = 0;

        while (queue.TryDequeue(out string? current, out double currentDist))
        {
            if (currentDist > distances[current])
            {
                continue;
            }

            if (currentDist > maxCost)
            {
                break;
            }

            settled++;
            if (targetSet.Contains(current))
            {
                var path = ReconstructPath(start, current, predecessors);
                return new DijkstraPathResult(path, currentDist, settled, true);
            }

            foreach (var (neighbor, weight) in _adjacency[current])
            {
                double candidate = currentDist + weight;
                if (candidate > maxCost)
                {
                    continue;
                }

                if (!distances.TryGetValue(neighbor, out double best) || candidate < best)
                {
                    distances[neighbor] = candidate;
                    predecessors[neighbor] = current;
                    queue.Enqueue(neighbor, candidate);
                }
            }
        }

        return new DijkstraPathResult(Array.Empty<string>(), double.PositiveInfinity, settled, false);
    }

    public static IReadOnlyList<string> ReconstructPath(
        string start,
        string goal,
        IReadOnlyDictionary<string, string?> predecessors)
    {
        ValidateVertex(start, nameof(start));
        ValidateVertex(goal, nameof(goal));
        ArgumentNullException.ThrowIfNull(predecessors);

        if (!predecessors.ContainsKey(goal))
        {
            return Array.Empty<string>();
        }

        var path = new List<string>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        string? current = goal;

        while (current is not null)
        {
            if (!visited.Add(current))
            {
                throw new InvalidOperationException("Predecessor map contains a cycle.");
            }

            path.Add(current);
            if (string.Equals(current, start, StringComparison.Ordinal))
            {
                path.Reverse();
                return path;
            }

            if (!predecessors.TryGetValue(current, out current))
            {
                return Array.Empty<string>();
            }
        }

        return Array.Empty<string>();
    }

    private List<(string Target, double Weight)> EnsureVertex(string vertex)
    {
        if (!_adjacency.TryGetValue(vertex, out var list))
        {
            list = new List<(string Target, double Weight)>();
            _adjacency[vertex] = list;
        }

        return list;
    }

    private static void ValidateVertex(string vertex, string paramName)
    {
        if (string.IsNullOrWhiteSpace(vertex))
        {
            throw new ArgumentException("Vertex identifier cannot be null, empty, or whitespace.", paramName);
        }
    }

    private static void ValidateWeight(double weight, string paramName)
    {
        if (double.IsNaN(weight) || double.IsInfinity(weight) || weight < 0.0)
        {
            throw new ArgumentOutOfRangeException(paramName, weight, "Edge weight must be finite and non-negative.");
        }
    }

    private static void ValidateCostLimit(double maxCost, string paramName)
    {
        if (double.IsNaN(maxCost) || maxCost < 0.0)
        {
            throw new ArgumentOutOfRangeException(paramName, maxCost, "Cost limit must be non-negative and not NaN.");
        }
    }
}
