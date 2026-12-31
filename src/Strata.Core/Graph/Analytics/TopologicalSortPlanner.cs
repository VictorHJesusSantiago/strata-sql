using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Graph.Analytics;

public sealed class TopologicalPlanResult
{
    private readonly Dictionary<string, int> _layerByVertex;

    public IReadOnlyList<string> Order { get; }
    public IReadOnlyList<IReadOnlyList<string>> Layers { get; }
    public bool IsAcyclic { get; }
    public IReadOnlyList<string> CyclePath { get; }
    public int VertexCount { get; }
    public int EdgeCount { get; }

    public int MaxParallelism
    {
        get
        {
            var max = 0;
            for (var i = 0; i < Layers.Count; i++)
            {
                if (Layers[i].Count > max)
                {
                    max = Layers[i].Count;
                }
            }

            return max;
        }
    }

    public TopologicalPlanResult(
        IReadOnlyList<string> order,
        IReadOnlyList<IReadOnlyList<string>> layers,
        bool isAcyclic,
        IReadOnlyList<string> cyclePath,
        int vertexCount,
        int edgeCount)
    {
        Order = order ?? throw new ArgumentNullException(nameof(order));
        Layers = layers ?? throw new ArgumentNullException(nameof(layers));
        IsAcyclic = isAcyclic;
        CyclePath = cyclePath ?? throw new ArgumentNullException(nameof(cyclePath));
        VertexCount = vertexCount;
        EdgeCount = edgeCount;

        _layerByVertex = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var layerIndex = 0; layerIndex < layers.Count; layerIndex++)
        {
            var layer = layers[layerIndex];
            for (var i = 0; i < layer.Count; i++)
            {
                _layerByVertex[layer[i]] = layerIndex;
            }
        }
    }

    public int GetLayerOf(string vertex)
    {
        ArgumentNullException.ThrowIfNull(vertex);

        if (!_layerByVertex.TryGetValue(vertex, out var layer))
        {
            throw new KeyNotFoundException($"Vertex '{vertex}' does not have an assigned execution layer.");
        }

        return layer;
    }
}

public sealed class TopologicalSortPlanner
{
    public TopologicalPlanResult Plan(
        IEnumerable<string> vertices,
        IEnumerable<(string Prerequisite, string Dependent)> edges)
    {
        var (orderedVertices, outgoing, baseInDegree, edgeCount, selfLoopVertex) = BuildGraph(vertices, edges);
        var n = orderedVertices.Length;
        if (n == 0)
        {
            return new TopologicalPlanResult(
                Array.Empty<string>(),
                Array.Empty<IReadOnlyList<string>>(),
                isAcyclic: true,
                cyclePath: Array.Empty<string>(),
                vertexCount: 0,
                edgeCount: 0);
        }

        if (selfLoopVertex is not null)
        {
            return new TopologicalPlanResult(
                Array.Empty<string>(),
                Array.Empty<IReadOnlyList<string>>(),
                isAcyclic: false,
                cyclePath: new[] { selfLoopVertex, selfLoopVertex },
                vertexCount: n,
                edgeCount: edgeCount);
        }

        var inDegree = (int[])baseInDegree.Clone();
        var priorityQueue = new PriorityQueue<int, string>(StringComparer.Ordinal);
        for (var i = 0; i < n; i++)
        {
            if (inDegree[i] == 0)
            {
                priorityQueue.Enqueue(i, orderedVertices[i]);
            }
        }

        var order = new List<string>(n);
        var resolved = new bool[n];
        while (priorityQueue.Count > 0)
        {
            var u = priorityQueue.Dequeue();
            resolved[u] = true;
            order.Add(orderedVertices[u]);

            var neighbors = outgoing[u];
            for (var i = 0; i < neighbors.Length; i++)
            {
                var v = neighbors[i];
                inDegree[v]--;
                if (inDegree[v] == 0)
                {
                    priorityQueue.Enqueue(v, orderedVertices[v]);
                }
            }
        }

        if (order.Count < n)
        {
            var cycle = ExtractCyclePath(orderedVertices, outgoing, resolved);
            return new TopologicalPlanResult(
                Array.Empty<string>(),
                Array.Empty<IReadOnlyList<string>>(),
                isAcyclic: false,
                cyclePath: cycle,
                vertexCount: n,
                edgeCount: edgeCount);
        }

        var layers = BuildExecutionLayers(orderedVertices, outgoing, baseInDegree);
        return new TopologicalPlanResult(
            order,
            layers,
            isAcyclic: true,
            cyclePath: Array.Empty<string>(),
            vertexCount: n,
            edgeCount: edgeCount);
    }

    public IReadOnlyList<string> SortOrThrow(
        IEnumerable<string> vertices,
        IEnumerable<(string Prerequisite, string Dependent)> edges)
    {
        var result = Plan(vertices, edges);
        if (!result.IsAcyclic)
        {
            var formattedCycle = string.Join(" -> ", result.CyclePath);
            throw new InvalidOperationException($"Graph contains a cycle: {formattedCycle}");
        }

        return result.Order;
    }

    private static IReadOnlyList<IReadOnlyList<string>> BuildExecutionLayers(
        string[] orderedVertices,
        int[][] outgoing,
        int[] baseInDegree)
    {
        var n = orderedVertices.Length;
        var inDegree = (int[])baseInDegree.Clone();
        var currentLayer = new List<int>();
        for (var i = 0; i < n; i++)
        {
            if (inDegree[i] == 0)
            {
                currentLayer.Add(i);
            }
        }

        var layers = new List<IReadOnlyList<string>>();
        while (currentLayer.Count > 0)
        {
            var layerNames = new string[currentLayer.Count];
            var nextLayer = new List<int>();
            for (var i = 0; i < currentLayer.Count; i++)
            {
                var u = currentLayer[i];
                layerNames[i] = orderedVertices[u];
                var neighbors = outgoing[u];
                for (var j = 0; j < neighbors.Length; j++)
                {
                    var v = neighbors[j];
                    inDegree[v]--;
                    if (inDegree[v] == 0)
                    {
                        nextLayer.Add(v);
                    }
                }
            }

            Array.Sort(layerNames, StringComparer.Ordinal);
            layers.Add(layerNames);
            currentLayer = nextLayer;
        }

        return layers;
    }

    private static IReadOnlyList<string> ExtractCyclePath(
        string[] orderedVertices,
        int[][] outgoing,
        bool[] resolved)
    {
        var n = orderedVertices.Length;
        var color = new byte[n]; // 0 = white, 1 = gray, 2 = black
        var parent = new int[n];
        Array.Fill(parent, -1);

        var stack = new Stack<(int Node, int NextEdge)>();
        for (var start = 0; start < n; start++)
        {
            if (resolved[start] || color[start] != 0)
            {
                continue;
            }

            color[start] = 1;
            stack.Push((start, 0));

            while (stack.Count > 0)
            {
                var (u, nextEdge) = stack.Pop();
                var neighbors = outgoing[u];
                if (nextEdge < neighbors.Length)
                {
                    stack.Push((u, nextEdge + 1));
                    var v = neighbors[nextEdge];
                    if (resolved[v])
                    {
                        continue;
                    }

                    if (color[v] == 1)
                    {
                        var cycle = new List<string> { orderedVertices[v] };
                        var curr = u;
                        while (curr != v && curr >= 0)
                        {
                            cycle.Add(orderedVertices[curr]);
                            curr = parent[curr];
                        }

                        cycle.Add(orderedVertices[v]);
                        cycle.Reverse();
                        return cycle;
                    }

                    if (color[v] == 0)
                    {
                        color[v] = 1;
                        parent[v] = u;
                        stack.Push((v, 0));
                    }
                }
                else
                {
                    color[u] = 2;
                }
            }
        }

        return Array.Empty<string>();
    }

    private static (string[] Vertices, int[][] Outgoing, int[] InDegree, int EdgeCount, string? SelfLoopVertex) BuildGraph(
        IEnumerable<string> vertices,
        IEnumerable<(string Prerequisite, string Dependent)> edges)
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

        var edgeList = new List<(string Prerequisite, string Dependent)>();
        string? selfLoopVertex = null;
        foreach (var (prerequisite, dependent) in edges)
        {
            if (prerequisite is null || dependent is null)
            {
                throw new ArgumentException("Edge endpoints cannot be null.", nameof(edges));
            }

            vertexSet.Add(prerequisite);
            vertexSet.Add(dependent);
            if (string.Equals(prerequisite, dependent, StringComparison.Ordinal))
            {
                selfLoopVertex ??= prerequisite;
            }

            edgeList.Add((prerequisite, dependent));
        }

        var orderedVertices = vertexSet.OrderBy(v => v, StringComparer.Ordinal).ToArray();
        var n = orderedVertices.Length;
        var indexByVertex = new Dictionary<string, int>(n, StringComparer.Ordinal);
        for (var i = 0; i < n; i++)
        {
            indexByVertex[orderedVertices[i]] = i;
        }

        var outgoingSets = new HashSet<int>[n];
        for (var i = 0; i < n; i++)
        {
            outgoingSets[i] = new HashSet<int>();
        }

        var inDegree = new int[n];
        var uniqueEdges = 0;
        for (var i = 0; i < edgeList.Count; i++)
        {
            var u = indexByVertex[edgeList[i].Prerequisite];
            var v = indexByVertex[edgeList[i].Dependent];
            if (outgoingSets[u].Add(v))
            {
                inDegree[v]++;
                uniqueEdges++;
            }
        }

        var outgoing = new int[n][];
        for (var i = 0; i < n; i++)
        {
            var arr = outgoingSets[i].ToArray();
            Array.Sort(arr);
            outgoing[i] = arr;
        }

        return (orderedVertices, outgoing, inDegree, uniqueEdges, selfLoopVertex);
    }
}
