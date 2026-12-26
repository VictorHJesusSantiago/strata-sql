using System;
using System.Collections.Generic;
using Strata.Core.Storage;

namespace Strata.Core.Buffer.Eviction;

public enum TwoQueueTier : byte
{
    None = 0,
    A1In = 1,
    Am = 2,
    A1Out = 3
}

public enum TwoQueueAccessOutcome : byte
{
    HitAm = 0,
    HitA1In = 1,
    PromotedFromGhost = 2,
    InsertedToA1In = 3,
    RejectedAllPinned = 4
}

public readonly record struct TwoQueueAccessResult(
    TwoQueueAccessOutcome Outcome,
    TwoQueueTier CurrentTier,
    bool EvictedVictim,
    int EvictedPageId);

public sealed record TwoQueueStats(
    int Capacity,
    int A1InTargetCapacity,
    int A1OutCapacity,
    int ResidentCount,
    int A1InCount,
    int AmCount,
    int A1OutCount,
    int PinnedCount,
    long Hits,
    long Misses,
    long GhostPromotions,
    long Evictions);

/// <summary>
/// Implementa a política 2Q (Two-Queue, Johnson &amp; Shasha) resistente a scans sequenciais,
/// separando páginas recentes em A1in (FIFO), fantasma em A1out (FIFO) e quentes em Am (LRU).
/// </summary>
public sealed class TwoQueueReplacer
{
    private sealed class ResidentEntry
    {
        public ResidentEntry(int pageId, TwoQueueTier tier, int pinCount)
        {
            PageId = pageId;
            Tier = tier;
            PinCount = pinCount;
            Node = new LinkedListNode<ResidentEntry>(this);
        }

        public int PageId { get; }
        public TwoQueueTier Tier { get; set; }
        public int PinCount { get; set; }
        public LinkedListNode<ResidentEntry> Node { get; }
    }

    private readonly int _capacity;
    private readonly int _a1InTargetCapacity;
    private readonly int _a1OutCapacity;
    private readonly LinkedList<ResidentEntry> _a1In = new();
    private readonly LinkedList<ResidentEntry> _am = new();
    private readonly Dictionary<int, ResidentEntry> _residentMap = new();
    private readonly LinkedList<int> _a1Out = new();
    private readonly Dictionary<int, LinkedListNode<int>> _a1OutMap = new();

    private int _pinnedEntryCount;
    private long _hits;
    private long _misses;
    private long _ghostPromotions;
    private long _evictions;

    public TwoQueueReplacer(int capacity, int? a1InCapacity = null, int? a1OutCapacity = null)
    {
        if (capacity < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "Capacity must be at least 1.");
        }

        int resolvedA1In = a1InCapacity ?? Math.Max(1, capacity / 4);
        if (resolvedA1In < 1 || resolvedA1In > capacity)
        {
            throw new ArgumentOutOfRangeException(
                nameof(a1InCapacity),
                $"A1in target capacity must be in [1..{capacity}].");
        }

        int resolvedA1Out = a1OutCapacity ?? Math.Max(1, capacity / 2);
        if (resolvedA1Out < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(a1OutCapacity), "A1out capacity must be at least 1.");
        }

        _capacity = capacity;
        _a1InTargetCapacity = resolvedA1In;
        _a1OutCapacity = resolvedA1Out;
    }

    public int Capacity => _capacity;
    public int A1InTargetCapacity => _a1InTargetCapacity;
    public int A1OutCapacity => _a1OutCapacity;
    public int ResidentCount => _residentMap.Count;
    public int A1InCount => _a1In.Count;
    public int AmCount => _am.Count;
    public int A1OutCount => _a1Out.Count;
    public int PinnedCount => _pinnedEntryCount;
    public int EvictableCount => _residentMap.Count - _pinnedEntryCount;

    public TwoQueueAccessResult Access(int pageId, bool pinOnAccess = false)
    {
        if (!TryAccess(pageId, out TwoQueueAccessResult result, pinOnAccess))
        {
            throw new StrataStorageException(
                "ST1301",
                $"Cannot admit page {pageId}: all {_capacity} resident entries are pinned.");
        }
        return result;
    }

    public bool TryAccess(int pageId, out TwoQueueAccessResult result, bool pinOnAccess = false)
    {
        ValidatePageId(pageId);

        if (_residentMap.TryGetValue(pageId, out ResidentEntry? existing))
        {
            _hits += 1;
            if (pinOnAccess)
            {
                IncrementPin(existing);
            }

            if (existing.Tier == TwoQueueTier.Am)
            {
                _am.Remove(existing.Node);
                _am.AddFirst(existing.Node);
                result = new TwoQueueAccessResult(TwoQueueAccessOutcome.HitAm, TwoQueueTier.Am, false, -1);
                return true;
            }

            result = new TwoQueueAccessResult(TwoQueueAccessOutcome.HitA1In, TwoQueueTier.A1In, false, -1);
            return true;
        }

        _misses += 1;

        if (_a1OutMap.TryGetValue(pageId, out LinkedListNode<int>? ghostNode))
        {
            if (_residentMap.Count >= _capacity && EvictableCount == 0)
            {
                result = new TwoQueueAccessResult(TwoQueueAccessOutcome.RejectedAllPinned, TwoQueueTier.A1Out, false, -1);
                return false;
            }

            _a1Out.Remove(ghostNode);
            _a1OutMap.Remove(pageId);

            bool evicted = false;
            int victimPageId = -1;
            if (_residentMap.Count >= _capacity)
            {
                evicted = EvictForSpace(out victimPageId);
            }

            _ghostPromotions += 1;
            ResidentEntry promoted = new(pageId, TwoQueueTier.Am, pinOnAccess ? 1 : 0);
            _am.AddFirst(promoted.Node);
            _residentMap[pageId] = promoted;
            if (pinOnAccess)
            {
                _pinnedEntryCount += 1;
            }

            result = new TwoQueueAccessResult(
                TwoQueueAccessOutcome.PromotedFromGhost,
                TwoQueueTier.Am,
                evicted,
                victimPageId);
            return true;
        }

        if (_residentMap.Count >= _capacity && EvictableCount == 0)
        {
            result = new TwoQueueAccessResult(TwoQueueAccessOutcome.RejectedAllPinned, TwoQueueTier.None, false, -1);
            return false;
        }

        bool evictedForMiss = false;
        int missVictimPageId = -1;
        if (_residentMap.Count >= _capacity)
        {
            evictedForMiss = EvictForSpace(out missVictimPageId);
        }

        ResidentEntry inserted = new(pageId, TwoQueueTier.A1In, pinOnAccess ? 1 : 0);
        _a1In.AddLast(inserted.Node);
        _residentMap[pageId] = inserted;
        if (pinOnAccess)
        {
            _pinnedEntryCount += 1;
        }

        result = new TwoQueueAccessResult(
            TwoQueueAccessOutcome.InsertedToA1In,
            TwoQueueTier.A1In,
            evictedForMiss,
            missVictimPageId);
        return true;
    }

    public void Pin(int pageId)
    {
        ValidatePageId(pageId);
        if (!_residentMap.TryGetValue(pageId, out ResidentEntry? entry))
        {
            throw new StrataStorageException("ST1302", $"Cannot pin non-resident page {pageId} in 2Q replacer.");
        }
        IncrementPin(entry);
    }

    public void Unpin(int pageId)
    {
        ValidatePageId(pageId);
        if (!_residentMap.TryGetValue(pageId, out ResidentEntry? entry))
        {
            throw new StrataStorageException("ST1303", $"Cannot unpin non-resident page {pageId} in 2Q replacer.");
        }
        if (entry.PinCount <= 0)
        {
            throw new StrataStorageException("ST1304", $"Page {pageId} already has zero pin count.");
        }

        entry.PinCount -= 1;
        if (entry.PinCount == 0)
        {
            _pinnedEntryCount -= 1;
        }
    }

    public bool TryPickVictim(out int victimPageId)
    {
        if (EvictableCount <= 0)
        {
            victimPageId = -1;
            return false;
        }
        return EvictForSpace(out victimPageId);
    }

    public bool Remove(int pageId)
    {
        ValidatePageId(pageId);
        if (_residentMap.TryGetValue(pageId, out ResidentEntry? entry))
        {
            if (entry.Tier == TwoQueueTier.A1In)
            {
                _a1In.Remove(entry.Node);
            }
            else
            {
                _am.Remove(entry.Node);
            }

            if (entry.PinCount > 0)
            {
                _pinnedEntryCount -= 1;
            }
            _residentMap.Remove(pageId);
            return true;
        }

        if (_a1OutMap.TryGetValue(pageId, out LinkedListNode<int>? ghostNode))
        {
            _a1Out.Remove(ghostNode);
            _a1OutMap.Remove(pageId);
            return true;
        }

        return false;
    }

    public TwoQueueTier GetTier(int pageId)
    {
        ValidatePageId(pageId);
        if (_residentMap.TryGetValue(pageId, out ResidentEntry? entry))
        {
            return entry.Tier;
        }
        if (_a1OutMap.ContainsKey(pageId))
        {
            return TwoQueueTier.A1Out;
        }
        return TwoQueueTier.None;
    }

    public bool ContainsResident(int pageId)
    {
        ValidatePageId(pageId);
        return _residentMap.ContainsKey(pageId);
    }

    public bool IsPinned(int pageId)
    {
        ValidatePageId(pageId);
        return _residentMap.TryGetValue(pageId, out ResidentEntry? entry) && entry.PinCount > 0;
    }

    public int GetPinCount(int pageId)
    {
        ValidatePageId(pageId);
        return _residentMap.TryGetValue(pageId, out ResidentEntry? entry) ? entry.PinCount : 0;
    }

    public IReadOnlyList<int> SnapshotA1In()
    {
        List<int> items = new(_a1In.Count);
        for (LinkedListNode<ResidentEntry>? node = _a1In.First; node is not null; node = node.Next)
        {
            items.Add(node.Value.PageId);
        }
        return items;
    }

    public IReadOnlyList<int> SnapshotAm()
    {
        List<int> items = new(_am.Count);
        for (LinkedListNode<ResidentEntry>? node = _am.First; node is not null; node = node.Next)
        {
            items.Add(node.Value.PageId);
        }
        return items;
    }

    public IReadOnlyList<int> SnapshotA1Out()
    {
        List<int> items = new(_a1Out.Count);
        for (LinkedListNode<int>? node = _a1Out.First; node is not null; node = node.Next)
        {
            items.Add(node.Value);
        }
        return items;
    }

    public TwoQueueStats GetStats()
    {
        return new TwoQueueStats(
            _capacity,
            _a1InTargetCapacity,
            _a1OutCapacity,
            _residentMap.Count,
            _a1In.Count,
            _am.Count,
            _a1Out.Count,
            _pinnedEntryCount,
            _hits,
            _misses,
            _ghostPromotions,
            _evictions);
    }

    public void Reset()
    {
        _a1In.Clear();
        _am.Clear();
        _residentMap.Clear();
        _a1Out.Clear();
        _a1OutMap.Clear();
        _pinnedEntryCount = 0;
        _hits = 0;
        _misses = 0;
        _ghostPromotions = 0;
        _evictions = 0;
    }

    private bool EvictForSpace(out int victimPageId)
    {
        bool preferA1In = _a1In.Count >= _a1InTargetCapacity || _am.Count == 0;
        ResidentEntry? victim = preferA1In
            ? FindUnpinnedFromFront(_a1In) ?? FindUnpinnedFromBack(_am)
            : FindUnpinnedFromBack(_am) ?? FindUnpinnedFromFront(_a1In);

        if (victim is null)
        {
            victimPageId = -1;
            return false;
        }

        _residentMap.Remove(victim.PageId);
        if (victim.Tier == TwoQueueTier.A1In)
        {
            _a1In.Remove(victim.Node);
            RecordGhost(victim.PageId);
        }
        else
        {
            _am.Remove(victim.Node);
        }

        _evictions += 1;
        victimPageId = victim.PageId;
        return true;
    }

    private void RecordGhost(int pageId)
    {
        if (_a1OutMap.TryGetValue(pageId, out LinkedListNode<int>? existing))
        {
            _a1Out.Remove(existing);
            _a1Out.AddLast(existing);
            return;
        }

        while (_a1Out.Count >= _a1OutCapacity)
        {
            LinkedListNode<int>? oldest = _a1Out.First;
            if (oldest is null)
            {
                break;
            }
            _a1Out.RemoveFirst();
            _a1OutMap.Remove(oldest.Value);
        }

        LinkedListNode<int> node = new(pageId);
        _a1Out.AddLast(node);
        _a1OutMap[pageId] = node;
    }

    private void IncrementPin(ResidentEntry entry)
    {
        if (entry.PinCount == 0)
        {
            _pinnedEntryCount += 1;
        }
        entry.PinCount += 1;
    }

    private static ResidentEntry? FindUnpinnedFromFront(LinkedList<ResidentEntry> queue)
    {
        for (LinkedListNode<ResidentEntry>? node = queue.First; node is not null; node = node.Next)
        {
            if (node.Value.PinCount == 0)
            {
                return node.Value;
            }
        }
        return null;
    }

    private static ResidentEntry? FindUnpinnedFromBack(LinkedList<ResidentEntry> queue)
    {
        for (LinkedListNode<ResidentEntry>? node = queue.Last; node is not null; node = node.Previous)
        {
            if (node.Value.PinCount == 0)
            {
                return node.Value;
            }
        }
        return null;
    }

    private static void ValidatePageId(int pageId)
    {
        if (pageId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), $"PageId {pageId} cannot be negative.");
        }
    }
}
