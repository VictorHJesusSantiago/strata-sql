using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Storage;

namespace Strata.Core.Transactions.Locks;

public enum DeadlockVictimPolicy : byte
{
    MinimumRollbackCost = 0,
    YoungestTransaction = 1,
    OldestTransaction = 2,
    FewestLocksHeld = 3,
    LowestPriorityThenMinimumWork = 4
}

public enum PreemptiveDeadlockScheme : byte
{
    WaitDie = 0,
    WoundWait = 1
}

public enum PreemptiveDecision : byte
{
    Wait = 0,
    DieAbortRequester = 1,
    WoundAbortHolder = 2
}

public sealed record VictimCostWeights(
    double PriorityWeight = 1000.0,
    double WalByteWeight = 0.01,
    double UndoRecordWeight = 10.0,
    double LockCountWeight = 25.0,
    double AgeMsWeight = 0.5,
    double PriorAbortProtectionBonus = 200.0);

public sealed record TransactionCostProfile(
    long TransactionId,
    long StartTimeMs,
    int Priority = 0,
    int LocksHeld = 0,
    long WalBytesWritten = 0,
    long UndoRecordsGenerated = 0,
    bool IsReadOnly = false,
    int PriorVictimCount = 0);

public sealed record WaitEdge(long WaitingTxId, long BlockingTxId, string ResourceKey);

public sealed record DeadlockVictimChoice(
    long VictimTxId,
    double ComputedPreservationScore,
    IReadOnlyList<long> CyclePath,
    IReadOnlyList<WaitEdge> CycleEdges,
    int CyclesBrokenCount,
    string SelectionReason);

public sealed record DeadlockResolutionPlan(
    bool HasDeadlocks,
    IReadOnlyList<DeadlockVictimChoice> Victims,
    IReadOnlyList<long> SurvivingTransactions,
    int RemainingEdgeCount);

/// <summary>
/// Analyzes Wait-For Graphs via Tarjan SCC decomposition and cycle extraction to select
/// minimum-impact deadlock victims, resolve overlapping cycles, and evaluate Wait-Die / Wound-Wait.
/// </summary>
public sealed class DeadlockVictimSelector
{
    private readonly VictimCostWeights _weights;
    private readonly Dictionary<long, TransactionCostProfile> _profiles = new();
    private readonly Dictionary<long, Dictionary<long, string>> _waitEdges = new();

    public DeadlockVictimSelector(VictimCostWeights? weights = null)
    {
        _weights = weights ?? new VictimCostWeights();
        if (_weights.PriorityWeight < 0
            || _weights.WalByteWeight < 0
            || _weights.UndoRecordWeight < 0
            || _weights.LockCountWeight < 0
            || _weights.AgeMsWeight < 0
            || _weights.PriorAbortProtectionBonus < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(weights), "Cost weights cannot be negative.");
        }
    }

    public int RegisteredTransactionCount => _profiles.Count;

    public int EdgeCount
    {
        get
        {
            int count = 0;
            foreach (Dictionary<long, string> edges in _waitEdges.Values)
            {
                count += edges.Count;
            }
            return count;
        }
    }

    public void RegisterTransaction(TransactionCostProfile profile)
    {
        ValidateProfile(profile);
        _profiles[profile.TransactionId] = profile;
    }

    public bool UnregisterTransaction(long txId)
    {
        ValidateTxId(txId);
        bool removed = _profiles.Remove(txId);
        RemoveVertexFromGraph(_waitEdges, txId);
        return removed;
    }

    public void AddWaitEdge(long waitingTxId, long blockingTxId, string resourceKey)
    {
        ValidateTxId(waitingTxId);
        ValidateTxId(blockingTxId);
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceKey);

        if (!_waitEdges.TryGetValue(waitingTxId, out Dictionary<long, string>? targets))
        {
            targets = new Dictionary<long, string>();
            _waitEdges[waitingTxId] = targets;
        }
        targets[blockingTxId] = resourceKey.Trim();
    }

    public bool RemoveWaitEdge(long waitingTxId, long blockingTxId)
    {
        ValidateTxId(waitingTxId);
        ValidateTxId(blockingTxId);
        if (!_waitEdges.TryGetValue(waitingTxId, out Dictionary<long, string>? targets))
        {
            return false;
        }
        bool removed = targets.Remove(blockingTxId);
        if (targets.Count == 0)
        {
            _waitEdges.Remove(waitingTxId);
        }
        return removed;
    }

    public PreemptiveDecision EvaluatePreemptive(
        TransactionCostProfile requester,
        TransactionCostProfile holder,
        PreemptiveDeadlockScheme scheme)
    {
        ValidateProfile(requester);
        ValidateProfile(holder);
        if (requester.TransactionId == holder.TransactionId)
        {
            throw new StrataStorageException("ST8131", "Requester and holder cannot be the same transaction.");
        }

        bool requesterIsOlder = requester.StartTimeMs < holder.StartTimeMs
            || (requester.StartTimeMs == holder.StartTimeMs && requester.TransactionId < holder.TransactionId);

        return scheme switch
        {
            PreemptiveDeadlockScheme.WaitDie => requesterIsOlder
                ? PreemptiveDecision.Wait
                : PreemptiveDecision.DieAbortRequester,
            PreemptiveDeadlockScheme.WoundWait => requesterIsOlder
                ? PreemptiveDecision.WoundAbortHolder
                : PreemptiveDecision.Wait,
            _ => throw new ArgumentOutOfRangeException(nameof(scheme), $"Unknown preemptive scheme: {scheme}.")
        };
    }

    public IReadOnlyList<long>? FindCycleFrom(long startTxId)
    {
        ValidateTxId(startTxId);
        Dictionary<long, int> state = new();
        List<long> stack = new();
        return DfsFindCycle(startTxId, _waitEdges, state, stack);
    }

    public DeadlockResolutionPlan PlanResolution(
        DeadlockVictimPolicy policy,
        long currentTimeMs,
        bool preferCycleBreaker = true)
    {
        if (currentTimeMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTimeMs), "Current time cannot be negative.");
        }
        if (!Enum.IsDefined(policy))
        {
            throw new ArgumentOutOfRangeException(nameof(policy), $"Unsupported victim policy: {policy}.");
        }

        Dictionary<long, Dictionary<long, string>> workingGraph = CloneGraph(_waitEdges);
        List<DeadlockVictimChoice> victims = new();
        HashSet<long> abortedSet = new();

        while (true)
        {
            List<List<long>> activeCycles = ExtractDistinctMinimalCycles(workingGraph);
            if (activeCycles.Count == 0)
            {
                break;
            }

            Dictionary<long, int> participationCount = new();
            foreach (List<long> cycle in activeCycles)
            {
                for (int i = 0; i < cycle.Count - 1; i++)
                {
                    participationCount.TryGetValue(cycle[i], out int prev);
                    participationCount[cycle[i]] = prev + 1;
                }
            }

            DeadlockVictimChoice chosen = SelectBestVictim(
                activeCycles,
                participationCount,
                workingGraph,
                policy,
                currentTimeMs,
                preferCycleBreaker);

            victims.Add(chosen);
            abortedSet.Add(chosen.VictimTxId);
            RemoveVertexFromGraph(workingGraph, chosen.VictimTxId);
        }

        List<long> survivors = CollectAllVertices(_waitEdges, _profiles)
            .Where(tx => !abortedSet.Contains(tx))
            .OrderBy(static tx => tx)
            .ToList();

        int remainingEdges = 0;
        foreach (Dictionary<long, string> edges in workingGraph.Values)
        {
            remainingEdges += edges.Count;
        }

        return new DeadlockResolutionPlan(victims.Count > 0, victims, survivors, remainingEdges);
    }

    public DeadlockResolutionPlan ResolveAndPrune(
        DeadlockVictimPolicy policy,
        long currentTimeMs,
        bool preferCycleBreaker = true)
    {
        DeadlockResolutionPlan plan = PlanResolution(policy, currentTimeMs, preferCycleBreaker);
        foreach (DeadlockVictimChoice victim in plan.Victims)
        {
            RemoveVertexFromGraph(_waitEdges, victim.VictimTxId);
        }
        return plan;
    }

    public double ComputePreservationScore(TransactionCostProfile profile, DeadlockVictimPolicy policy, long currentTimeMs)
    {
        ValidateProfile(profile);
        long ageMs = Math.Max(0, currentTimeMs - profile.StartTimeMs);

        return policy switch
        {
            DeadlockVictimPolicy.MinimumRollbackCost =>
                (profile.Priority * _weights.PriorityWeight)
                + (profile.WalBytesWritten * _weights.WalByteWeight)
                + (profile.UndoRecordsGenerated * _weights.UndoRecordWeight)
                + (profile.LocksHeld * _weights.LockCountWeight)
                + (ageMs * _weights.AgeMsWeight)
                + (profile.PriorVictimCount * _weights.PriorAbortProtectionBonus)
                + (profile.IsReadOnly ? 0.0 : 50.0),
            DeadlockVictimPolicy.YoungestTransaction => -profile.StartTimeMs,
            DeadlockVictimPolicy.OldestTransaction => profile.StartTimeMs,
            DeadlockVictimPolicy.FewestLocksHeld =>
                (profile.LocksHeld * 1_000_000.0) + profile.WalBytesWritten,
            DeadlockVictimPolicy.LowestPriorityThenMinimumWork =>
                (profile.Priority * 1_000_000_000.0)
                + (profile.UndoRecordsGenerated * 1000.0)
                + profile.WalBytesWritten,
            _ => throw new ArgumentOutOfRangeException(nameof(policy), $"Unsupported victim policy: {policy}.")
        };
    }

    private DeadlockVictimChoice SelectBestVictim(
        List<List<long>> activeCycles,
        Dictionary<long, int> participationCount,
        Dictionary<long, Dictionary<long, string>> graph,
        DeadlockVictimPolicy policy,
        long currentTimeMs,
        bool preferCycleBreaker)
    {
        List<long> candidates = participationCount.Keys.OrderBy(static id => id).ToList();
        long bestTx = candidates[0];
        double bestEffectiveScore = double.MaxValue;
        double bestRawScore = 0.0;
        int bestBrokenCount = 1;

        foreach (long txId in candidates)
        {
            TransactionCostProfile profile = GetProfileOrDefault(txId, currentTimeMs);
            double rawScore = ComputePreservationScore(profile, policy, currentTimeMs);
            int brokenCount = participationCount[txId];
            double effectiveScore = preferCycleBreaker && brokenCount > 1
                ? rawScore / brokenCount
                : rawScore;

            if (effectiveScore < bestEffectiveScore
                || (Math.Abs(effectiveScore - bestEffectiveScore) < 1e-9 && txId > bestTx))
            {
                bestTx = txId;
                bestEffectiveScore = effectiveScore;
                bestRawScore = rawScore;
                bestBrokenCount = brokenCount;
            }
        }

        List<long> primaryCycle = activeCycles.First(c => c.Contains(bestTx));
        List<WaitEdge> cycleEdges = new(primaryCycle.Count - 1);
        for (int i = 0; i < primaryCycle.Count - 1; i++)
        {
            long from = primaryCycle[i];
            long to = primaryCycle[i + 1];
            string res = graph[from][to];
            cycleEdges.Add(new WaitEdge(from, to, res));
        }

        string reason = $"Policy={policy}; RawScore={bestRawScore:F2}; CyclesBroken={bestBrokenCount}";
        return new DeadlockVictimChoice(bestTx, bestRawScore, primaryCycle, cycleEdges, bestBrokenCount, reason);
    }

    private TransactionCostProfile GetProfileOrDefault(long txId, long currentTimeMs)
    {
        if (_profiles.TryGetValue(txId, out TransactionCostProfile? profile))
        {
            return profile;
        }
        return new TransactionCostProfile(txId, currentTimeMs);
    }

    private static List<List<long>> ExtractDistinctMinimalCycles(Dictionary<long, Dictionary<long, string>> graph)
    {
        List<List<long>> sccs = ComputeTarjanSccs(graph);
        List<List<long>> cycles = new();
        HashSet<string> seenCanonical = new(StringComparer.Ordinal);

        foreach (List<long> scc in sccs)
        {
            bool isCyclic = scc.Count > 1
                || (scc.Count == 1 && graph.TryGetValue(scc[0], out Dictionary<long, string>? outEdges) && outEdges.ContainsKey(scc[0]));
            if (!isCyclic)
            {
                continue;
            }

            HashSet<long> sccNodes = new(scc);
            foreach (List<long> cycle in FindShortestCyclesInScc(scc, sccNodes, graph))
            {
                string key = CanonicalCycleKey(cycle);
                if (seenCanonical.Add(key))
                {
                    cycles.Add(cycle);
                }
            }
        }

        return cycles;
    }

    private static List<List<long>> ComputeTarjanSccs(Dictionary<long, Dictionary<long, string>> graph)
    {
        int index = 0;
        Dictionary<long, int> indices = new();
        Dictionary<long, int> lowLink = new();
        HashSet<long> onStack = new();
        Stack<long> stack = new();
        List<List<long>> result = new();

        foreach (long vertex in graph.Keys.OrderBy(static v => v))
        {
            if (!indices.ContainsKey(vertex))
            {
                StrongConnect(vertex);
            }
        }

        return result;

        void StrongConnect(long v)
        {
            indices[v] = index;
            lowLink[v] = index;
            index += 1;
            stack.Push(v);
            onStack.Add(v);

            if (graph.TryGetValue(v, out Dictionary<long, string>? neighbors))
            {
                foreach (long w in neighbors.Keys.OrderBy(static k => k))
                {
                    if (!indices.ContainsKey(w))
                    {
                        StrongConnect(w);
                        lowLink[v] = Math.Min(lowLink[v], lowLink[w]);
                    }
                    else if (onStack.Contains(w))
                    {
                        lowLink[v] = Math.Min(lowLink[v], indices[w]);
                    }
                }
            }

            if (lowLink[v] == indices[v])
            {
                List<long> component = new();
                while (true)
                {
                    long w = stack.Pop();
                    onStack.Remove(w);
                    component.Add(w);
                    if (w == v)
                    {
                        break;
                    }
                }
                result.Add(component);
            }
        }
    }

    private static List<long>? FindShortestCycleInScc(
        List<long> scc,
        HashSet<long> sccNodes,
        Dictionary<long, Dictionary<long, string>> graph)
    {
        List<long>? best = null;
        foreach (long start in scc.OrderBy(static v => v))
        {
            Queue<long> queue = new();
            Dictionary<long, long> parent = new();
            HashSet<long> visited = new();

            if (!graph.TryGetValue(start, out Dictionary<long, string>? startNeighbors))
            {
                continue;
            }

            foreach (long firstStep in startNeighbors.Keys.OrderBy(static k => k))
            {
                if (firstStep == start)
                {
                    return new List<long> { start, start };
                }
                if (sccNodes.Contains(firstStep) && visited.Add(firstStep))
                {
                    parent[firstStep] = start;
                    queue.Enqueue(firstStep);
                }
            }

            while (queue.Count > 0)
            {
                long current = queue.Dequeue();
                if (!graph.TryGetValue(current, out Dictionary<long, string>? nextMap))
                {
                    continue;
                }
                foreach (long next in nextMap.Keys.OrderBy(static k => k))
                {
                    if (next == start)
                    {
                        List<long> candidate = ReconstructCycle(start, current, parent);
                        if (best is null || candidate.Count < best.Count)
                        {
                            best = candidate;
                        }
                        queue.Clear();
                        break;
                    }
                    if (sccNodes.Contains(next) && visited.Add(next))
                    {
                        parent[next] = current;
                        queue.Enqueue(next);
                    }
                }
            }
        }
        return best;
    }

    private static List<List<long>> FindShortestCyclesInScc(
        List<long> scc,
        HashSet<long> sccNodes,
        Dictionary<long, Dictionary<long, string>> graph)
    {
        List<List<long>> found = new();
        foreach (long start in scc)
        {
            if (!graph.TryGetValue(start, out Dictionary<long, string>? startEdges))
            {
                continue;
            }
            if (startEdges.ContainsKey(start))
            {
                found.Add(new List<long> { start, start });
                continue;
            }

            Queue<long> queue = new();
            Dictionary<long, long> parent = new();
            HashSet<long> visited = new();
            foreach (long firstStep in startEdges.Keys.OrderBy(static k => k))
            {
                if (sccNodes.Contains(firstStep) && visited.Add(firstStep))
                {
                    parent[firstStep] = start;
                    queue.Enqueue(firstStep);
                }
            }

            while (queue.Count > 0)
            {
                long current = queue.Dequeue();
                if (!graph.TryGetValue(current, out Dictionary<long, string>? nextMap))
                {
                    continue;
                }
                foreach (long next in nextMap.Keys.OrderBy(static k => k))
                {
                    if (next == start)
                    {
                        found.Add(ReconstructCycle(start, current, parent));
                        queue.Clear();
                        break;
                    }
                    if (sccNodes.Contains(next) && visited.Add(next))
                    {
                        parent[next] = current;
                        queue.Enqueue(next);
                    }
                }
            }
        }
        return found;
    }

    private static List<long> ReconstructCycle(long start, long tail, Dictionary<long, long> parent)
    {
        List<long> reversed = new() { start, tail };
        long cur = tail;
        while (parent.TryGetValue(cur, out long prev) && prev != start)
        {
            reversed.Add(prev);
            cur = prev;
        }
        reversed.Add(start);
        reversed.Reverse();
        return reversed;
    }

    private static List<long>? DfsFindCycle(
        long node,
        Dictionary<long, Dictionary<long, string>> graph,
        Dictionary<long, int> state,
        List<long> stack)
    {
        state[node] = 1;
        stack.Add(node);

        if (graph.TryGetValue(node, out Dictionary<long, string>? neighbors))
        {
            foreach (long next in neighbors.Keys.OrderBy(static k => k))
            {
                if (!state.TryGetValue(next, out int nextState))
                {
                    List<long>? found = DfsFindCycle(next, graph, state, stack);
                    if (found is not null)
                    {
                        return found;
                    }
                }
                else if (nextState == 1)
                {
                    int cycleStart = stack.IndexOf(next);
                    List<long> cycle = stack.GetRange(cycleStart, stack.Count - cycleStart);
                    cycle.Add(next);
                    return cycle;
                }
            }
        }

        stack.RemoveAt(stack.Count - 1);
        state[node] = 2;
        return null;
    }

    private static string CanonicalCycleKey(List<long> cycle)
    {
        int len = cycle.Count - 1;
        int minIdx = 0;
        for (int i = 1; i < len; i++)
        {
            if (cycle[i] < cycle[minIdx])
            {
                minIdx = i;
            }
        }
        List<long> rotated = new(len);
        for (int offset = 0; offset < len; offset++)
        {
            rotated.Add(cycle[(minIdx + offset) % len]);
        }
        return string.Join("->", rotated);
    }

    private static Dictionary<long, Dictionary<long, string>> CloneGraph(Dictionary<long, Dictionary<long, string>> source)
    {
        Dictionary<long, Dictionary<long, string>> copy = new(source.Count);
        foreach (KeyValuePair<long, Dictionary<long, string>> kv in source)
        {
            copy[kv.Key] = new Dictionary<long, string>(kv.Value);
        }
        return copy;
    }

    private static void RemoveVertexFromGraph(Dictionary<long, Dictionary<long, string>> graph, long txId)
    {
        graph.Remove(txId);
        List<long> emptyHolders = new();
        foreach (KeyValuePair<long, Dictionary<long, string>> kv in graph)
        {
            kv.Value.Remove(txId);
            if (kv.Value.Count == 0)
            {
                emptyHolders.Add(kv.Key);
            }
        }
        foreach (long empty in emptyHolders)
        {
            graph.Remove(empty);
        }
    }

    private static HashSet<long> CollectAllVertices(
        Dictionary<long, Dictionary<long, string>> graph,
        Dictionary<long, TransactionCostProfile> profiles)
    {
        HashSet<long> set = new(profiles.Keys);
        foreach (KeyValuePair<long, Dictionary<long, string>> kv in graph)
        {
            set.Add(kv.Key);
            foreach (long target in kv.Value.Keys)
            {
                set.Add(target);
            }
        }
        return set;
    }

    private static void ValidateProfile(TransactionCostProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ValidateTxId(profile.TransactionId);
        if (profile.StartTimeMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(profile), "StartTimeMs cannot be negative.");
        }
        if (profile.LocksHeld < 0 || profile.WalBytesWritten < 0 || profile.UndoRecordsGenerated < 0 || profile.PriorVictimCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(profile), "Transaction work counters cannot be negative.");
        }
    }

    private static void ValidateTxId(long txId)
    {
        if (txId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(txId), "Transaction id must be positive.");
        }
    }
}
