using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Storage.Forensics;

public enum ChainAnomalyKind
{
    MissingHead = 0,
    SelfLoop = 1,
    CycleDetected = 2,
    BrokenForwardLink = 3,
    BrokenBackwardLink = 4,
    PrevNextMismatch = 5,
    HeadHasPrevPointer = 6
}

public sealed record PageLinkNode(
    int PageId,
    int NextPageId,
    int PrevPageId = -1,
    long Lsn = 0);

public sealed record ChainAnomaly(
    int PageId,
    int RelatedPageId,
    ChainAnomalyKind Kind,
    string Detail);

public sealed record CycleInfo(
    int EntryPageId,
    int BackEdgeSourcePageId,
    IReadOnlyList<int> CycleMembers);

public sealed record ChainDiagnosticReport(
    int HeadPageId,
    bool IsHealthy,
    IReadOnlyList<int> TraversalOrder,
    CycleInfo? Cycle,
    IReadOnlyList<ChainAnomaly> Anomalies);

public sealed record ChainRepairAction(
    int PageId,
    string FieldName,
    int OldValue,
    int NewValue,
    string Reason);

public sealed record ChainRepairResult(
    int HeadPageId,
    IReadOnlyList<int> RepairedOrder,
    IReadOnlyList<ChainRepairAction> Actions,
    ChainDiagnosticReport PostRepairReport);

public sealed class PageLinkChainRepairer
{
    public ChainDiagnosticReport AnalyzeChain(
        IReadOnlyDictionary<int, PageLinkNode> nodes,
        int headPageId,
        int invalidPageId = -1)
    {
        ArgumentNullException.ThrowIfNull(nodes);

        List<ChainAnomaly> anomalies = new();
        List<int> order = new();

        if (!nodes.ContainsKey(headPageId))
        {
            anomalies.Add(new ChainAnomaly(
                headPageId,
                invalidPageId,
                ChainAnomalyKind.MissingHead,
                $"Head page {headPageId} does not exist in the page map."));
            return new ChainDiagnosticReport(headPageId, false, order, null, anomalies);
        }

        CycleInfo? cycle = DetectCycle(nodes, headPageId, invalidPageId);
        HashSet<int> visited = new();
        int currentId = headPageId;

        while (currentId != invalidPageId)
        {
            if (!nodes.TryGetValue(currentId, out PageLinkNode? current))
            {
                int prevId = order.Count > 0 ? order[^1] : invalidPageId;
                anomalies.Add(new ChainAnomaly(
                    prevId,
                    currentId,
                    ChainAnomalyKind.BrokenForwardLink,
                    $"Page {prevId} links forward to missing page {currentId}."));
                break;
            }

            if (!visited.Add(currentId))
            {
                break;
            }

            order.Add(currentId);
            if (current.NextPageId == currentId)
            {
                anomalies.Add(new ChainAnomaly(
                    currentId,
                    currentId,
                    ChainAnomalyKind.SelfLoop,
                    $"Page {currentId} points NextPageId to itself."));
                break;
            }

            currentId = current.NextPageId;
        }

        if (cycle is not null && cycle.CycleMembers.Count > 1)
        {
            anomalies.Add(new ChainAnomaly(
                cycle.BackEdgeSourcePageId,
                cycle.EntryPageId,
                ChainAnomalyKind.CycleDetected,
                $"Cycle detected: page {cycle.BackEdgeSourcePageId} loops back to {cycle.EntryPageId} ({cycle.CycleMembers.Count} nodes)."));
        }

        anomalies.AddRange(ValidateBiDirectionalConsistency(nodes, order, invalidPageId));

        return new ChainDiagnosticReport(headPageId, anomalies.Count == 0, order, cycle, anomalies);
    }

    public ChainRepairResult RepairChain(
        IDictionary<int, PageLinkNode> nodes,
        int headPageId,
        int invalidPageId = -1)
    {
        ArgumentNullException.ThrowIfNull(nodes);

        List<ChainRepairAction> actions = new();
        if (!nodes.ContainsKey(headPageId))
        {
            ChainDiagnosticReport missingReport = AnalyzeChain(
                new Dictionary<int, PageLinkNode>(nodes),
                headPageId,
                invalidPageId);
            return new ChainRepairResult(headPageId, Array.Empty<int>(), actions, missingReport);
        }

        List<int> order = new();
        HashSet<int> visited = new();
        int currentId = headPageId;

        while (currentId != invalidPageId && nodes.TryGetValue(currentId, out PageLinkNode? current))
        {
            if (!visited.Add(currentId))
            {
                break;
            }

            order.Add(currentId);
            int nextId = current.NextPageId;

            if (nextId == currentId)
            {
                actions.Add(new ChainRepairAction(currentId, nameof(PageLinkNode.NextPageId), nextId, invalidPageId, "Removed self-loop."));
                nodes[currentId] = current with { NextPageId = invalidPageId };
                break;
            }

            if (nextId != invalidPageId && visited.Contains(nextId))
            {
                actions.Add(new ChainRepairAction(currentId, nameof(PageLinkNode.NextPageId), nextId, invalidPageId, "Broke cycle back-edge."));
                nodes[currentId] = current with { NextPageId = invalidPageId };
                break;
            }

            if (nextId != invalidPageId && !nodes.ContainsKey(nextId))
            {
                actions.Add(new ChainRepairAction(currentId, nameof(PageLinkNode.NextPageId), nextId, invalidPageId, "Terminated dangling forward link."));
                nodes[currentId] = current with { NextPageId = invalidPageId };
                break;
            }

            currentId = nextId;
        }

        for (int i = 0; i < order.Count; i++)
        {
            int nodeId = order[i];
            int expectedPrev = i == 0 ? invalidPageId : order[i - 1];
            PageLinkNode node = nodes[nodeId];

            if (node.PrevPageId != expectedPrev)
            {
                string reason = i == 0
                    ? "Cleared non-empty PrevPageId on chain head."
                    : "Realigned PrevPageId to match forward chain order.";
                actions.Add(new ChainRepairAction(nodeId, nameof(PageLinkNode.PrevPageId), node.PrevPageId, expectedPrev, reason));
                nodes[nodeId] = node with { PrevPageId = expectedPrev };
            }
        }

        ChainDiagnosticReport postReport = AnalyzeChain(
            new Dictionary<int, PageLinkNode>(nodes),
            headPageId,
            invalidPageId);
        return new ChainRepairResult(headPageId, order, actions, postReport);
    }

    public CycleInfo? DetectCycle(
        IReadOnlyDictionary<int, PageLinkNode> nodes,
        int headPageId,
        int invalidPageId = -1)
    {
        ArgumentNullException.ThrowIfNull(nodes);

        if (!nodes.ContainsKey(headPageId))
        {
            return null;
        }

        int slow = headPageId;
        int fast = headPageId;
        bool hasCycle = false;

        while (true)
        {
            if (!TryAdvance(nodes, fast, invalidPageId, out int fastStep1) ||
                !TryAdvance(nodes, fastStep1, invalidPageId, out int fastStep2))
            {
                break;
            }

            TryAdvance(nodes, slow, invalidPageId, out slow);
            fast = fastStep2;

            if (slow == fast)
            {
                hasCycle = true;
                break;
            }
        }

        if (!hasCycle)
        {
            return null;
        }

        int entry = headPageId;
        while (entry != slow)
        {
            TryAdvance(nodes, entry, invalidPageId, out entry);
            TryAdvance(nodes, slow, invalidPageId, out slow);
        }

        List<int> members = new() { entry };
        int walker = entry;
        int backEdgeSource = entry;

        while (TryAdvance(nodes, walker, invalidPageId, out int next) && next != entry)
        {
            members.Add(next);
            walker = next;
            backEdgeSource = walker;
        }

        return new CycleInfo(entry, backEdgeSource, members);
    }

    public IReadOnlyList<ChainAnomaly> ValidateBiDirectionalConsistency(
        IReadOnlyDictionary<int, PageLinkNode> nodes,
        IReadOnlyList<int> orderedIds,
        int invalidPageId = -1)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        ArgumentNullException.ThrowIfNull(orderedIds);

        List<ChainAnomaly> anomalies = new();
        for (int i = 0; i < orderedIds.Count; i++)
        {
            int id = orderedIds[i];
            if (!nodes.TryGetValue(id, out PageLinkNode? node))
            {
                continue;
            }

            if (i == 0 && node.PrevPageId != invalidPageId)
            {
                anomalies.Add(new ChainAnomaly(
                    id,
                    node.PrevPageId,
                    ChainAnomalyKind.HeadHasPrevPointer,
                    $"Head page {id} unexpectedly has PrevPageId={node.PrevPageId}."));
                continue;
            }

            if (node.PrevPageId != invalidPageId && !nodes.ContainsKey(node.PrevPageId))
            {
                anomalies.Add(new ChainAnomaly(
                    id,
                    node.PrevPageId,
                    ChainAnomalyKind.BrokenBackwardLink,
                    $"Page {id} links backward to missing page {node.PrevPageId}."));
                continue;
            }

            if (i > 0)
            {
                int expectedPrev = orderedIds[i - 1];
                if (node.PrevPageId != expectedPrev)
                {
                    anomalies.Add(new ChainAnomaly(
                        id,
                        node.PrevPageId,
                        ChainAnomalyKind.PrevNextMismatch,
                        $"Page {id} PrevPageId is {node.PrevPageId}, expected {expectedPrev}."));
                }
            }
        }

        return anomalies.OrderBy(static a => a.PageId).ToList();
    }

    private static bool TryAdvance(
        IReadOnlyDictionary<int, PageLinkNode> nodes,
        int currentId,
        int invalidPageId,
        out int nextId)
    {
        nextId = invalidPageId;
        if (currentId == invalidPageId || !nodes.TryGetValue(currentId, out PageLinkNode? node))
        {
            return false;
        }
        if (node.NextPageId == invalidPageId || !nodes.ContainsKey(node.NextPageId))
        {
            return false;
        }

        nextId = node.NextPageId;
        return true;
    }
}
