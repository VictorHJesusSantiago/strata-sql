using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Runtime.PlanCache;

public sealed class PlanCacheEntry<TPlan>
{
    public PlanCacheEntry(
        string key,
        TPlan plan,
        long estimatedBytes,
        long version,
        IReadOnlyList<string> dependencies,
        DateTimeOffset createdAtUtc)
    {
        Key = key;
        Plan = plan;
        EstimatedBytes = estimatedBytes;
        Version = version;
        Dependencies = dependencies;
        CreatedAtUtc = createdAtUtc;
        LastAccessedAtUtc = createdAtUtc;
        HitCount = 0;
    }

    public string Key { get; }
    public TPlan Plan { get; }
    public long EstimatedBytes { get; }
    public long Version { get; }
    public IReadOnlyList<string> Dependencies { get; }
    public DateTimeOffset CreatedAtUtc { get; }
    public DateTimeOffset LastAccessedAtUtc { get; internal set; }
    public long HitCount { get; internal set; }
}

public sealed record PlanCacheStats(
    int Capacity,
    int Count,
    long MaxMemoryBytes,
    long CurrentMemoryBytes,
    long Hits,
    long Misses,
    long Evictions,
    long Invalidations,
    double HitRatio);

public sealed class LruPlanCacheStore<TPlan>
{
    private sealed class CacheNode
    {
        public CacheNode(PlanCacheEntry<TPlan> entry, LinkedListNode<string> lruNode)
        {
            Entry = entry;
            LruNode = lruNode;
        }

        public PlanCacheEntry<TPlan> Entry { get; set; }
        public LinkedListNode<string> LruNode { get; }
    }

    private readonly object _sync = new object();
    private readonly Dictionary<string, CacheNode> _entries = new Dictionary<string, CacheNode>(StringComparer.Ordinal);
    private readonly LinkedList<string> _lruOrder = new LinkedList<string>();
    private readonly int _maxEntries;
    private readonly long _maxMemoryBytes;

    private long _currentMemoryBytes;
    private long _hits;
    private long _misses;
    private long _evictions;
    private long _invalidations;

    public LruPlanCacheStore(int maxEntries, long maxMemoryBytes = long.MaxValue)
    {
        if (maxEntries <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEntries), "Max entries must be positive.");
        }

        if (maxMemoryBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxMemoryBytes), "Max memory bytes must be positive.");
        }

        _maxEntries = maxEntries;
        _maxMemoryBytes = maxMemoryBytes;
    }

    public int Capacity => _maxEntries;
    public long MaxMemoryBytes => _maxMemoryBytes;

    public int Count
    {
        get
        {
            lock (_sync)
            {
                return _entries.Count;
            }
        }
    }

    public bool TryGet(string key, out TPlan? plan)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            plan = default;
            return false;
        }

        lock (_sync)
        {
            if (!_entries.TryGetValue(key, out CacheNode? node))
            {
                _misses++;
                plan = default;
                return false;
            }

            PromoteNode(node);
            node.Entry.HitCount++;
            node.Entry.LastAccessedAtUtc = DateTimeOffset.UtcNow;
            _hits++;
            plan = node.Entry.Plan;
            return true;
        }
    }

    public bool TryGetEntry(string key, out PlanCacheEntry<TPlan>? entry)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            entry = null;
            return false;
        }

        lock (_sync)
        {
            if (!_entries.TryGetValue(key, out CacheNode? node))
            {
                entry = null;
                return false;
            }

            entry = node.Entry;
            return true;
        }
    }

    public bool TryPut(
        string key,
        TPlan plan,
        long estimatedBytes = 0,
        IEnumerable<string>? dependencies = null,
        long version = 1)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("Cache key must not be null or whitespace.", nameof(key));
        }

        if (estimatedBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(estimatedBytes), "Estimated bytes cannot be negative.");
        }

        if (estimatedBytes > _maxMemoryBytes)
        {
            return false;
        }

        string[] deps = dependencies is null
            ? Array.Empty<string>()
            : dependencies.Where(static d => !string.IsNullOrWhiteSpace(d)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        DateTimeOffset now = DateTimeOffset.UtcNow;
        PlanCacheEntry<TPlan> entry = new PlanCacheEntry<TPlan>(key, plan, estimatedBytes, version, deps, now);

        lock (_sync)
        {
            if (_entries.TryGetValue(key, out CacheNode? existing))
            {
                _currentMemoryBytes -= existing.Entry.EstimatedBytes;
                existing.Entry = entry;
                _currentMemoryBytes += entry.EstimatedBytes;
                PromoteNode(existing);
                EvictIfNeeded(protectedKey: key);
                return true;
            }

            EvictForNewEntry(entry.EstimatedBytes);
            LinkedListNode<string> lruNode = _lruOrder.AddFirst(key);
            _entries[key] = new CacheNode(entry, lruNode);
            _currentMemoryBytes += entry.EstimatedBytes;
            return true;
        }
    }

    public void Put(
        string key,
        TPlan plan,
        long estimatedBytes = 0,
        IEnumerable<string>? dependencies = null,
        long version = 1)
    {
        if (!TryPut(key, plan, estimatedBytes, dependencies, version))
        {
            throw new ArgumentException(
                $"Plan size ({estimatedBytes} bytes) exceeds cache memory budget ({_maxMemoryBytes} bytes).",
                nameof(estimatedBytes));
        }
    }

    public bool Remove(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        lock (_sync)
        {
            if (!_entries.TryGetValue(key, out CacheNode? node))
            {
                return false;
            }

            RemoveNodeLocked(node, isInvalidation: true);
            return true;
        }
    }

    public int RemoveByPredicate(Func<PlanCacheEntry<TPlan>, bool> predicate)
    {
        if (predicate is null)
        {
            throw new ArgumentNullException(nameof(predicate));
        }

        lock (_sync)
        {
            List<CacheNode> toRemove = new List<CacheNode>();
            foreach (CacheNode node in _entries.Values)
            {
                if (predicate(node.Entry))
                {
                    toRemove.Add(node);
                }
            }

            for (int i = 0; i < toRemove.Count; i++)
            {
                RemoveNodeLocked(toRemove[i], isInvalidation: true);
            }

            return toRemove.Count;
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _entries.Clear();
            _lruOrder.Clear();
            _currentMemoryBytes = 0;
        }
    }

    public IReadOnlyList<string> GetKeysMruFirst()
    {
        lock (_sync)
        {
            return _lruOrder.ToList();
        }
    }

    public PlanCacheStats GetStats()
    {
        lock (_sync)
        {
            long totalLookups = _hits + _misses;
            double ratio = totalLookups == 0 ? 0.0 : (double)_hits / totalLookups;
            return new PlanCacheStats(
                _maxEntries,
                _entries.Count,
                _maxMemoryBytes,
                _currentMemoryBytes,
                _hits,
                _misses,
                _evictions,
                _invalidations,
                ratio);
        }
    }

    private void PromoteNode(CacheNode node)
    {
        if (_lruOrder.First == node.LruNode)
        {
            return;
        }

        _lruOrder.Remove(node.LruNode);
        _lruOrder.AddFirst(node.LruNode);
    }

    private void EvictForNewEntry(long incomingBytes)
    {
        while (_lruOrder.Last is not null &&
               (_entries.Count >= _maxEntries || _currentMemoryBytes + incomingBytes > _maxMemoryBytes))
        {
            string victimKey = _lruOrder.Last.Value;
            CacheNode victim = _entries[victimKey];
            RemoveNodeLocked(victim, isInvalidation: false);
        }
    }

    private void EvictIfNeeded(string protectedKey)
    {
        LinkedListNode<string>? cursor = _lruOrder.Last;
        while (cursor is not null && (_entries.Count > _maxEntries || _currentMemoryBytes > _maxMemoryBytes))
        {
            LinkedListNode<string>? prev = cursor.Previous;
            if (!string.Equals(cursor.Value, protectedKey, StringComparison.Ordinal))
            {
                CacheNode victim = _entries[cursor.Value];
                RemoveNodeLocked(victim, isInvalidation: false);
            }

            cursor = prev;
        }
    }

    private void RemoveNodeLocked(CacheNode node, bool isInvalidation)
    {
        _lruOrder.Remove(node.LruNode);
        _entries.Remove(node.Entry.Key);
        _currentMemoryBytes -= node.Entry.EstimatedBytes;
        if (isInvalidation)
        {
            _invalidations++;
        }
        else
        {
            _evictions++;
        }
    }
}
