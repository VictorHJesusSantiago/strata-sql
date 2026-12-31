using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Graph.Analytics;

public sealed class StronglyConnectedComponentsResult
{
    private readonly HashSet<int> _selfLoopComponents;

    public IReadOnlyList<IReadOnlyList<string>> Components { get; }
    public IReadOnlyDictionary<string, int> ComponentByVertex { get; }
    public IReadOnlyList<(int SourceComponent, int TargetComponent)> CondensationEdges { get; }
    public int ComponentCount => Components.Count;
    public bool IsStronglyConnected => Components.Count == 1;

    public IReadOnlyList<string> LargestComponent
    {
        get
        {
            if (Components.Count == 0)
            {
                return Array.Empty<string>();
            }

            var best = Components[0];
            for (var i = 1; i < Components.Count; i++)
            {
                if (Components[i].Count > best.Count)
                {
                    best = Components[i];
                }
            }

            return best;
        }
    }

    public StronglyConnectedComponentsResult(
        IReadOnlyList<IReadOnlyList<string>> components,
        IReadOnlyDictionary<string, int> componentByVertex,
        IReadOnlyList<(int SourceComponent, int TargetComponent)> condensationEdges,
        IReadOnlyCollection<int>? selfLoopComponents = null)
    {
        Components = components ?? throw new ArgumentNullException(nameof(components));
        ComponentByVertex = componentByVertex ?? throw new ArgumentNullException(nameof(componentByVertex));
        CondensationEdges = condensationEdges ?? throw new ArgumentNullException(nameof(condensationEdges));
        _selfLoopComponents = selfLoopComponents is null
            ? new HashSet<int>()
            : new HashSet<int>(selfLoopComponents);
    }

    public bool AreInSameComponent(string firstVertex, string secondVertex)
    {
        ArgumentNullException.ThrowIfNull(firstVertex);
        ArgumentNullException.ThrowIfNull(secondVertex);

        if (!ComponentByVertex.TryGetValue(firstVertex, out var firstId) ||
            !ComponentByVertex.TryGetValue(secondVertex, out var secondId))
        {
            throw new KeyNotFoundException("One or both vertices were not found in the analyzed graph.");
        }

        return firstId == secondId;
    }

    public IReadOnlyList<string> GetComponentOf(string vertex)
    {
        ArgumentNullException.ThrowIfNull(vertex);

        if (!ComponentByVertex.TryGetValue(vertex, out var id))
        {
            throw new KeyNotFoundException($"Vertex '{vertex}' was not found in the analyzed graph.");
        }

        return Components[id];
    }

    public IReadOnlyList<IReadOnlyList<string>> GetCyclicComponents()
    {
        var result = new List<IReadOnlyList<string>>();
        for (var i = 0; i < Components.Count; i++)
        {
            if (Components[i].Count > 1 || _selfLoopComponents.Contains(i))
            {
                result.Add(Components[i]);
            }
        }

        return result;
    }
}

public sealed class StronglyConnectedKosaraju
{
    public StronglyConnectedComponentsResult Compute(
        IEnumerable<string> vertices,
        IEnumerable<(string Source, string Target)> edges)
    {
        var (orderedVertices, forward, reverse, hasSelfLoop) = BuildDirectedGraph(vertices, edges);
        var n = orderedVertices.Length;
        if (n == 0)
        {
            return new StronglyConnectedComponentsResult(
                Array.Empty<IReadOnlyList<string>>(),
                new Dictionary<string, int>(StringComparer.Ordinal),
                Array.Empty<(int, int)>());
        }

        var finishOrder = ComputeFinishOrderIterative(n, forward);
        var rawComponents = ExtractComponentsIterative(n, reverse, finishOrder);

        var canonical = new List<string[]>(rawComponents.Count);
        for (var i = 0; i < rawComponents.Count; i++)
        {
            var members = rawComponents[i];
            var names = new string[members.Count];
            for (var j = 0; j < members.Count; j++)
            {
                names[j] = orderedVertices[members[j]];
            }

            Array.Sort(names, StringComparer.Ordinal);
            canonical.Add(names);
        }

        canonical.Sort((left, right) => StringComparer.Ordinal.Compare(left[0], right[0]));

        var componentByVertex = new Dictionary<string, int>(n, StringComparer.Ordinal);
        var selfLoopComponents = new HashSet<int>();
        var vertexIndexMap = new Dictionary<string, int>(n, StringComparer.Ordinal);
        for (var i = 0; i < n; i++)
        {
            vertexIndexMap[orderedVertices[i]] = i;
        }

        for (var compId = 0; compId < canonical.Count; compId++)
        {
            var names = canonical[compId];
            for (var j = 0; j < names.Length; j++)
            {
                componentByVertex[names[j]] = compId;
                if (hasSelfLoop[vertexIndexMap[names[j]]])
                {
                    selfLoopComponents.Add(compId);
                }
            }
        }

        var condensationSet = new HashSet<(int, int)>();
        for (var u = 0; u < n; u++)
        {
            var sourceComp = componentByVertex[orderedVertices[u]];
            var neighbors = forward[u];
            for (var i = 0; i < neighbors.Length; i++)
            {
                var targetComp = componentByVertex[orderedVertices[neighbors[i]]];
                if (sourceComp != targetComp)
                {
                    condensationSet.Add((sourceComp, targetComp));
                }
            }
        }

        var condensationEdges = condensationSet
            .OrderBy(edge => edge.Item1)
            .ThenBy(edge => edge.Item2)
            .ToArray();

        return new StronglyConnectedComponentsResult(
            canonical,
            componentByVertex,
            condensationEdges,
            selfLoopComponents);
    }

    private static List<int> ComputeFinishOrderIterative(int vertexCount, int[][] forward)
    {
        var visited = new bool[vertexCount];
        var finishOrder = new List<int>(vertexCount);
        var stack = new Stack<(int Node, int NextEdge)>();

        for (var start = 0; start < vertexCount; start++)
        {
            if (visited[start])
            {
                continue;
            }

            visited[start] = true;
            stack.Push((start, 0));

            while (stack.Count > 0)
            {
                var (node, nextEdge) = stack.Pop();
                var neighbors = forward[node];
                if (nextEdge < neighbors.Length)
                {
                    stack.Push((node, nextEdge + 1));
                    var neighbor = neighbors[nextEdge];
                    if (!visited[neighbor])
                    {
                        visited[neighbor] = true;
                        stack.Push((neighbor, 0));
                    }
                }
                else
                {
                    finishOrder.Add(node);
                }
            }
        }

        return finishOrder;
    }

    private static List<List<int>> ExtractComponentsIterative(
        int vertexCount,
        int[][] reverse,
        List<int> finishOrder)
    {
        var assigned = new bool[vertexCount];
        var components = new List<List<int>>();
        var stack = new Stack<int>();

        for (var i = finishOrder.Count - 1; i >= 0; i--)
        {
            var start = finishOrder[i];
            if (assigned[start])
            {
                continue;
            }

            var component = new List<int>();
            assigned[start] = true;
            stack.Push(start);

            while (stack.Count > 0)
            {
                var node = stack.Pop();
                component.Add(node);
                var neighbors = reverse[node];
                for (var j = 0; j < neighbors.Length; j++)
                {
                    var neighbor = neighbors[j];
                    if (!assigned[neighbor])
                    {
                        assigned[neighbor] = true;
                        stack.Push(neighbor);
                    }
                }
            }

            components.Add(component);
        }

        return components;
    }

    private static (string[] Vertices, int[][] Forward, int[][] Reverse, bool[] HasSelfLoop) BuildDirectedGraph(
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

        var edgeList = new List<(string Source, string Target)>();
        foreach (var (source, target) in edges)
        {
            if (source is null || target is null)
            {
                throw new ArgumentException("Edge endpoints cannot be null.", nameof(edges));
            }

            vertexSet.Add(source);
            vertexSet.Add(target);
            edgeList.Add((source, target));
        }

        var orderedVertices = vertexSet.OrderBy(v => v, StringComparer.Ordinal).ToArray();
        var n = orderedVertices.Length;
        var indexByVertex = new Dictionary<string, int>(n, StringComparer.Ordinal);
        for (var i = 0; i < n; i++)
        {
            indexByVertex[orderedVertices[i]] = i;
        }

        var forwardSets = new HashSet<int>[n];
        var reverseSets = new HashSet<int>[n];
        var hasSelfLoop = new bool[n];
        for (var i = 0; i < n; i++)
        {
            forwardSets[i] = new HashSet<int>();
            reverseSets[i] = new HashSet<int>();
        }

        for (var i = 0; i < edgeList.Count; i++)
        {
            var u = indexByVertex[edgeList[i].Source];
            var v = indexByVertex[edgeList[i].Target];
            if (u == v)
            {
                hasSelfLoop[u] = true;
                continue;
            }

            if (forwardSets[u].Add(v))
            {
                reverseSets[v].Add(u);
            }
        }

        var forward = new int[n][];
        var reverse = new int[n][];
        for (var i = 0; i < n; i++)
        {
            var f = forwardSets[i].ToArray();
            Array.Sort(f);
            forward[i] = f;

            var r = reverseSets[i].ToArray();
            Array.Sort(r);
            reverse[i] = r;
        }

        return (orderedVertices, forward, reverse, hasSelfLoop);
    }
}
