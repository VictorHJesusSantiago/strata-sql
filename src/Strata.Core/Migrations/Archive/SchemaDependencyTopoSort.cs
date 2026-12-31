using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Migrations.Archive;

public sealed record SchemaObjectNode(
    string Id,
    string Kind,
    IReadOnlyList<string> DependsOn);

public sealed record TopoSortResult(
    IReadOnlyList<string> OrderedIds,
    IReadOnlyList<IReadOnlyList<string>> Layers,
    IReadOnlyList<IReadOnlyList<string>> Cycles,
    bool IsAcyclic);

public sealed class SchemaDependencyTopoSort
{
    public TopoSortResult Sort(IReadOnlyList<SchemaObjectNode> nodes, bool allowExternalReferences = false)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        if (nodes.Count == 0)
        {
            return new TopoSortResult(
                Array.Empty<string>(),
                Array.Empty<IReadOnlyList<string>>(),
                Array.Empty<IReadOnlyList<string>>(),
                true);
        }

        var nodeMap = BuildNodeMap(nodes);
        var dependencies = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var dependents = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var inDegree = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var id in nodeMap.Keys)
        {
            dependencies[id] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            dependents[id] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            inDegree[id] = 0;
        }

        foreach (var node in nodes)
        {
            foreach (var dep in node.DependsOn)
            {
                if (!nodeMap.ContainsKey(dep))
                {
                    if (allowExternalReferences)
                    {
                        continue;
                    }

                    throw new InvalidOperationException($"Node '{node.Id}' depends on unknown object '{dep}'.");
                }

                if (dependencies[node.Id].Add(dep))
                {
                    dependents[dep].Add(node.Id);
                    inDegree[node.Id]++;
                }
            }
        }

        var ready = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, degree) in inDegree)
        {
            if (degree == 0)
            {
                ready.Add(id);
            }
        }

        var ordered = new List<string>(nodes.Count);
        var layers = new List<IReadOnlyList<string>>();

        while (ready.Count > 0)
        {
            var currentLayer = ready.ToList();
            ready.Clear();
            layers.Add(currentLayer);

            foreach (var current in currentLayer)
            {
                ordered.Add(current);
                foreach (var next in dependents[current])
                {
                    inDegree[next]--;
                    if (inDegree[next] == 0)
                    {
                        ready.Add(next);
                    }
                }
            }
        }

        if (ordered.Count == nodes.Count)
        {
            return new TopoSortResult(ordered, layers, Array.Empty<IReadOnlyList<string>>(), true);
        }

        var remaining = nodeMap.Keys.Where(id => inDegree[id] > 0).ToList();
        var cycles = FindCycles(remaining, dependencies);
        return new TopoSortResult(ordered, layers, cycles, false);
    }

    public IReadOnlyList<string> GetDropOrder(IReadOnlyList<SchemaObjectNode> nodes, bool allowExternalReferences = false)
    {
        var result = Sort(nodes, allowExternalReferences);
        if (!result.IsAcyclic)
        {
            var cycleSummary = string.Join("; ", result.Cycles.Select(c => string.Join(" -> ", c)));
            throw new InvalidOperationException($"Cannot compute drop order because cycles exist: {cycleSummary}");
        }

        var reversed = result.OrderedIds.ToList();
        reversed.Reverse();
        return reversed;
    }

    public IReadOnlyList<string> FindTransitiveDependencies(
        IReadOnlyList<SchemaObjectNode> nodes,
        string startId,
        bool allowExternalReferences = false)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        var nodeMap = BuildNodeMap(nodes);
        if (!nodeMap.TryGetValue(startId, out var startNode))
        {
            throw new KeyNotFoundException($"Schema object '{startId}' was not found.");
        }

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>();

        foreach (var dep in startNode.DependsOn)
        {
            queue.Enqueue(dep);
        }

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (string.Equals(current, startId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!nodeMap.TryGetValue(current, out var currentNode))
            {
                if (allowExternalReferences)
                {
                    visited.Add(current);
                    continue;
                }

                throw new InvalidOperationException($"Unknown dependency '{current}' encountered.");
            }

            if (!visited.Add(currentNode.Id))
            {
                continue;
            }

            foreach (var next in currentNode.DependsOn)
            {
                queue.Enqueue(next);
            }
        }

        return visited.OrderBy(id => id, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static Dictionary<string, SchemaObjectNode> BuildNodeMap(IReadOnlyList<SchemaObjectNode> nodes)
    {
        var map = new Dictionary<string, SchemaObjectNode>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in nodes)
        {
            if (string.IsNullOrWhiteSpace(node.Id))
            {
                throw new ArgumentException("Schema object ID cannot be null or whitespace.", nameof(nodes));
            }

            if (!map.TryAdd(node.Id, node))
            {
                throw new InvalidOperationException($"Duplicate schema object ID '{node.Id}'.");
            }
        }

        return map;
    }

    private static List<IReadOnlyList<string>> FindCycles(
        List<string> candidates,
        Dictionary<string, HashSet<string>> dependencies)
    {
        var index = 0;
        var indices = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var lowlink = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var onStack = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<string>();
        var candidateSet = new HashSet<string>(candidates, StringComparer.OrdinalIgnoreCase);
        var cycles = new List<IReadOnlyList<string>>();

        void StrongConnect(string v)
        {
            indices[v] = index;
            lowlink[v] = index;
            index++;
            stack.Push(v);
            onStack.Add(v);

            foreach (var w in dependencies[v].Where(candidateSet.Contains).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                if (!indices.ContainsKey(w))
                {
                    StrongConnect(w);
                    lowlink[v] = Math.Min(lowlink[v], lowlink[w]);
                }
                else if (onStack.Contains(w))
                {
                    lowlink[v] = Math.Min(lowlink[v], indices[w]);
                }
            }

            if (lowlink[v] == indices[v])
            {
                var component = new List<string>();
                string w;
                do
                {
                    w = stack.Pop();
                    onStack.Remove(w);
                    component.Add(w);
                }
                while (!string.Equals(w, v, StringComparison.OrdinalIgnoreCase));

                if (component.Count > 1 || dependencies[v].Contains(v))
                {
                    component.Sort(StringComparer.OrdinalIgnoreCase);
                    cycles.Add(component);
                }
            }
        }

        foreach (var node in candidates.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            if (!indices.ContainsKey(node))
            {
                StrongConnect(node);
            }
        }

        return cycles;
    }
}
