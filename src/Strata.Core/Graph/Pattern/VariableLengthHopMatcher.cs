using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Graph.Pattern;

public sealed record HopMatchOptions(
    int MinHops = 1,
    int MaxHops = 3,
    bool AllowCycles = false,
    bool Undirected = false,
    int MaxResults = 1000,
    IReadOnlySet<string>? AllowedLabels = null);

public sealed record MatchedPath(
    IReadOnlyList<string> NodeIds,
    IReadOnlyList<IndexedEdge> Edges)
{
    public int HopCount => Edges.Count;
    public string StartNodeId => NodeIds[0];
    public string EndNodeId => NodeIds[NodeIds.Count - 1];
}

public sealed class VariableLengthHopMatcher
{
    public IReadOnlyList<MatchedPath> FindPaths(
        EdgeLabelIndexLookup index,
        string startNodeId,
        string? targetNodeId = null,
        HopMatchOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(index);
        if (string.IsNullOrWhiteSpace(startNodeId))
        {
            throw new ArgumentException("Start node ID cannot be null or whitespace.", nameof(startNodeId));
        }

        var opts = options ?? new HopMatchOptions();
        ValidateOptions(opts);

        var results = new List<MatchedPath>();
        var queue = new Queue<TraversalState>();
        var initialNodes = new List<string> { startNodeId };
        var initialVisited = opts.AllowCycles
            ? new HashSet<string>(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal) { startNodeId };

        queue.Enqueue(new TraversalState(startNodeId, initialNodes, new List<IndexedEdge>(), initialVisited));

        while (queue.Count > 0 && results.Count < opts.MaxResults)
        {
            var current = queue.Dequeue();
            var depth = current.Edges.Count;

            if (depth >= opts.MinHops && (targetNodeId is null || string.Equals(current.NodeId, targetNodeId, StringComparison.Ordinal)))
            {
                results.Add(new MatchedPath(current.NodeIds.ToArray(), current.Edges.ToArray()));
                if (results.Count >= opts.MaxResults)
                {
                    break;
                }
            }

            if (depth >= opts.MaxHops)
            {
                continue;
            }

            var candidates = GetCandidateSteps(index, current.NodeId, opts.Undirected, opts.AllowedLabels);
            foreach (var step in candidates)
            {
                if (!opts.AllowCycles && current.Visited.Contains(step.NextNodeId))
                {
                    continue;
                }

                var nextNodes = new List<string>(current.NodeIds) { step.NextNodeId };
                var nextEdges = new List<IndexedEdge>(current.Edges) { step.Edge };
                var nextVisited = opts.AllowCycles
                    ? current.Visited
                    : new HashSet<string>(current.Visited, StringComparer.Ordinal) { step.NextNodeId };

                queue.Enqueue(new TraversalState(step.NextNodeId, nextNodes, nextEdges, nextVisited));
            }
        }

        return results;
    }

    public IReadOnlyDictionary<string, int> FindReachableNodes(
        EdgeLabelIndexLookup index,
        string startNodeId,
        HopMatchOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(index);
        if (string.IsNullOrWhiteSpace(startNodeId))
        {
            throw new ArgumentException("Start node ID cannot be null or whitespace.", nameof(startNodeId));
        }

        var opts = options ?? new HopMatchOptions();
        ValidateOptions(opts);

        var distances = new Dictionary<string, int>(StringComparer.Ordinal);
        var queue = new Queue<(string NodeId, int Depth)>();
        var visited = new HashSet<string>(StringComparer.Ordinal) { startNodeId };
        queue.Enqueue((startNodeId, 0));

        if (opts.MinHops == 0)
        {
            distances[startNodeId] = 0;
        }

        while (queue.Count > 0)
        {
            var (nodeId, depth) = queue.Dequeue();
            if (depth >= opts.MaxHops)
            {
                continue;
            }

            var steps = GetCandidateSteps(index, nodeId, opts.Undirected, opts.AllowedLabels);
            foreach (var step in steps)
            {
                var nextDepth = depth + 1;
                if (!visited.Add(step.NextNodeId))
                {
                    continue;
                }

                if (nextDepth >= opts.MinHops && !distances.ContainsKey(step.NextNodeId))
                {
                    distances[step.NextNodeId] = nextDepth;
                }

                queue.Enqueue((step.NextNodeId, nextDepth));
            }
        }

        return distances;
    }

    public bool HasPath(
        EdgeLabelIndexLookup index,
        string startNodeId,
        string targetNodeId,
        HopMatchOptions? options = null)
    {
        if (string.IsNullOrWhiteSpace(targetNodeId))
        {
            throw new ArgumentException("Target node ID cannot be null or whitespace.", nameof(targetNodeId));
        }

        var effectiveOptions = (options ?? new HopMatchOptions()) with { MaxResults = 1 };
        return FindPaths(index, startNodeId, targetNodeId, effectiveOptions).Count > 0;
    }

    private static IReadOnlyList<(string NextNodeId, IndexedEdge Edge)> GetCandidateSteps(
        EdgeLabelIndexLookup index,
        string nodeId,
        bool undirected,
        IReadOnlySet<string>? allowedLabels)
    {
        var steps = new List<(string NextNodeId, IndexedEdge Edge)>();
        var seenEdges = new HashSet<string>(StringComparer.Ordinal);

        foreach (var edge in index.GetOutgoing(nodeId))
        {
            if (allowedLabels is not null && !allowedLabels.Contains(edge.Label))
            {
                continue;
            }

            if (seenEdges.Add(edge.EdgeId))
            {
                steps.Add((edge.TargetId, edge));
            }
        }

        if (undirected)
        {
            foreach (var edge in index.GetIncoming(nodeId))
            {
                if (allowedLabels is not null && !allowedLabels.Contains(edge.Label))
                {
                    continue;
                }

                if (seenEdges.Add(edge.EdgeId))
                {
                    steps.Add((edge.SourceId, edge));
                }
            }
        }

        return steps;
    }

    private static void ValidateOptions(HopMatchOptions options)
    {
        if (options.MinHops < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MinHops cannot be negative.");
        }

        if (options.MaxHops < options.MinHops)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxHops must be greater than or equal to MinHops.");
        }

        if (options.MaxResults <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxResults must be positive.");
        }
    }

    private sealed record TraversalState(
        string NodeId,
        List<string> NodeIds,
        List<IndexedEdge> Edges,
        HashSet<string> Visited);
}
