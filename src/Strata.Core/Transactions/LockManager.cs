using System;
using System.Collections.Generic;
using Strata.Core.Storage;

namespace Strata.Core.Transactions;

public enum LockMode
{
    Shared = 1,
    Exclusive = 2
}

public readonly record struct LockResourceId(string TableName, long? RowKey = null)
{
    public override string ToString() => RowKey.HasValue ? $"{TableName}#{RowKey.Value}" : TableName;
}

/// <summary>
/// Gerenciador de bloqueios em duas fases (2PL) com bloqueios Shared/Exclusive,
/// promoção de bloqueio e detecção de deadlocks por grafo de espera (Wait-For Graph).
/// </summary>
public sealed class LockManager
{
    private sealed class LockHolderSet
    {
        public Dictionary<long, LockMode> Holders { get; } = new();
        public Dictionary<long, HashSet<long>> WaitEdges { get; } = new();
    }

    private readonly Dictionary<LockResourceId, LockHolderSet> _resources = new();
    private readonly Dictionary<long, HashSet<long>> _waitForGraph = new();

    public bool TryAcquire(long txId, LockResourceId resource, LockMode mode)
    {
        if (!_resources.TryGetValue(resource, out LockHolderSet? state))
        {
            state = new LockHolderSet();
            _resources[resource] = state;
        }

        if (state.Holders.TryGetValue(txId, out LockMode current))
        {
            if (current == mode || current == LockMode.Exclusive)
            {
                return true;
            }
            if (state.Holders.Count == 1)
            {
                state.Holders[txId] = LockMode.Exclusive;
                return true;
            }
            RegisterWaitAndDetectDeadlock(txId, state.Holders.Keys);
            return false;
        }

        bool conflict = mode == LockMode.Exclusive
            ? state.Holders.Count > 0
            : HasExclusiveHolder(state.Holders);

        if (conflict)
        {
            RegisterWaitAndDetectDeadlock(txId, state.Holders.Keys);
            return false;
        }

        state.Holders[txId] = mode;
        _waitForGraph.Remove(txId);
        return true;
    }

    public void ReleaseAll(long txId)
    {
        List<LockResourceId> toRemove = new();
        foreach (KeyValuePair<LockResourceId, LockHolderSet> kv in _resources)
        {
            kv.Value.Holders.Remove(txId);
            if (kv.Value.Holders.Count == 0)
            {
                toRemove.Add(kv.Key);
            }
        }
        foreach (LockResourceId res in toRemove)
        {
            _resources.Remove(res);
        }

        _waitForGraph.Remove(txId);
        foreach (HashSet<long> targets in _waitForGraph.Values)
        {
            targets.Remove(txId);
        }
    }

    public int CountLocksForTransaction(long txId)
    {
        int count = 0;
        foreach (LockHolderSet state in _resources.Values)
        {
            if (state.Holders.ContainsKey(txId))
            {
                count += 1;
            }
        }
        return count;
    }

    public bool HasCycleFrom(long startTx)
    {
        HashSet<long> visited = new();
        HashSet<long> stack = new();
        return DfsCycle(startTx, visited, stack);
    }

    private void RegisterWaitAndDetectDeadlock(long waitingTx, IEnumerable<long> holderTxs)
    {
        if (!_waitForGraph.TryGetValue(waitingTx, out HashSet<long>? edges))
        {
            edges = new HashSet<long>();
            _waitForGraph[waitingTx] = edges;
        }
        foreach (long holder in holderTxs)
        {
            if (holder != waitingTx)
            {
                edges.Add(holder);
            }
        }

        if (HasCycleFrom(waitingTx))
        {
            _waitForGraph.Remove(waitingTx);
            throw new StrataStorageException("ST1401", $"Deadlock detectado envolvendo a transação T{waitingTx}.");
        }
    }

    private bool DfsCycle(long node, HashSet<long> visited, HashSet<long> activeStack)
    {
        if (!activeStack.Add(node))
        {
            return true;
        }
        if (!visited.Add(node))
        {
            activeStack.Remove(node);
            return false;
        }
        if (_waitForGraph.TryGetValue(node, out HashSet<long>? neighbors))
        {
            foreach (long next in neighbors)
            {
                if (DfsCycle(next, visited, activeStack))
                {
                    return true;
                }
            }
        }
        activeStack.Remove(node);
        return false;
    }

    private static bool HasExclusiveHolder(Dictionary<long, LockMode> holders)
    {
        foreach (LockMode mode in holders.Values)
        {
            if (mode == LockMode.Exclusive)
            {
                return true;
            }
        }
        return false;
    }
}
