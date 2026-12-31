using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Graph.Model;

public enum ValidationSeverity
{
    Info,
    Warning,
    Error
}

public sealed record GraphValidationIssue(
    ValidationSeverity Severity,
    string Code,
    string Message,
    long? VertexId = null,
    long? EdgeId = null);

public sealed record GraphValidationReport(
    IReadOnlyList<GraphValidationIssue> Issues,
    bool HasCycles,
    int SelfLoopCount,
    int ParallelEdgeCount,
    int WeaklyConnectedComponents,
    int NegativeWeightCount)
{
    public bool IsValid => !Issues.Any(i => i.Severity == ValidationSeverity.Error);
    public IEnumerable<GraphValidationIssue> Errors => Issues.Where(i => i.Severity == ValidationSeverity.Error);
    public IEnumerable<GraphValidationIssue> Warnings => Issues.Where(i => i.Severity == ValidationSeverity.Warning);
}

public sealed class DirectedGraphValidator
{
    public GraphValidationReport Validate(
        CsrGraph graph,
        bool requireAcyclic = false,
        bool allowSelfLoops = true,
        bool allowParallelEdges = true,
        bool requireNonNegativeWeights = false)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var issues = new List<GraphValidationIssue>();
        int n = graph.VertexCount;
        int m = graph.EdgeCount;

        ReadOnlySpan<long> vertexIds = graph.VertexIds;
        ReadOnlySpan<int> offsets = graph.RowOffsets;
        ReadOnlySpan<int> cols = graph.ColumnIndices;
        ReadOnlySpan<long> edgeIds = graph.EdgeIds;
        ReadOnlySpan<double> weights = graph.Weights;

        if (offsets.Length != n + 1)
        {
            issues.Add(new GraphValidationIssue(ValidationSeverity.Error, "CSR_OFFSETS_LENGTH",
                $"RowOffsets length {offsets.Length} does not equal VertexCount + 1 ({n + 1})."));
            return new GraphValidationReport(issues, false, 0, 0, 0, 0);
        }

        if (offsets[0] != 0 || offsets[n] != m)
        {
            issues.Add(new GraphValidationIssue(ValidationSeverity.Error, "CSR_OFFSETS_BOUNDS",
                $"RowOffsets bounds must be [0, {m}], got [{offsets[0]}, {offsets[n]}]."));
        }

        var seenVertices = new HashSet<long>(n);
        for (int v = 0; v < n; v++)
        {
            if (!seenVertices.Add(vertexIds[v]))
                issues.Add(new GraphValidationIssue(ValidationSeverity.Error, "DUPLICATE_VERTEX",
                    $"Duplicate vertex ID {vertexIds[v]}.", vertexIds[v]));
            if (offsets[v] > offsets[v + 1])
                issues.Add(new GraphValidationIssue(ValidationSeverity.Error, "CSR_OFFSETS_MONOTONICITY",
                    $"RowOffsets decreased at vertex index {v}.", vertexIds[v]));
        }

        int selfLoops = 0;
        int parallelEdges = 0;
        int negativeWeights = 0;
        var targetSet = new HashSet<int>();

        for (int u = 0; u < n; u++)
        {
            targetSet.Clear();
            int start = offsets[u];
            int end = offsets[u + 1];
            for (int e = start; e < end; e++)
            {
                int v = cols[e];
                if ((uint)v >= (uint)n)
                {
                    issues.Add(new GraphValidationIssue(ValidationSeverity.Error, "EDGE_TARGET_RANGE",
                        $"Edge target index {v} is out of range [0, {n}).", vertexIds[u], edgeIds[e]));
                    continue;
                }

                if (v == u)
                {
                    selfLoops++;
                    if (!allowSelfLoops)
                        issues.Add(new GraphValidationIssue(ValidationSeverity.Error, "SELF_LOOP",
                            $"Disallowed self-loop on vertex {vertexIds[u]}.", vertexIds[u], edgeIds[e]));
                }

                if (!targetSet.Add(v))
                {
                    parallelEdges++;
                    if (!allowParallelEdges)
                        issues.Add(new GraphValidationIssue(ValidationSeverity.Error, "PARALLEL_EDGE",
                            $"Disallowed parallel edge from {vertexIds[u]} to {vertexIds[v]}.", vertexIds[u], edgeIds[e]));
                }

                double w = weights[e];
                if (!double.IsFinite(w))
                {
                    issues.Add(new GraphValidationIssue(ValidationSeverity.Error, "NON_FINITE_WEIGHT",
                        $"Edge weight {w} is not finite.", vertexIds[u], edgeIds[e]));
                }
                else if (w < 0.0)
                {
                    negativeWeights++;
                    if (requireNonNegativeWeights)
                        issues.Add(new GraphValidationIssue(ValidationSeverity.Error, "NEGATIVE_WEIGHT",
                            $"Negative edge weight {w} violates non-negative requirement.", vertexIds[u], edgeIds[e]));
                }
            }
        }

        bool hasCycles = !IsAcyclic(graph);
        if (requireAcyclic && hasCycles)
            issues.Add(new GraphValidationIssue(ValidationSeverity.Error, "CYCLE_DETECTED",
                "Directed graph contains at least one cycle."));

        int components = CountWeaklyConnectedComponents(graph);
        return new GraphValidationReport(issues, hasCycles, selfLoops, parallelEdges, components, negativeWeights);
    }

    public bool IsAcyclic(CsrGraph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);
        int n = graph.VertexCount;
        var color = new byte[n];
        var stack = new Stack<(int Vertex, int NextEdge)>();

        for (int start = 0; start < n; start++)
        {
            if (color[start] != 0)
                continue;

            color[start] = 1;
            stack.Push((start, graph.RowOffsets[start]));

            while (stack.Count > 0)
            {
                (int u, int edgePos) = stack.Pop();
                int end = graph.RowOffsets[u + 1];
                if (edgePos < end)
                {
                    stack.Push((u, edgePos + 1));
                    int v = graph.ColumnIndices[edgePos];
                    if ((uint)v >= (uint)n)
                        continue;
                    if (color[v] == 1)
                        return false;
                    if (color[v] == 0)
                    {
                        color[v] = 1;
                        stack.Push((v, graph.RowOffsets[v]));
                    }
                }
                else
                {
                    color[u] = 2;
                }
            }
        }
        return true;
    }

    public IReadOnlyList<(long VertexId, long EdgeId)> FindSelfLoops(CsrGraph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var loops = new List<(long VertexId, long EdgeId)>();
        for (int u = 0; u < graph.VertexCount; u++)
        {
            (int start, int end) = graph.GetEdgeRange(u);
            for (int e = start; e < end; e++)
            {
                if (graph.ColumnIndices[e] == u)
                    loops.Add((graph.VertexIds[u], graph.EdgeIds[e]));
            }
        }
        return loops;
    }

    public int CountWeaklyConnectedComponents(CsrGraph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);
        int n = graph.VertexCount;
        if (n == 0)
            return 0;

        int[] parent = new int[n];
        int[] rank = new int[n];
        for (int i = 0; i < n; i++)
            parent[i] = i;

        int components = n;
        for (int u = 0; u < n; u++)
        {
            (int start, int end) = graph.GetEdgeRange(u);
            for (int e = start; e < end; e++)
            {
                int v = graph.ColumnIndices[e];
                if ((uint)v >= (uint)n)
                    continue;
                int ru = Find(parent, u);
                int rv = Find(parent, v);
                if (ru == rv)
                    continue;
                if (rank[ru] < rank[rv])
                    parent[ru] = rv;
                else if (rank[ru] > rank[rv])
                    parent[rv] = ru;
                else
                {
                    parent[rv] = ru;
                    rank[ru]++;
                }
                components--;
            }
        }
        return components;
    }

    public IReadOnlyList<GraphValidationIssue> ValidateWeightMap(
        CsrGraph graph,
        EdgeWeightPropertyMap weightMap,
        bool requireNonNegative = false,
        string? layer = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(weightMap);
        var issues = new List<GraphValidationIssue>();
        ReadOnlySpan<long> edgeIds = graph.EdgeIds;
        for (int i = 0; i < edgeIds.Length; i++)
        {
            double weight = weightMap.GetWeight(edgeIds[i], layer);
            if (!double.IsFinite(weight))
                issues.Add(new GraphValidationIssue(ValidationSeverity.Error, "NON_FINITE_WEIGHT",
                    $"Weight map value {weight} is not finite.", EdgeId: edgeIds[i]));
            else if (requireNonNegative && weight < 0.0)
                issues.Add(new GraphValidationIssue(ValidationSeverity.Error, "NEGATIVE_WEIGHT",
                    $"Weight map value {weight} is negative.", EdgeId: edgeIds[i]));
        }
        return issues;
    }

    private static int Find(int[] parent, int x)
    {
        while (parent[x] != x)
        {
            parent[x] = parent[parent[x]];
            x = parent[x];
        }
        return x;
    }
}
