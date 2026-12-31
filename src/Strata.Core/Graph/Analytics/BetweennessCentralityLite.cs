using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Graph.Analytics;

public sealed class BetweennessCentralityResult
{
    public IReadOnlyDictionary<string, double> Scores { get; }
    public bool Normalized { get; }
    public bool IsApproximate { get; }
    public int SourcesEvaluated { get; }
    public int VertexCount => Scores.Count;
    public int EdgeCount { get; }

    public BetweennessCentralityResult(
        IReadOnlyDictionary<string, double> scores,
        bool normalized,
        bool isApproximate,
        int sourcesEvaluated,
        int edgeCount)
    {
        Scores = scores ?? throw new ArgumentNullException(nameof(scores));
        Normalized = normalized;
        IsApproximate = isApproximate;
        SourcesEvaluated = sourcesEvaluated;
        EdgeCount = edgeCount;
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

public sealed class BetweennessCentralityLite
{
    public BetweennessCentralityResult Compute(
        IEnumerable<string> vertices,
        IEnumerable<(string Source, string Target)> edges,
        bool directed = true,
        bool normalize = true)
    {
        return ComputeInternal(vertices, edges, directed, normalize, maxSources: null, seed: 42);
    }

    public BetweennessCentralityResult ComputeApproximate(
        IEnumerable<string> vertices,
        IEnumerable<(string Source, string Target)> edges,
        int maxSources,
        bool directed = true,
        bool normalize = true,
        int seed = 42)
    {
        if (maxSources <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSources), "Maximum sources must be positive.");
        }

        return ComputeInternal(vertices, edges, directed, normalize, maxSources, seed);
    }

    private static BetweennessCentralityResult ComputeInternal(
        IEnumerable<string> vertices,
        IEnumerable<(string Source, string Target)> edges,
        bool directed,
        bool normalize,
        int? maxSources,
        int seed)
    {
        var (orderedVertices, adjacency, edgeCount) = BuildGraph(vertices, edges, directed);
        var n = orderedVertices.Length;
        if (n == 0)
        {
            return new BetweennessCentralityResult(
                new Dictionary<string, double>(StringComparer.Ordinal),
                normalize,
                isApproximate: maxSources.HasValue,
                sourcesEvaluated: 0,
                edgeCount: 0);
        }

        var sources = SelectSources(n, maxSources, seed, out var isApproximate);
        var centrality = new double[n];
        var stack = new int[n];
        var predecessors = new List<int>[n];
        for (var i = 0; i < n; i++)
        {
            predecessors[i] = new List<int>();
        }

        var sigma = new double[n];
        var distance = new int[n];
        var delta = new double[n];
        var queue = new int[n];

        for (var sIndex = 0; sIndex < sources.Length; sIndex++)
        {
            var source = sources[sIndex];
            for (var i = 0; i < n; i++)
            {
                predecessors[i].Clear();
                sigma[i] = 0.0;
                distance[i] = -1;
                delta[i] = 0.0;
            }

            sigma[source] = 1.0;
            distance[source] = 0;
            var head = 0;
            var tail = 0;
            var stackTop = 0;
            queue[tail++] = source;

            while (head < tail)
            {
                var v = queue[head++];
                stack[stackTop++] = v;
                var neighbors = adjacency[v];
                var nextDist = distance[v] + 1;
                for (var i = 0; i < neighbors.Length; i++)
                {
                    var w = neighbors[i];
                    if (distance[w] < 0)
                    {
                        distance[w] = nextDist;
                        queue[tail++] = w;
                    }

                    if (distance[w] == nextDist)
                    {
                        sigma[w] += sigma[v];
                        predecessors[w].Add(v);
                    }
                }
            }

            while (stackTop > 0)
            {
                var w = stack[--stackTop];
                var predList = predecessors[w];
                var factor = sigma[w] > 0.0 ? (1.0 + delta[w]) / sigma[w] : 0.0;
                for (var i = 0; i < predList.Count; i++)
                {
                    var v = predList[i];
                    delta[v] += sigma[v] * factor;
                }

                if (w != source)
                {
                    centrality[w] += delta[w];
                }
            }
        }

        if (isApproximate && sources.Length > 0)
        {
            var approxScale = (double)n / sources.Length;
            for (var i = 0; i < n; i++)
            {
                centrality[i] *= approxScale;
            }
        }

        if (!directed)
        {
            for (var i = 0; i < n; i++)
            {
                centrality[i] *= 0.5;
            }
        }

        if (normalize && n > 2)
        {
            var normFactor = directed
                ? 1.0 / ((n - 1.0) * (n - 2.0))
                : 2.0 / ((n - 1.0) * (n - 2.0));
            for (var i = 0; i < n; i++)
            {
                centrality[i] *= normFactor;
            }
        }

        var scores = new Dictionary<string, double>(n, StringComparer.Ordinal);
        for (var i = 0; i < n; i++)
        {
            scores[orderedVertices[i]] = centrality[i];
        }

        return new BetweennessCentralityResult(scores, normalize, isApproximate, sources.Length, edgeCount);
    }

    private static int[] SelectSources(int vertexCount, int? maxSources, int seed, out bool isApproximate)
    {
        if (!maxSources.HasValue || maxSources.Value >= vertexCount)
        {
            isApproximate = false;
            var all = new int[vertexCount];
            for (var i = 0; i < vertexCount; i++)
            {
                all[i] = i;
            }

            return all;
        }

        isApproximate = true;
        var pool = new int[vertexCount];
        for (var i = 0; i < vertexCount; i++)
        {
            pool[i] = i;
        }

        var rng = new Random(seed);
        var count = maxSources.Value;
        for (var i = 0; i < count; i++)
        {
            var swapIndex = rng.Next(i, vertexCount);
            (pool[i], pool[swapIndex]) = (pool[swapIndex], pool[i]);
        }

        var selected = new int[count];
        Array.Copy(pool, selected, count);
        return selected;
    }

    private static (string[] Vertices, int[][] Adjacency, int EdgeCount) BuildGraph(
        IEnumerable<string> vertices,
        IEnumerable<(string Source, string Target)> edges,
        bool directed)
    {
        ArgumentNullException.ThrowIfNull(vertices);
        ArgumentNullException.ThrowIfNull(edges);

        var vertexSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var vertex in vertices)
        {
            if (vertex is null)
            {
                throw new ArgumentException("Vertex identifier cannot be null.", nameof(vertices));
            }

            vertexSet.Add(vertex);
        }

        var edgePairs = new List<(string Source, string Target)>();
        foreach (var (source, target) in edges)
        {
            if (source is null || target is null)
            {
                throw new ArgumentException("Edge endpoints cannot be null.", nameof(edges));
            }

            vertexSet.Add(source);
            vertexSet.Add(target);
            if (!string.Equals(source, target, StringComparison.Ordinal))
            {
                edgePairs.Add((source, target));
            }
        }

        var orderedVertices = vertexSet.OrderBy(v => v, StringComparer.Ordinal).ToArray();
        var n = orderedVertices.Length;
        var indexByVertex = new Dictionary<string, int>(n, StringComparer.Ordinal);
        for (var i = 0; i < n; i++)
        {
            indexByVertex[orderedVertices[i]] = i;
        }

        var neighborSets = new HashSet<int>[n];
        for (var i = 0; i < n; i++)
        {
            neighborSets[i] = new HashSet<int>();
        }

        var uniqueEdgeCount = 0;
        for (var i = 0; i < edgePairs.Count; i++)
        {
            var u = indexByVertex[edgePairs[i].Source];
            var v = indexByVertex[edgePairs[i].Target];
            if (neighborSets[u].Add(v))
            {
                uniqueEdgeCount++;
                if (!directed)
                {
                    neighborSets[v].Add(u);
                }
            }
        }

        var adjacency = new int[n][];
        for (var i = 0; i < n; i++)
        {
            var arr = neighborSets[i].ToArray();
            Array.Sort(arr);
            adjacency[i] = arr;
        }

        return (orderedVertices, adjacency, uniqueEdgeCount);
    }
}
