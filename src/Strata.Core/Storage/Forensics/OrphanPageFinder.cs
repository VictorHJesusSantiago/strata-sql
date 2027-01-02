using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Storage.Forensics;

public sealed record OrphanComponent(
    int ComponentId,
    int EntryCandidatePageId,
    IReadOnlyList<int> PageIds)
{
    public int PageCount => PageIds.Count;
}

public sealed record MissingPageReference(
    int SourcePageId,
    int MissingTargetPageId);

public sealed record OrphanAnalysisReport(
    int TotalAllocatedPages,
    IReadOnlyList<int> ReachablePages,
    IReadOnlyList<int> OrphanPages,
    IReadOnlyList<int> FreeListConflicts,
    IReadOnlyList<int> UnallocatedFreeEntries,
    IReadOnlyList<MissingPageReference> MissingReferences,
    IReadOnlyList<OrphanComponent> OrphanComponents)
{
    public bool IsClean =>
        OrphanPages.Count == 0 &&
        FreeListConflicts.Count == 0 &&
        UnallocatedFreeEntries.Count == 0 &&
        MissingReferences.Count == 0;
}

public sealed class OrphanPageFinder
{
    public OrphanAnalysisReport Analyze(
        IEnumerable<int> allocatedPages,
        IEnumerable<int> rootPages,
        IReadOnlyDictionary<int, IReadOnlyList<int>> adjacency,
        IEnumerable<int>? freeListPages = null)
    {
        ArgumentNullException.ThrowIfNull(allocatedPages);
        ArgumentNullException.ThrowIfNull(rootPages);
        ArgumentNullException.ThrowIfNull(adjacency);

        HashSet<int> allocatedSet = new(allocatedPages);
        HashSet<int> freeSet = freeListPages is null ? new HashSet<int>() : new HashSet<int>(freeListPages);
        HashSet<int> reachableSet = new();
        List<MissingPageReference> missingReferences = new();
        Queue<int> queue = new();

        foreach (int root in rootPages.Distinct().OrderBy(static id => id))
        {
            if (!allocatedSet.Contains(root))
            {
                missingReferences.Add(new MissingPageReference(-1, root));
                continue;
            }
            if (reachableSet.Add(root))
            {
                queue.Enqueue(root);
            }
        }

        while (queue.Count > 0)
        {
            int current = queue.Dequeue();
            if (!adjacency.TryGetValue(current, out IReadOnlyList<int>? neighbors) || neighbors is null)
            {
                continue;
            }

            foreach (int target in neighbors)
            {
                if (!allocatedSet.Contains(target))
                {
                    missingReferences.Add(new MissingPageReference(current, target));
                    continue;
                }

                if (reachableSet.Add(target))
                {
                    queue.Enqueue(target);
                }
            }
        }

        List<int> sortedReachable = reachableSet.OrderBy(static id => id).ToList();
        List<int> orphanPages = allocatedSet
            .Where(id => !reachableSet.Contains(id) && !freeSet.Contains(id))
            .OrderBy(static id => id)
            .ToList();

        List<int> freeListConflicts = freeSet
            .Where(reachableSet.Contains)
            .OrderBy(static id => id)
            .ToList();

        List<int> unallocatedFreeEntries = freeSet
            .Where(id => !allocatedSet.Contains(id))
            .OrderBy(static id => id)
            .ToList();

        List<MissingPageReference> sortedMissing = missingReferences
            .Distinct()
            .OrderBy(static r => r.SourcePageId)
            .ThenBy(static r => r.MissingTargetPageId)
            .ToList();

        IReadOnlyList<OrphanComponent> components = FindUnreachableComponents(orphanPages, adjacency);

        return new OrphanAnalysisReport(
            allocatedSet.Count,
            sortedReachable,
            orphanPages,
            freeListConflicts,
            unallocatedFreeEntries,
            sortedMissing,
            components);
    }

    public IReadOnlyList<OrphanComponent> FindUnreachableComponents(
        IReadOnlyList<int> orphanPages,
        IReadOnlyDictionary<int, IReadOnlyList<int>> adjacency)
    {
        ArgumentNullException.ThrowIfNull(orphanPages);
        ArgumentNullException.ThrowIfNull(adjacency);

        HashSet<int> orphanSet = new(orphanPages);
        Dictionary<int, int> inDegree = new(orphanSet.Count);
        Dictionary<int, List<int>> undirected = new(orphanSet.Count);

        foreach (int id in orphanSet)
        {
            inDegree[id] = 0;
            undirected[id] = new List<int>();
        }

        foreach (int source in orphanSet)
        {
            if (!adjacency.TryGetValue(source, out IReadOnlyList<int>? neighbors) || neighbors is null)
            {
                continue;
            }

            foreach (int target in neighbors)
            {
                if (!orphanSet.Contains(target) || target == source)
                {
                    continue;
                }

                inDegree[target]++;
                undirected[source].Add(target);
                undirected[target].Add(source);
            }
        }

        HashSet<int> visited = new();
        List<OrphanComponent> components = new();
        int nextComponentId = 1;

        foreach (int seed in orphanPages.OrderBy(static id => id))
        {
            if (!visited.Add(seed))
            {
                continue;
            }

            List<int> memberIds = new();
            Queue<int> queue = new();
            queue.Enqueue(seed);

            while (queue.Count > 0)
            {
                int current = queue.Dequeue();
                memberIds.Add(current);

                foreach (int neighbor in undirected[current])
                {
                    if (visited.Add(neighbor))
                    {
                        queue.Enqueue(neighbor);
                    }
                }
            }

            memberIds.Sort();
            int entryCandidate = memberIds
                .OrderBy(id => inDegree[id])
                .ThenBy(static id => id)
                .First();

            components.Add(new OrphanComponent(nextComponentId++, entryCandidate, memberIds));
        }

        return components;
    }

    public static long ComputeReclaimableBytes(OrphanAnalysisReport report, int pageSize = PageManager.PageSize)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (pageSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pageSize), pageSize, "Page size must be positive.");
        }

        return (long)report.OrphanPages.Count * pageSize;
    }

    public static IReadOnlyList<int> SuggestSafeReclaimSet(OrphanAnalysisReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        HashSet<int> conflicted = new(report.FreeListConflicts);
        return report.OrphanPages
            .Where(id => !conflicted.Contains(id))
            .OrderBy(static id => id)
            .ToList();
    }
}
