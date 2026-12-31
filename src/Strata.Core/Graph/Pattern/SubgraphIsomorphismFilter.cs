using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Graph.Pattern;

public sealed record PatternEdge(string Source, string Target, string? Label = null);

public sealed class PatternGraph
{
    public PatternGraph(
        IReadOnlyDictionary<string, string?> nodeLabels,
        IReadOnlyList<PatternEdge> edges)
    {
        ArgumentNullException.ThrowIfNull(nodeLabels);
        ArgumentNullException.ThrowIfNull(edges);

        foreach (var edge in edges)
        {
            if (!nodeLabels.ContainsKey(edge.Source) || !nodeLabels.ContainsKey(edge.Target))
            {
                throw new ArgumentException(
                    $"Pattern edge ({edge.Source} -> {edge.Target}) references an undeclared node.",
                    nameof(edges));
            }
        }

        NodeLabels = nodeLabels;
        Edges = edges;
    }

    public IReadOnlyDictionary<string, string?> NodeLabels { get; }
    public IReadOnlyList<PatternEdge> Edges { get; }
}

public sealed record SubgraphMapping(
    IReadOnlyDictionary<string, string> NodeMap,
    IReadOnlyList<IndexedEdge> MatchedEdges);

public sealed class SubgraphIsomorphismFilter
{
    public IReadOnlyList<SubgraphMapping> FindMappings(
        EdgeLabelIndexLookup target,
        IReadOnlyDictionary<string, string> targetNodeLabels,
        PatternGraph pattern,
        int maxMappings = 100,
        bool inducedOnly = false)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(targetNodeLabels);
        ArgumentNullException.ThrowIfNull(pattern);

        if (maxMappings <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxMappings), "maxMappings must be positive.");
        }

        if (pattern.NodeLabels.Count == 0)
        {
            return Array.Empty<SubgraphMapping>();
        }

        var ordering = ComputeSearchOrder(pattern);
        var results = new List<SubgraphMapping>();
        var currentMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var usedTargets = new HashSet<string>(StringComparer.Ordinal);

        Backtrack(
            target,
            targetNodeLabels,
            pattern,
            ordering,
            0,
            currentMap,
            usedTargets,
            inducedOnly,
            maxMappings,
            results);

        return results;
    }

    public bool IsIsomorphicSubgraph(
        EdgeLabelIndexLookup target,
        IReadOnlyDictionary<string, string> targetNodeLabels,
        PatternGraph pattern,
        bool inducedOnly = false)
    {
        return FindMappings(target, targetNodeLabels, pattern, maxMappings: 1, inducedOnly).Count > 0;
    }

    public IReadOnlyList<string> FilterMatchingCandidates(
        EdgeLabelIndexLookup target,
        IReadOnlyDictionary<string, string> targetNodeLabels,
        PatternGraph pattern,
        IEnumerable<string> candidateStartNodes,
        string anchorPatternNode,
        bool inducedOnly = false)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(targetNodeLabels);
        ArgumentNullException.ThrowIfNull(pattern);
        ArgumentNullException.ThrowIfNull(candidateStartNodes);

        if (!pattern.NodeLabels.ContainsKey(anchorPatternNode))
        {
            throw new ArgumentException($"Anchor pattern node '{anchorPatternNode}' does not exist.", nameof(anchorPatternNode));
        }

        var matched = new List<string>();
        var ordering = ComputeSearchOrder(pattern, anchorPatternNode);

        foreach (var candidate in candidateStartNodes)
        {
            if (!IsNodeLabelCompatible(targetNodeLabels, candidate, pattern.NodeLabels[anchorPatternNode]))
            {
                continue;
            }

            var currentMap = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [anchorPatternNode] = candidate
            };
            var usedTargets = new HashSet<string>(StringComparer.Ordinal) { candidate };
            var probe = new List<SubgraphMapping>();

            Backtrack(
                target,
                targetNodeLabels,
                pattern,
                ordering,
                1,
                currentMap,
                usedTargets,
                inducedOnly,
                maxMappings: 1,
                probe);

            if (probe.Count > 0)
            {
                matched.Add(candidate);
            }
        }

        return matched;
    }

    private static List<string> ComputeSearchOrder(PatternGraph pattern, string? anchorNode = null)
    {
        var degrees = pattern.NodeLabels.Keys.ToDictionary(k => k, _ => 0, StringComparer.Ordinal);
        foreach (var edge in pattern.Edges)
        {
            degrees[edge.Source]++;
            degrees[edge.Target]++;
        }

        var ordered = pattern.NodeLabels.Keys
            .Where(k => !string.Equals(k, anchorNode, StringComparison.Ordinal))
            .OrderByDescending(k => degrees[k])
            .ThenBy(k => pattern.NodeLabels[k] is null ? 1 : 0)
            .ThenBy(k => k, StringComparer.Ordinal)
            .ToList();

        if (anchorNode is not null)
        {
            ordered.Insert(0, anchorNode);
        }

        return ordered;
    }

    private static void Backtrack(
        EdgeLabelIndexLookup target,
        IReadOnlyDictionary<string, string> targetNodeLabels,
        PatternGraph pattern,
        List<string> ordering,
        int index,
        Dictionary<string, string> currentMap,
        HashSet<string> usedTargets,
        bool inducedOnly,
        int maxMappings,
        List<SubgraphMapping> results)
    {
        if (results.Count >= maxMappings)
        {
            return;
        }

        if (index == ordering.Count)
        {
            if (TryCollectMatchedEdges(target, pattern, currentMap, inducedOnly, out var matchedEdges))
            {
                results.Add(new SubgraphMapping(new Dictionary<string, string>(currentMap, StringComparer.Ordinal), matchedEdges));
            }

            return;
        }

        var patternNode = ordering[index];
        var requiredLabel = pattern.NodeLabels[patternNode];
        var candidates = GetCandidateTargets(target, targetNodeLabels, pattern, patternNode, requiredLabel, currentMap);

        foreach (var targetNode in candidates)
        {
            if (usedTargets.Contains(targetNode))
            {
                continue;
            }

            currentMap[patternNode] = targetNode;
            if (CheckPartialEdges(target, pattern, currentMap, patternNode))
            {
                usedTargets.Add(targetNode);
                Backtrack(
                    target,
                    targetNodeLabels,
                    pattern,
                    ordering,
                    index + 1,
                    currentMap,
                    usedTargets,
                    inducedOnly,
                    maxMappings,
                    results);
                usedTargets.Remove(targetNode);
            }

            currentMap.Remove(patternNode);
            if (results.Count >= maxMappings)
            {
                break;
            }
        }
    }

    private static IEnumerable<string> GetCandidateTargets(
        EdgeLabelIndexLookup target,
        IReadOnlyDictionary<string, string> targetNodeLabels,
        PatternGraph pattern,
        string patternNode,
        string? requiredLabel,
        Dictionary<string, string> currentMap)
    {
        HashSet<string>? constrained = null;

        foreach (var edge in pattern.Edges)
        {
            if (string.Equals(edge.Target, patternNode, StringComparison.Ordinal) &&
                currentMap.TryGetValue(edge.Source, out var mappedSource))
            {
                var neighbors = target.GetOutgoing(mappedSource, edge.Label)
                    .Select(e => e.TargetId)
                    .Where(id => IsNodeLabelCompatible(targetNodeLabels, id, requiredLabel));
                constrained = IntersectOrInit(constrained, neighbors);
            }
            else if (string.Equals(edge.Source, patternNode, StringComparison.Ordinal) &&
                     currentMap.TryGetValue(edge.Target, out var mappedTarget))
            {
                var neighbors = target.GetIncoming(mappedTarget, edge.Label)
                    .Select(e => e.SourceId)
                    .Where(id => IsNodeLabelCompatible(targetNodeLabels, id, requiredLabel));
                constrained = IntersectOrInit(constrained, neighbors);
            }

            if (constrained is not null && constrained.Count == 0)
            {
                return Array.Empty<string>();
            }
        }

        if (constrained is not null)
        {
            return constrained;
        }

        return targetNodeLabels.Keys.Where(id => IsNodeLabelCompatible(targetNodeLabels, id, requiredLabel));
    }

    private static HashSet<string> IntersectOrInit(HashSet<string>? current, IEnumerable<string> next)
    {
        var set = new HashSet<string>(next, StringComparer.Ordinal);
        if (current is null)
        {
            return set;
        }

        current.IntersectWith(set);
        return current;
    }

    private static bool IsNodeLabelCompatible(
        IReadOnlyDictionary<string, string> targetNodeLabels,
        string targetNodeId,
        string? requiredLabel)
    {
        if (!targetNodeLabels.TryGetValue(targetNodeId, out var actualLabel))
        {
            return false;
        }

        return requiredLabel is null || string.Equals(actualLabel, requiredLabel, StringComparison.Ordinal);
    }

    private static bool CheckPartialEdges(
        EdgeLabelIndexLookup target,
        PatternGraph pattern,
        Dictionary<string, string> currentMap,
        string newlyMappedNode)
    {
        foreach (var edge in pattern.Edges)
        {
            var involvesNew = string.Equals(edge.Source, newlyMappedNode, StringComparison.Ordinal) ||
                              string.Equals(edge.Target, newlyMappedNode, StringComparison.Ordinal);
            if (!involvesNew)
            {
                continue;
            }

            if (!currentMap.TryGetValue(edge.Source, out var mappedSource) ||
                !currentMap.TryGetValue(edge.Target, out var mappedTarget))
            {
                continue;
            }

            var exists = target.GetOutgoing(mappedSource, edge.Label)
                .Any(e => string.Equals(e.TargetId, mappedTarget, StringComparison.Ordinal));
            if (!exists)
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryCollectMatchedEdges(
        EdgeLabelIndexLookup target,
        PatternGraph pattern,
        Dictionary<string, string> currentMap,
        bool inducedOnly,
        out IReadOnlyList<IndexedEdge> matchedEdges)
    {
        var list = new List<IndexedEdge>(pattern.Edges.Count);
        var usedEdgeIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var edge in pattern.Edges)
        {
            var mappedSource = currentMap[edge.Source];
            var mappedTarget = currentMap[edge.Target];
            var match = target.GetOutgoing(mappedSource, edge.Label)
                .FirstOrDefault(e => string.Equals(e.TargetId, mappedTarget, StringComparison.Ordinal) &&
                                     !usedEdgeIds.Contains(e.EdgeId));
            if (match is null)
            {
                matchedEdges = Array.Empty<IndexedEdge>();
                return false;
            }

            usedEdgeIds.Add(match.EdgeId);
            list.Add(match);
        }

        if (inducedOnly)
        {
            var mappedNodes = new HashSet<string>(currentMap.Values, StringComparer.Ordinal);
            var actualInducedEdgeCount = 0;
            foreach (var nodeId in mappedNodes)
            {
                foreach (var edge in target.GetOutgoing(nodeId))
                {
                    if (mappedNodes.Contains(edge.TargetId))
                    {
                        actualInducedEdgeCount++;
                    }
                }
            }

            if (actualInducedEdgeCount != list.Count)
            {
                matchedEdges = Array.Empty<IndexedEdge>();
                return false;
            }
        }

        matchedEdges = list;
        return true;
    }
}
