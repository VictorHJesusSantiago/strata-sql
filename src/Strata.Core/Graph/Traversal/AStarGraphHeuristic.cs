using System;
using System.Collections.Generic;

namespace Strata.Core.Graph.Traversal;

public sealed record AStarCoordinate(double X, double Y);

public sealed record AStarPathResult(
    IReadOnlyList<string> Path,
    double TotalCost,
    int ExpandedNodes,
    int GeneratedNodes,
    bool Found);

public sealed class AStarGraphHeuristic
{
    private readonly Dictionary<string, List<(string Target, double Weight)>> _adjacency;
    private readonly bool _directed;
    private readonly int _edgeCount;

    public AStarGraphHeuristic(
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
    }

    public int VertexCount => _adjacency.Count;
    public int EdgeCount => _edgeCount;
    public bool IsDirected => _directed;

    public static double Euclidean(AStarCoordinate a, AStarCoordinate b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        double dx = a.X - b.X;
        double dy = a.Y - b.Y;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }

    public static double Manhattan(AStarCoordinate a, AStarCoordinate b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        return Math.Abs(a.X - b.X) + Math.Abs(a.Y - b.Y);
    }

    public static double Chebyshev(AStarCoordinate a, AStarCoordinate b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        return Math.Max(Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));
    }

    public static double Zero(string current, string goal) => 0.0;

    public static Func<string, string, double> CreateCoordinateHeuristic(
        IReadOnlyDictionary<string, AStarCoordinate> coordinates,
        Func<AStarCoordinate, AStarCoordinate, double>? metric = null)
    {
        ArgumentNullException.ThrowIfNull(coordinates);
        var distanceFn = metric ?? Euclidean;

        return (current, goal) =>
        {
            if (!coordinates.TryGetValue(current, out var currentPos))
            {
                throw new KeyNotFoundException($"Missing coordinates for vertex '{current}'.");
            }

            if (!coordinates.TryGetValue(goal, out var goalPos))
            {
                throw new KeyNotFoundException($"Missing coordinates for vertex '{goal}'.");
            }

            return distanceFn(currentPos, goalPos);
        };
    }

    public AStarPathResult FindPathWithCoordinates(
        string start,
        string goal,
        IReadOnlyDictionary<string, AStarCoordinate> coordinates,
        Func<AStarCoordinate, AStarCoordinate, double>? metric = null,
        double heuristicWeight = 1.0)
    {
        var heuristic = CreateCoordinateHeuristic(coordinates, metric);
        return FindPath(start, goal, heuristic, heuristicWeight);
    }

    public AStarPathResult FindPath(
        string start,
        string goal,
        Func<string, string, double> heuristic,
        double heuristicWeight = 1.0)
    {
        ValidateVertex(start, nameof(start));
        ValidateVertex(goal, nameof(goal));
        ArgumentNullException.ThrowIfNull(heuristic);
        if (double.IsNaN(heuristicWeight) || double.IsInfinity(heuristicWeight) || heuristicWeight < 0.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(heuristicWeight),
                heuristicWeight,
                "Heuristic weight must be finite and non-negative.");
        }

        if (!_adjacency.ContainsKey(start) || !_adjacency.ContainsKey(goal))
        {
            return new AStarPathResult(Array.Empty<string>(), double.PositiveInfinity, 0, 0, false);
        }

        if (string.Equals(start, goal, StringComparison.Ordinal))
        {
            return new AStarPathResult(new[] { start }, 0.0, 1, 1, true);
        }

        var gScore = new Dictionary<string, double>(StringComparer.Ordinal) { [start] = 0.0 };
        var parents = new Dictionary<string, string?>(StringComparer.Ordinal) { [start] = null };
        var closed = new HashSet<string>(StringComparer.Ordinal);
        var open = new PriorityQueue<string, double>();

        double startH = EvaluateHeuristic(heuristic, start, goal);
        open.Enqueue(start, startH * heuristicWeight);

        int expanded = 0;
        int generated = 1;

        while (open.TryDequeue(out string? current, out _))
        {
            if (!closed.Add(current))
            {
                continue;
            }

            expanded++;
            double currentG = gScore[current];
            if (string.Equals(current, goal, StringComparison.Ordinal))
            {
                var path = ReconstructPath(goal, parents);
                return new AStarPathResult(path, currentG, expanded, generated, true);
            }

            foreach (var (neighbor, edgeWeight) in _adjacency[current])
            {
                if (closed.Contains(neighbor))
                {
                    continue;
                }

                double tentativeG = currentG + edgeWeight;
                if (!gScore.TryGetValue(neighbor, out double existingG) || tentativeG < existingG)
                {
                    gScore[neighbor] = tentativeG;
                    parents[neighbor] = current;
                    double h = EvaluateHeuristic(heuristic, neighbor, goal);
                    double f = tentativeG + (heuristicWeight * h);
                    open.Enqueue(neighbor, f);
                    generated++;
                }
            }
        }

        return new AStarPathResult(Array.Empty<string>(), double.PositiveInfinity, expanded, generated, false);
    }

    public bool IsConsistent(
        string goal,
        IReadOnlyDictionary<string, AStarCoordinate> coordinates,
        Func<AStarCoordinate, AStarCoordinate, double>? metric = null,
        double tolerance = 1e-9)
    {
        ValidateVertex(goal, nameof(goal));
        ArgumentOutOfRangeException.ThrowIfNegative(tolerance);

        if (!_adjacency.ContainsKey(goal))
        {
            return false;
        }

        var heuristic = CreateCoordinateHeuristic(coordinates, metric);
        foreach (var (source, edges) in _adjacency)
        {
            double hSource = EvaluateHeuristic(heuristic, source, goal);
            foreach (var (target, weight) in edges)
            {
                double hTarget = EvaluateHeuristic(heuristic, target, goal);
                if (hSource > weight + hTarget + tolerance)
                {
                    return false;
                }
            }
        }

        return true;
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

    private static double EvaluateHeuristic(Func<string, string, double> heuristic, string node, string goal)
    {
        double value = heuristic(node, goal);
        if (double.IsNaN(value) || double.IsInfinity(value) || value < 0.0)
        {
            throw new InvalidOperationException(
                $"Heuristic returned invalid value {value} for pair ('{node}', '{goal}').");
        }

        return value;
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
}
