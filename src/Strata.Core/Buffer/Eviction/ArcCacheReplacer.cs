using System;
using System.Collections.Generic;
using Strata.Core.Storage;

namespace Strata.Core.Buffer.Eviction;

public enum ArcListKind : byte
{
    None = 0,
    T1 = 1,
    T2 = 2,
    B1 = 3,
    B2 = 4
}

public enum ArcAccessOutcome : byte
{
    HitT1PromotedToT2 = 0,
    HitT2Refreshed = 1,
    GhostHitB1 = 2,
    GhostHitB2 = 3,
    ColdMissInsertedT1 = 4,
    RejectedAllPinned = 5
}

public readonly record struct ArcAccessResult(
    ArcAccessOutcome Outcome,
    ArcListKind CurrentList,
    int TargetT1Size,
    bool EvictedVictim,
    int EvictedPageId);

public sealed record ArcCacheStats(
    int Capacity,
    int TargetT1Size,
    int T1Count,
    int T2Count,
    int B1Count,
    int B2Count,
    int PinnedCount,
    long Hits,
    long Misses,
    long B1Adaptations,
    long B2Adaptations,
    long Evictions);

/// <summary>
/// Implementa a política adaptativa ARC (Adaptive Replacement Cache, Megiddo &amp; Modha)
/// equilibrando recência (T1/B1) e frequência (T2/B2) dinamicamente via parâmetro p, com suporte a pin/unpin.
/// </summary>
public sealed class ArcCacheReplacer
{
    private sealed class ArcEntry
    {
        public ArcEntry(int pageId, ArcListKind listKind, int pinCount)
        {
            PageId = pageId;
            ListKind = listKind;
            PinCount = pinCount;
            Node = new LinkedListNode<ArcEntry>(this);
        }

        public int PageId { get; }
        public ArcListKind ListKind { get; set; }
        public int PinCount { get; set; }
        public LinkedListNode<ArcEntry> Node { get; }
    }

    private readonly int _capacity;
    private readonly LinkedList<ArcEntry> _t1 = new();
    private readonly LinkedList<ArcEntry> _t2 = new();
    private readonly LinkedList<ArcEntry> _b1 = new();
    private readonly LinkedList<ArcEntry> _b2 = new();
    private readonly Dictionary<int, ArcEntry> _entries = new();

    private int _p;
    private int _pinnedEntryCount;
    private long _hits;
    private long _misses;
    private long _b1Adaptations;
    private long _b2Adaptations;
    private long _evictions;

    public ArcCacheReplacer(int capacity)
    {
        if (capacity < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "ARC capacity must be positive.");
        }
        _capacity = capacity;
    }

    public int Capacity => _capacity;
    public int TargetT1Size => _p;
    public int T1Count => _t1.Count;
    public int T2Count => _t2.Count;
    public int B1Count => _b1.Count;
    public int B2Count => _b2.Count;
    public int ResidentCount => _t1.Count + _t2.Count;
    public int PinnedCount => _pinnedEntryCount;
    public int EvictableCount => ResidentCount - _pinnedEntryCount;

    public ArcAccessResult Access(int pageId, bool pinOnAccess = false)
    {
        if (!TryAccess(pageId, out ArcAccessResult result, pinOnAccess))
        {
            throw new StrataStorageException(
                "ST1320",
                $"Cannot admit page {pageId}: all {ResidentCount} resident frames are pinned.");
        }
        return result;
    }

    public bool TryAccess(int pageId, out ArcAccessResult result, bool pinOnAccess = false)
    {
        ValidatePageId(pageId);

        if (_entries.TryGetValue(pageId, out ArcEntry? existing))
        {
            if (existing.ListKind == ArcListKind.T1 || existing.ListKind == ArcListKind.T2)
            {
                _hits += 1;
                if (pinOnAccess)
                {
                    IncrementPin(existing);
                }

                bool wasT1 = existing.ListKind == ArcListKind.T1;
                DetachFromCurrentList(existing);
                existing.ListKind = ArcListKind.T2;
                _t2.AddFirst(existing.Node);

                ArcAccessOutcome outcome = wasT1
                    ? ArcAccessOutcome.HitT1PromotedToT2
                    : ArcAccessOutcome.HitT2Refreshed;
                result = new ArcAccessResult(outcome, ArcListKind.T2, _p, false, -1);
                return true;
            }

            if (ResidentCount >= _capacity && EvictableCount == 0)
            {
                result = new ArcAccessResult(ArcAccessOutcome.RejectedAllPinned, existing.ListKind, _p, false, -1);
                return false;
            }

            _misses += 1;
            bool inB2 = existing.ListKind == ArcListKind.B2;
            if (!inB2)
            {
                _b1Adaptations += 1;
                int delta = _b1.Count >= _b2.Count ? 1 : Math.Max(1, _b2.Count / _b1.Count);
                _p = Math.Min(_capacity, _p + delta);
            }
            else
            {
                _b2Adaptations += 1;
                int delta = _b2.Count >= _b1.Count ? 1 : Math.Max(1, _b1.Count / _b2.Count);
                _p = Math.Max(0, _p - delta);
            }

            DetachFromCurrentList(existing);

            bool ghostEvicted = false;
            int ghostVictimPageId = -1;
            if (ResidentCount >= _capacity)
            {
                ghostEvicted = Replace(inB2, out ghostVictimPageId);
            }

            existing.ListKind = ArcListKind.T2;
            existing.PinCount = pinOnAccess ? 1 : 0;
            _t2.AddFirst(existing.Node);
            if (pinOnAccess)
            {
                _pinnedEntryCount += 1;
            }

            result = new ArcAccessResult(
                inB2 ? ArcAccessOutcome.GhostHitB2 : ArcAccessOutcome.GhostHitB1,
                ArcListKind.T2,
                _p,
                ghostEvicted,
                ghostVictimPageId);
            return true;
        }

        if (ResidentCount >= _capacity && EvictableCount == 0)
        {
            result = new ArcAccessResult(ArcAccessOutcome.RejectedAllPinned, ArcListKind.None, _p, false, -1);
            return false;
        }

        _misses += 1;
        bool missEvicted = false;
        int missVictimPageId = -1;

        int l1Count = _t1.Count + _b1.Count;
        if (l1Count == _capacity)
        {
            if (_t1.Count < _capacity)
            {
                TrimOldestGhost(_b1);
                if (ResidentCount >= _capacity)
                {
                    missEvicted = Replace(inB2: false, out missVictimPageId);
                }
            }
            else
            {
                missEvicted = EvictUnpinnedWithoutGhost(_t1, out missVictimPageId);
                if (!missEvicted && ResidentCount >= _capacity)
                {
                    missEvicted = Replace(inB2: false, out missVictimPageId);
                }
            }
        }
        else if (l1Count < _capacity)
        {
            int totalEntries = _t1.Count + _t2.Count + _b1.Count + _b2.Count;
            if (totalEntries >= _capacity)
            {
                if (totalEntries >= _capacity * 2)
                {
                    TrimOldestGhost(_b2);
                }
                if (ResidentCount >= _capacity)
                {
                    missEvicted = Replace(inB2: false, out missVictimPageId);
                }
            }
        }

        ArcEntry newEntry = new(pageId, ArcListKind.T1, pinOnAccess ? 1 : 0);
        _t1.AddFirst(newEntry.Node);
        _entries[pageId] = newEntry;
        if (pinOnAccess)
        {
            _pinnedEntryCount += 1;
        }

        result = new ArcAccessResult(
            ArcAccessOutcome.ColdMissInsertedT1,
            ArcListKind.T1,
            _p,
            missEvicted,
            missVictimPageId);
        return true;
    }

    public void Pin(int pageId)
    {
        ValidatePageId(pageId);
        if (!_entries.TryGetValue(pageId, out ArcEntry? entry)
            || (entry.ListKind != ArcListKind.T1 && entry.ListKind != ArcListKind.T2))
        {
            throw new StrataStorageException("ST1321", $"Cannot pin non-resident page {pageId} in ARC replacer.");
        }
        IncrementPin(entry);
    }

    public void Unpin(int pageId)
    {
        ValidatePageId(pageId);
        if (!_entries.TryGetValue(pageId, out ArcEntry? entry)
            || (entry.ListKind != ArcListKind.T1 && entry.ListKind != ArcListKind.T2))
        {
            throw new StrataStorageException("ST1322", $"Cannot unpin non-resident page {pageId} in ARC replacer.");
        }
        if (entry.PinCount <= 0)
        {
            throw new StrataStorageException("ST1323", $"Page {pageId} already has zero pin count in ARC.");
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
        return Replace(inB2: false, out victimPageId);
    }

    public bool Remove(int pageId)
    {
        ValidatePageId(pageId);
        if (!_entries.TryGetValue(pageId, out ArcEntry? entry))
        {
            return false;
        }

        DetachFromCurrentList(entry);
        if ((entry.ListKind == ArcListKind.T1 || entry.ListKind == ArcListKind.T2) && entry.PinCount > 0)
        {
            _pinnedEntryCount -= 1;
        }
        _entries.Remove(pageId);
        return true;
    }

    public ArcListKind GetList(int pageId)
    {
        ValidatePageId(pageId);
        return _entries.TryGetValue(pageId, out ArcEntry? entry) ? entry.ListKind : ArcListKind.None;
    }

    public bool IsResident(int pageId)
    {
        ArcListKind kind = GetList(pageId);
        return kind == ArcListKind.T1 || kind == ArcListKind.T2;
    }

    public bool IsPinned(int pageId)
    {
        ValidatePageId(pageId);
        return _entries.TryGetValue(pageId, out ArcEntry? entry)
            && (entry.ListKind == ArcListKind.T1 || entry.ListKind == ArcListKind.T2)
            && entry.PinCount > 0;
    }

    public int GetPinCount(int pageId)
    {
        ValidatePageId(pageId);
        if (_entries.TryGetValue(pageId, out ArcEntry? entry)
            && (entry.ListKind == ArcListKind.T1 || entry.ListKind == ArcListKind.T2))
        {
            return entry.PinCount;
        }
        return 0;
    }

    public IReadOnlyList<int> SnapshotList(ArcListKind listKind)
    {
        LinkedList<ArcEntry>? target = listKind switch
        {
            ArcListKind.T1 => _t1,
            ArcListKind.T2 => _t2,
            ArcListKind.B1 => _b1,
            ArcListKind.B2 => _b2,
            ArcListKind.None => null,
            _ => throw new ArgumentOutOfRangeException(nameof(listKind), $"Unknown ARC list kind: {listKind}.")
        };

        if (target is null)
        {
            return Array.Empty<int>();
        }

        List<int> result = new(target.Count);
        for (LinkedListNode<ArcEntry>? node = target.First; node is not null; node = node.Next)
        {
            result.Add(node.Value.PageId);
        }
        return result;
    }

    public ArcCacheStats GetStats()
    {
        return new ArcCacheStats(
            _capacity,
            _p,
            _t1.Count,
            _t2.Count,
            _b1.Count,
            _b2.Count,
            _pinnedEntryCount,
            _hits,
            _misses,
            _b1Adaptations,
            _b2Adaptations,
            _evictions);
    }

    public void Reset()
    {
        _t1.Clear();
        _t2.Clear();
        _b1.Clear();
        _b2.Clear();
        _entries.Clear();
        _p = 0;
        _pinnedEntryCount = 0;
        _hits = 0;
        _misses = 0;
        _b1Adaptations = 0;
        _b2Adaptations = 0;
        _evictions = 0;
    }

    private bool Replace(bool inB2, out int victimPageId)
    {
        bool preferT1 = _t1.Count > 0 && (_t1.Count > _p || (inB2 && _t1.Count == _p));
        ArcEntry? victim = preferT1
            ? FindUnpinnedFromTail(_t1) ?? FindUnpinnedFromTail(_t2)
            : FindUnpinnedFromTail(_t2) ?? FindUnpinnedFromTail(_t1);

        if (victim is null)
        {
            victimPageId = -1;
            return false;
        }

        bool fromT1 = victim.ListKind == ArcListKind.T1;
        DetachFromCurrentList(victim);
        if (fromT1)
        {
            while (_t1.Count + _b1.Count >= _capacity && _b1.Count > 0)
            {
                TrimOldestGhost(_b1);
            }
            victim.ListKind = ArcListKind.B1;
            _b1.AddFirst(victim.Node);
        }
        else
        {
            while (_t1.Count + _t2.Count + _b1.Count + _b2.Count >= _capacity * 2 && _b2.Count > 0)
            {
                TrimOldestGhost(_b2);
            }
            victim.ListKind = ArcListKind.B2;
            _b2.AddFirst(victim.Node);
        }

        _evictions += 1;
        victimPageId = victim.PageId;
        return true;
    }

    private bool EvictUnpinnedWithoutGhost(LinkedList<ArcEntry> list, out int victimPageId)
    {
        ArcEntry? victim = FindUnpinnedFromTail(list);
        if (victim is null)
        {
            victimPageId = -1;
            return false;
        }

        list.Remove(victim.Node);
        _entries.Remove(victim.PageId);
        _evictions += 1;
        victimPageId = victim.PageId;
        return true;
    }

    private void TrimOldestGhost(LinkedList<ArcEntry> ghostList)
    {
        LinkedListNode<ArcEntry>? oldest = ghostList.Last;
        if (oldest is null)
        {
            return;
        }
        ghostList.RemoveLast();
        _entries.Remove(oldest.Value.PageId);
    }

    private void DetachFromCurrentList(ArcEntry entry)
    {
        switch (entry.ListKind)
        {
            case ArcListKind.T1:
                _t1.Remove(entry.Node);
                break;
            case ArcListKind.T2:
                _t2.Remove(entry.Node);
                break;
            case ArcListKind.B1:
                _b1.Remove(entry.Node);
                break;
            case ArcListKind.B2:
                _b2.Remove(entry.Node);
                break;
        }
    }

    private void IncrementPin(ArcEntry entry)
    {
        if (entry.PinCount == 0)
        {
            _pinnedEntryCount += 1;
        }
        entry.PinCount += 1;
    }

    private static ArcEntry? FindUnpinnedFromTail(LinkedList<ArcEntry> list)
    {
        for (LinkedListNode<ArcEntry>? node = list.Last; node is not null; node = node.Previous)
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
