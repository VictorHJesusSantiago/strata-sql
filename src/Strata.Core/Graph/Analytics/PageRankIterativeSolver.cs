using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Graph.Analytics;

public sealed record PageRankOptions(
    double DampingFactor = 0.85,
    int MaxIterations = 100,
    double Tolerance = 1e-6,
    bool NormalizeWeights = true,
    IReadOnlyDictionary<string, double>? Personalization = null)
{
    public void Validate()
    {
        if (double.IsNaN(DampingFactor) || double.IsInfinity(DampingFactor) || DampingFactor <= 0.0 || DampingFactor >= 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(DampingFactor), "Damping factor must be strictly between 0 and 1.");
        }

        if (MaxIterations <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxIterations), "Maximum iterations must be positive.");
        }

        if (double.IsNaN(Tolerance) || double.IsInfinity(Tolerance) || Tolerance <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(Tolerance), "Tolerance must be a positive finite number.");
        }
    }
}

public sealed class PageRankResult
{
    public IReadOnlyDictionary<string, double> Scores { get; }
    public int Iterations { get; }
    public double Residual { get; }
    public bool Converged { get; }
    public int DanglingNodeCount { get; }
    public int VertexCount => Scores.Count;

    public PageRankResult(
        IReadOnlyDictionary<string, double> scores,
        int iterations,
        double residual,
        bool converged,
        int danglingNodeCount)
    {
        Scores = scores ?? throw new ArgumentNullException(nameof(scores));
        Iterations = iterations;
        Residual = residual;
        Converged = converged;
        DanglingNodeCount = danglingNodeCount;
    }

    public IReadOnlyList<KeyValuePair<string, double>> GetTopK(int k)
    {
        if (k < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(k), "k must be non-negative.");
        }

        if (k == 0 || Scores.Count == 0)
        {
            return Array.Empty<KeyValuePair<string, double>>();
        }

        return Scores
            .OrderByDescending(pair => pair.Value)
            .ThenBy(pair => pair.Key, StringComparer.Ordinal)
            .Take(k)
            .ToArray();
    }
}

public sealed class PageRankIterativeSolver
{
    public PageRankResult Solve(
        IEnumerable<string> vertices,
        IEnumerable<(string Source, string Target)> edges,
        PageRankOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(vertices);
        ArgumentNullException.ThrowIfNull(edges);

        var weightedEdges = new List<(string Source, string Target, double Weight)>();
        foreach (var (source, target) in edges)
        {
            weightedEdges.Add((source, target, 1.0));
        }

        return SolveWeighted(vertices, weightedEdges, options);
    }

    public PageRankResult SolveWeighted(
        IEnumerable<string> vertices,
        IEnumerable<(string Source, string Target, double Weight)> edges,
        PageRankOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(vertices);
        ArgumentNullException.ThrowIfNull(edges);

        var resolvedOptions = options ?? new PageRankOptions();
        resolvedOptions.Validate();

        var vertexSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var vertex in vertices)
        {
            if (vertex is null)
            {
                throw new ArgumentException("Vertex identifier cannot be null.", nameof(vertices));
            }

            vertexSet.Add(vertex);
        }

        var edgeBuffer = new List<(string Source, string Target, double Weight)>();
        foreach (var (source, target, weight) in edges)
        {
            if (source is null || target is null)
            {
                throw new ArgumentException("Edge endpoints cannot be null.", nameof(edges));
            }

            if (double.IsNaN(weight) || double.IsInfinity(weight) || weight < 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(edges), "Edge weights must be finite and non-negative.");
            }

            vertexSet.Add(source);
            vertexSet.Add(target);
            if (weight > 0.0)
            {
                edgeBuffer.Add((source, target, weight));
            }
        }

        if (vertexSet.Count == 0)
        {
            if (resolvedOptions.Personalization is not null && resolvedOptions.Personalization.Count > 0)
            {
                throw new ArgumentException("Personalization vector contains vertices not present in the graph.", nameof(options));
            }

            return new PageRankResult(new Dictionary<string, double>(StringComparer.Ordinal), 0, 0.0, true, 0);
        }

        var orderedVertices = vertexSet.OrderBy(v => v, StringComparer.Ordinal).ToArray();
        var n = orderedVertices.Length;
        var indexByVertex = new Dictionary<string, int>(n, StringComparer.Ordinal);
        for (var i = 0; i < n; i++)
        {
            indexByVertex[orderedVertices[i]] = i;
        }

        var teleport = BuildTeleportVector(orderedVertices, indexByVertex, resolvedOptions.Personalization);
        var (outgoingTargets, outgoingWeights, danglingIndices) = BuildAdjacency(
            n,
            indexByVertex,
            edgeBuffer,
            resolvedOptions.NormalizeWeights);

        var ranks = new double[n];
        var nextRanks = new double[n];
        Array.Copy(teleport, ranks, n);

        var damping = resolvedOptions.DampingFactor;
        var oneMinusDamping = 1.0 - damping;
        var iterations = 0;
        var residual = double.PositiveInfinity;
        var converged = false;

        for (var iter = 1; iter <= resolvedOptions.MaxIterations; iter++)
        {
            iterations = iter;
            var danglingMass = 0.0;
            for (var i = 0; i < danglingIndices.Length; i++)
            {
                danglingMass += ranks[danglingIndices[i]];
            }

            var teleportScalar = oneMinusDamping + damping * danglingMass;
            for (var i = 0; i < n; i++)
            {
                nextRanks[i] = teleportScalar * teleport[i];
            }

            for (var u = 0; u < n; u++)
            {
                var targets = outgoingTargets[u];
                var weights = outgoingWeights[u];
                var rankContribution = damping * ranks[u];
                for (var j = 0; j < targets.Length; j++)
                {
                    nextRanks[targets[j]] += rankContribution * weights[j];
                }
            }

            residual = 0.0;
            for (var i = 0; i < n; i++)
            {
                residual += Math.Abs(nextRanks[i] - ranks[i]);
            }

            (ranks, nextRanks) = (nextRanks, ranks);
            if (residual <= resolvedOptions.Tolerance)
            {
                converged = true;
                break;
            }
        }

        var scores = new Dictionary<string, double>(n, StringComparer.Ordinal);
        for (var i = 0; i < n; i++)
        {
            scores[orderedVertices[i]] = ranks[i];
        }

        return new PageRankResult(scores, iterations, residual, converged, danglingIndices.Length);
    }

    private static double[] BuildTeleportVector(
        string[] orderedVertices,
        Dictionary<string, int> indexByVertex,
        IReadOnlyDictionary<string, double>? personalization)
    {
        var n = orderedVertices.Length;
        var teleport = new double[n];
        if (personalization is null)
        {
            var uniform = 1.0 / n;
            Array.Fill(teleport, uniform);
            return teleport;
        }

        var sum = 0.0;
        foreach (var (vertex, value) in personalization)
        {
            if (!indexByVertex.TryGetValue(vertex, out var index))
            {
                throw new ArgumentException($"Personalization vertex '{vertex}' does not exist in the graph.", nameof(personalization));
            }

            if (double.IsNaN(value) || double.IsInfinity(value) || value < 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(personalization), "Personalization weights must be finite and non-negative.");
            }

            teleport[index] = value;
            sum += value;
        }

        if (sum <= 0.0)
        {
            throw new ArgumentException("Personalization vector must have a strictly positive sum.", nameof(personalization));
        }

        for (var i = 0; i < n; i++)
        {
            teleport[i] /= sum;
        }

        return teleport;
    }

    private static (int[][] Targets, double[][] Weights, int[] Dangling) BuildAdjacency(
        int vertexCount,
        Dictionary<string, int> indexByVertex,
        List<(string Source, string Target, double Weight)> edges,
        bool normalizeWeights)
    {
        var edgeMaps = new Dictionary<int, double>[vertexCount];
        for (var i = 0; i < vertexCount; i++)
        {
            edgeMaps[i] = new Dictionary<int, double>();
        }

        for (var i = 0; i < edges.Count; i++)
        {
            var (source, target, weight) = edges[i];
            var u = indexByVertex[source];
            var v = indexByVertex[target];
            if (edgeMaps[u].TryGetValue(v, out var existing))
            {
                edgeMaps[u][v] = existing + weight;
            }
            else
            {
                edgeMaps[u][v] = weight;
            }
        }

        var targets = new int[vertexCount][];
        var weights = new double[vertexCount][];
        var dangling = new List<int>();

        for (var u = 0; u < vertexCount; u++)
        {
            var map = edgeMaps[u];
            if (map.Count == 0)
            {
                targets[u] = Array.Empty<int>();
                weights[u] = Array.Empty<double>();
                dangling.Add(u);
                continue;
            }

            var totalWeight = 0.0;
            foreach (var w in map.Values)
            {
                totalWeight += w;
            }

            if (totalWeight <= 0.0)
            {
                targets[u] = Array.Empty<int>();
                weights[u] = Array.Empty<double>();
                dangling.Add(u);
                continue;
            }

            var uTargets = new int[map.Count];
            var uWeights = new double[map.Count];
            var idx = 0;
            var divisor = normalizeWeights ? totalWeight : Math.Max(totalWeight, 1.0);
            foreach (var (target, rawWeight) in map)
            {
                uTargets[idx] = target;
                uWeights[idx] = rawWeight / divisor;
                idx++;
            }

            targets[u] = uTargets;
            weights[u] = uWeights;
        }

        return (targets, weights, dangling.ToArray());
    }
}
