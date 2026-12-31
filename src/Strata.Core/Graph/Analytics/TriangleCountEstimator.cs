using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Graph.Analytics;

public sealed class TriangleCountResult
{
    public double TotalTriangles { get; }
    public double GlobalClusteringCoefficient { get; }
    public double AverageLocalClusteringCoefficient { get; }
    public IReadOnlyDictionary<string, long> PerVertexTriangles { get; }
    public IReadOnlyDictionary<string, double> PerVertexClustering { get; }
    public bool IsEstimate { get; }
    public int SampleSize { get; }
    public int VertexCount { get; }
    public int EdgeCount { get; }

    public TriangleCountResult(
        double totalTriangles,
        double globalClusteringCoefficient,
        double averageLocalClusteringCoefficient,
        IReadOnlyDictionary<string, long> perVertexTriangles,
        IReadOnlyDictionary<string, double> perVertexClustering,
        bool isEstimate,
        int sampleSize,
        int vertexCount,
        int edgeCount)
    {
        TotalTriangles = totalTriangles;
        GlobalClusteringCoefficient = globalClusteringCoefficient;
        AverageLocalClusteringCoefficient = averageLocalClusteringCoefficient;
        PerVertexTriangles = perVertexTriangles ?? throw new ArgumentNullException(nameof(perVertexTriangles));
        PerVertexClustering = perVertexClustering ?? throw new ArgumentNullException(nameof(perVertexClustering));
        IsEstimate = isEstimate;
        SampleSize = sampleSize;
        VertexCount = vertexCount;
        EdgeCount = edgeCount;
    }

    public IReadOnlyList<KeyValuePair<string, double>> GetTopClusteredVertices(int k)
    {
        if (k < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(k), "k must be non-negative.");
        }

        if (k == 0 || PerVertexClustering.Count == 0)
        {
            return Array.Empty<KeyValuePair<string, double>>();
        }

        return PerVertexClustering
            .OrderByDescending(pair => pair.Value)
            .ThenBy(pair => pair.Key, StringComparer.Ordinal)
            .Take(k)
            .ToArray();
    }
}

public sealed class TriangleCountEstimator
{
    public TriangleCountResult CountExact(
        IEnumerable<string> vertices,
        IEnumerable<(string Source, string Target)> edges)
    {
        var graph = BuildSimpleUndirectedGraph(vertices, edges);
        var n = graph.Vertices.Length;
        if (n == 0)
        {
            return EmptyResult(isEstimate: false, sampleSize: 0);
        }

        var adjacency = graph.Adjacency;
        var oriented = new int[n][];
        for (var u = 0; u < n; u++)
        {
            var degU = adjacency[u].Length;
            var forward = new List<int>();
            for (var i = 0; i < degU; i++)
            {
                var v = adjacency[u][i];
                var degV = adjacency[v].Length;
                if (degU < degV || (degU == degV && u < v))
                {
                    forward.Add(v);
                }
            }

            oriented[u] = forward.ToArray();
        }

        var triangleCounts = new long[n];
        long totalTriangles = 0;

        for (var u = 0; u < n; u++)
        {
            var neighborsU = oriented[u];
            for (var i = 0; i < neighborsU.Length; i++)
            {
                var v = neighborsU[i];
                var neighborsV = oriented[v];
                var p = 0;
                var q = 0;
                while (p < neighborsU.Length && q < neighborsV.Length)
                {
                    var a = neighborsU[p];
                    var b = neighborsV[q];
                    if (a == b)
                    {
                        triangleCounts[u]++;
                        triangleCounts[v]++;
                        triangleCounts[a]++;
                        totalTriangles++;
                        p++;
                        q++;
                    }
                    else if (a < b)
                    {
                        p++;
                    }
                    else
                    {
                        q++;
                    }
                }
            }
        }

        long totalWedges = 0;
        var perVertexTriangles = new Dictionary<string, long>(n, StringComparer.Ordinal);
        var perVertexClustering = new Dictionary<string, double>(n, StringComparer.Ordinal);
        var localClusteringSum = 0.0;

        for (var u = 0; u < n; u++)
        {
            var degree = (long)adjacency[u].Length;
            var wedgesAtU = degree >= 2 ? degree * (degree - 1) / 2 : 0;
            totalWedges += wedgesAtU;
            var tri = triangleCounts[u];
            var clustering = wedgesAtU > 0 ? (double)tri / wedgesAtU : 0.0;
            perVertexTriangles[graph.Vertices[u]] = tri;
            perVertexClustering[graph.Vertices[u]] = clustering;
            localClusteringSum += clustering;
        }

        var globalClustering = totalWedges > 0 ? 3.0 * totalTriangles / totalWedges : 0.0;
        var avgLocalClustering = localClusteringSum / n;

        return new TriangleCountResult(
            totalTriangles,
            globalClustering,
            avgLocalClustering,
            perVertexTriangles,
            perVertexClustering,
            isEstimate: false,
            sampleSize: 0,
            vertexCount: n,
            edgeCount: graph.EdgeCount);
    }

    public TriangleCountResult EstimateByWedgeSampling(
        IEnumerable<string> vertices,
        IEnumerable<(string Source, string Target)> edges,
        int sampleSize,
        int seed = 42)
    {
        if (sampleSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleSize), "Sample size must be positive.");
        }

        var graph = BuildSimpleUndirectedGraph(vertices, edges);
        var n = graph.Vertices.Length;
        if (n == 0)
        {
            return EmptyResult(isEstimate: true, sampleSize: 0);
        }

        var adjacency = graph.Adjacency;
        var cumulativeWedges = new long[n];
        long totalWedges = 0;
        for (var u = 0; u < n; u++)
        {
            var deg = (long)adjacency[u].Length;
            var wedges = deg >= 2 ? deg * (deg - 1) / 2 : 0;
            totalWedges += wedges;
            cumulativeWedges[u] = totalWedges;
        }

        var emptyTriangles = new Dictionary<string, long>(n, StringComparer.Ordinal);
        var emptyClustering = new Dictionary<string, double>(n, StringComparer.Ordinal);
        for (var u = 0; u < n; u++)
        {
            emptyTriangles[graph.Vertices[u]] = 0;
            emptyClustering[graph.Vertices[u]] = 0.0;
        }

        if (totalWedges == 0)
        {
            return new TriangleCountResult(
                0.0,
                0.0,
                0.0,
                emptyTriangles,
                emptyClustering,
                isEstimate: true,
                sampleSize: 0,
                vertexCount: n,
                edgeCount: graph.EdgeCount);
        }

        var rng = new Random(seed);
        var closedWedges = 0;

        for (var s = 0; s < sampleSize; s++)
        {
            var draw = rng.NextInt64(totalWedges);
            var center = FindVertexByWedgeIndex(cumulativeWedges, draw);
            var neighbors = adjacency[center];
            var deg = neighbors.Length;
            var firstIdx = rng.Next(deg);
            var secondIdx = rng.Next(deg - 1);
            if (secondIdx >= firstIdx)
            {
                secondIdx++;
            }

            var a = neighbors[firstIdx];
            var b = neighbors[secondIdx];
            if (Array.BinarySearch(adjacency[a], b) >= 0)
            {
                closedWedges++;
            }
        }

        var transitivity = (double)closedWedges / sampleSize;
        var estimatedTriangles = transitivity * totalWedges / 3.0;

        return new TriangleCountResult(
            estimatedTriangles,
            transitivity,
            0.0,
            emptyTriangles,
            emptyClustering,
            isEstimate: true,
            sampleSize: sampleSize,
            vertexCount: n,
            edgeCount: graph.EdgeCount);
    }

    private static int FindVertexByWedgeIndex(long[] cumulativeWedges, long target)
    {
        var low = 0;
        var high = cumulativeWedges.Length - 1;
        while (low < high)
        {
            var mid = low + ((high - low) / 2);
            if (cumulativeWedges[mid] <= target)
            {
                low = mid + 1;
            }
            else
            {
                high = mid;
            }
        }

        return low;
    }

    private static TriangleCountResult EmptyResult(bool isEstimate, int sampleSize)
    {
        return new TriangleCountResult(
            0.0,
            0.0,
            0.0,
            new Dictionary<string, long>(StringComparer.Ordinal),
            new Dictionary<string, double>(StringComparer.Ordinal),
            isEstimate,
            sampleSize,
            0,
            0);
    }

    private static (string[] Vertices, int[][] Adjacency, int EdgeCount) BuildSimpleUndirectedGraph(
        IEnumerable<string> vertices,
        IEnumerable<(string Source, string Target)> edges)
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
                neighborSets[v].Add(u);
                uniqueEdgeCount++;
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
