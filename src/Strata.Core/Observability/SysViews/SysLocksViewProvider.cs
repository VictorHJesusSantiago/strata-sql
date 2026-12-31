using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Observability.SysViews;

public enum SysLockMode
{
    IntentShared = 0,
    IntentExclusive = 1,
    Shared = 2,
    Update = 3,
    SharedIntentExclusive = 4,
    Exclusive = 5
}

public enum SysLockStatus
{
    Granted = 0,
    Waiting = 1,
    Converting = 2
}

public enum SysLockResourceType
{
    Database = 0,
    Table = 1,
    Page = 2,
    Row = 3,
    KeyRange = 4,
    Advisory = 5
}

public sealed record SysLockEntry(
    string LockId,
    long TransactionId,
    SysLockResourceType ResourceType,
    string ResourceKey,
    SysLockMode Mode,
    SysLockStatus Status,
    DateTimeOffset RequestedAtUtc,
    DateTimeOffset? GrantedAtUtc = null,
    string? SessionId = null);

public sealed record SysLockFilter(
    long? TransactionId = null,
    SysLockResourceType? ResourceType = null,
    string? ResourceKeyContains = null,
    SysLockMode? Mode = null,
    SysLockStatus? Status = null,
    TimeSpan? MinWaitDuration = null);

public sealed record SysLockWaitEdge(
    long WaitingTransactionId,
    long BlockingTransactionId,
    string ResourceKey,
    SysLockMode WaitingMode,
    SysLockMode BlockingMode);

public sealed record SysLockSummary(
    int TotalLocks,
    int GrantedCount,
    int WaitingCount,
    int ConvertingCount,
    double MaxWaitMilliseconds,
    double AverageWaitMilliseconds,
    string? MostContendedResourceKey,
    int MostContendedLockCount,
    int DeadlockCycleCount);

public sealed class SysLocksViewProvider
{
    private static readonly bool[,] CompatibilityMatrix =
    {
        // Request: IS,    IX,    S,     U,     SIX,   X
        /* IS  */ { true,  true,  true,  true,  true,  false },
        /* IX  */ { true,  true,  false, false, false, false },
        /* S   */ { true,  false, true,  true,  false, false },
        /* U   */ { true,  false, true,  false, false, false },
        /* SIX */ { true,  false, false, false, false, false },
        /* X   */ { false, false, false, false, false, false }
    };

    private readonly Dictionary<string, SysLockEntry> _locks = new(StringComparer.OrdinalIgnoreCase);

    public int Count => _locks.Count;

    public static bool AreModesCompatible(SysLockMode held, SysLockMode requested)
    {
        return CompatibilityMatrix[(int)held, (int)requested];
    }

    public void Upsert(SysLockEntry entry)
    {
        ValidateEntry(entry);
        _locks[entry.LockId.Trim()] = entry;
    }

    public SysLockEntry PromoteToGranted(string lockId, DateTimeOffset grantedAtUtc)
    {
        if (string.IsNullOrWhiteSpace(lockId))
        {
            throw new ArgumentException("Lock ID cannot be null or whitespace.", nameof(lockId));
        }

        string key = lockId.Trim();
        if (!_locks.TryGetValue(key, out SysLockEntry? existing))
        {
            throw new KeyNotFoundException($"Lock '{key}' was not found in sys.locks.");
        }

        if (grantedAtUtc < existing.RequestedAtUtc)
        {
            throw new ArgumentOutOfRangeException(nameof(grantedAtUtc), "Granted timestamp cannot precede request timestamp.");
        }

        SysLockEntry updated = existing with
        {
            Status = SysLockStatus.Granted,
            GrantedAtUtc = grantedAtUtc
        };

        _locks[key] = updated;
        return updated;
    }

    public bool Release(string lockId)
    {
        if (string.IsNullOrWhiteSpace(lockId))
        {
            throw new ArgumentException("Lock ID cannot be null or whitespace.", nameof(lockId));
        }

        return _locks.Remove(lockId.Trim());
    }

    public int ReleaseTransaction(long transactionId)
    {
        if (transactionId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(transactionId), "Transaction ID must be positive.");
        }

        List<string> keys = _locks.Values
            .Where(l => l.TransactionId == transactionId)
            .Select(l => l.LockId)
            .ToList();

        foreach (string key in keys)
        {
            _locks.Remove(key);
        }

        return keys.Count;
    }

    public IReadOnlyList<SysLockEntry> Query(SysLockFilter? filter = null, DateTimeOffset? asOfUtc = null)
    {
        DateTimeOffset referenceTime = asOfUtc ?? DateTimeOffset.UtcNow;
        IEnumerable<SysLockEntry> result = _locks.Values;

        if (filter is not null)
        {
            if (filter.TransactionId.HasValue)
            {
                result = result.Where(l => l.TransactionId == filter.TransactionId.Value);
            }

            if (filter.ResourceType.HasValue)
            {
                result = result.Where(l => l.ResourceType == filter.ResourceType.Value);
            }

            if (!string.IsNullOrWhiteSpace(filter.ResourceKeyContains))
            {
                string pattern = filter.ResourceKeyContains.Trim();
                result = result.Where(l => l.ResourceKey.Contains(pattern, StringComparison.OrdinalIgnoreCase));
            }

            if (filter.Mode.HasValue)
            {
                result = result.Where(l => l.Mode == filter.Mode.Value);
            }

            if (filter.Status.HasValue)
            {
                result = result.Where(l => l.Status == filter.Status.Value);
            }

            if (filter.MinWaitDuration.HasValue)
            {
                result = result.Where(l => ComputeWaitDuration(l, referenceTime) >= filter.MinWaitDuration.Value);
            }
        }

        return result
            .OrderBy(l => l.ResourceKey, StringComparer.OrdinalIgnoreCase)
            .ThenBy(l => l.TransactionId)
            .ThenBy(l => l.RequestedAtUtc)
            .ToArray();
    }

    public IReadOnlyList<SysLockWaitEdge> BuildWaitForEdges()
    {
        List<SysLockWaitEdge> edges = new();
        HashSet<(long, long, string)> seen = new();

        foreach (IGrouping<string, SysLockEntry> group in _locks.Values.GroupBy(l => l.ResourceKey, StringComparer.OrdinalIgnoreCase))
        {
            List<SysLockEntry> holders = group.Where(l => l.Status == SysLockStatus.Granted).ToList();
            List<SysLockEntry> waiters = group.Where(l => l.Status != SysLockStatus.Granted).ToList();

            foreach (SysLockEntry waiter in waiters)
            {
                foreach (SysLockEntry holder in holders)
                {
                    if (holder.TransactionId == waiter.TransactionId)
                    {
                        continue;
                    }

                    if (!AreModesCompatible(holder.Mode, waiter.Mode))
                    {
                        var dedupeKey = (waiter.TransactionId, holder.TransactionId, group.Key.ToUpperInvariant());
                        if (seen.Add(dedupeKey))
                        {
                            edges.Add(new SysLockWaitEdge(
                                waiter.TransactionId,
                                holder.TransactionId,
                                group.Key,
                                waiter.Mode,
                                holder.Mode));
                        }
                    }
                }
            }
        }

        return edges
            .OrderBy(e => e.WaitingTransactionId)
            .ThenBy(e => e.BlockingTransactionId)
            .ToArray();
    }

    public IReadOnlyList<IReadOnlyList<long>> DetectDeadlockCycles()
    {
        IReadOnlyList<SysLockWaitEdge> edges = BuildWaitForEdges();
        Dictionary<long, List<long>> adjacency = new();

        foreach (SysLockWaitEdge edge in edges)
        {
            if (!adjacency.TryGetValue(edge.WaitingTransactionId, out List<long>? neighbors))
            {
                neighbors = new List<long>();
                adjacency[edge.WaitingTransactionId] = neighbors;
            }

            if (!neighbors.Contains(edge.BlockingTransactionId))
            {
                neighbors.Add(edge.BlockingTransactionId);
            }
        }

        HashSet<string> uniqueCycles = new(StringComparer.Ordinal);
        List<IReadOnlyList<long>> cycles = new();
        HashSet<long> activeStack = new();
        List<long> path = new();

        foreach (long startNode in adjacency.Keys.OrderBy(k => k))
        {
            DepthFirstSearch(startNode, adjacency, activeStack, path, uniqueCycles, cycles);
        }

        return cycles;
    }

    public SysLockSummary BuildSummary(DateTimeOffset? asOfUtc = null)
    {
        DateTimeOffset referenceTime = asOfUtc ?? DateTimeOffset.UtcNow;
        List<SysLockEntry> all = _locks.Values.ToList();

        if (all.Count == 0)
        {
            return new SysLockSummary(0, 0, 0, 0, 0.0, 0.0, null, 0, 0);
        }

        int granted = 0;
        int waiting = 0;
        int converting = 0;
        double maxWaitMs = 0.0;
        double totalWaitMs = 0.0;
        int waitingForAverage = 0;

        foreach (SysLockEntry lockEntry in all)
        {
            switch (lockEntry.Status)
            {
                case SysLockStatus.Granted:
                    granted++;
                    break;
                case SysLockStatus.Waiting:
                    waiting++;
                    break;
                case SysLockStatus.Converting:
                    converting++;
                    break;
            }

            double waitMs = ComputeWaitDuration(lockEntry, referenceTime).TotalMilliseconds;
            if (lockEntry.Status != SysLockStatus.Granted)
            {
                waitingForAverage++;
                totalWaitMs += waitMs;
                if (waitMs > maxWaitMs)
                {
                    maxWaitMs = waitMs;
                }
            }
        }

        IGrouping<string, SysLockEntry>? topResource = all
            .GroupBy(l => l.ResourceKey, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();

        int deadlocks = DetectDeadlockCycles().Count;
        double averageWait = waitingForAverage == 0 ? 0.0 : totalWaitMs / waitingForAverage;

        return new SysLockSummary(
            all.Count,
            granted,
            waiting,
            converting,
            maxWaitMs,
            averageWait,
            topResource?.Key,
            topResource?.Count() ?? 0,
            deadlocks);
    }

    public IReadOnlyList<IReadOnlyDictionary<string, object?>> ExportRows(
        SysLockFilter? filter = null,
        DateTimeOffset? asOfUtc = null)
    {
        DateTimeOffset referenceTime = asOfUtc ?? DateTimeOffset.UtcNow;
        IReadOnlyList<SysLockEntry> entries = Query(filter, referenceTime);
        List<IReadOnlyDictionary<string, object?>> rows = new(entries.Count);

        foreach (SysLockEntry entry in entries)
        {
            rows.Add(new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["lock_id"] = entry.LockId,
                ["transaction_id"] = entry.TransactionId,
                ["resource_type"] = entry.ResourceType.ToString(),
                ["resource_key"] = entry.ResourceKey,
                ["lock_mode"] = entry.Mode.ToString(),
                ["status"] = entry.Status.ToString(),
                ["requested_at_utc"] = entry.RequestedAtUtc,
                ["granted_at_utc"] = entry.GrantedAtUtc,
                ["wait_ms"] = Math.Round(ComputeWaitDuration(entry, referenceTime).TotalMilliseconds, 2),
                ["session_id"] = entry.SessionId
            });
        }

        return rows;
    }

    private static void DepthFirstSearch(
        long node,
        Dictionary<long, List<long>> adjacency,
        HashSet<long> activeStack,
        List<long> path,
        HashSet<string> uniqueCycles,
        List<IReadOnlyList<long>> cycles)
    {
        activeStack.Add(node);
        path.Add(node);

        if (adjacency.TryGetValue(node, out List<long>? neighbors))
        {
            foreach (long next in neighbors)
            {
                if (activeStack.Contains(next))
                {
                    int cycleStart = path.IndexOf(next);
                    if (cycleStart >= 0)
                    {
                        List<long> cycle = path.GetRange(cycleStart, path.Count - cycleStart);
                        string canonical = CanonicalizeCycle(cycle);
                        if (uniqueCycles.Add(canonical))
                        {
                            cycles.Add(cycle);
                        }
                    }
                }
                else
                {
                    DepthFirstSearch(next, adjacency, activeStack, path, uniqueCycles, cycles);
                }
            }
        }

        path.RemoveAt(path.Count - 1);
        activeStack.Remove(node);
    }

    private static string CanonicalizeCycle(List<long> cycle)
    {
        int minIndex = 0;
        for (int i = 1; i < cycle.Count; i++)
        {
            if (cycle[i] < cycle[minIndex])
            {
                minIndex = i;
            }
        }

        long[] rotated = new long[cycle.Count];
        for (int i = 0; i < cycle.Count; i++)
        {
            rotated[i] = cycle[(minIndex + i) % cycle.Count];
        }

        return string.Join("->", rotated);
    }

    private static TimeSpan ComputeWaitDuration(SysLockEntry entry, DateTimeOffset referenceTime)
    {
        DateTimeOffset endTime = entry.GrantedAtUtc ?? referenceTime;
        TimeSpan delta = endTime - entry.RequestedAtUtc;
        return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
    }

    private static void ValidateEntry(SysLockEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        if (string.IsNullOrWhiteSpace(entry.LockId))
        {
            throw new ArgumentException("Lock ID cannot be null or whitespace.", nameof(entry));
        }

        if (entry.TransactionId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(entry), "Transaction ID must be positive.");
        }

        if (string.IsNullOrWhiteSpace(entry.ResourceKey))
        {
            throw new ArgumentException("Resource key cannot be null or whitespace.", nameof(entry));
        }

        if (entry.GrantedAtUtc.HasValue && entry.GrantedAtUtc.Value < entry.RequestedAtUtc)
        {
            throw new ArgumentOutOfRangeException(nameof(entry), "GrantedAtUtc cannot be earlier than RequestedAtUtc.");
        }
    }
}
