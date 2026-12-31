using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Maintenance.Vacuum;

public readonly record struct TuplePointer(int PageId, int SlotId) : IComparable<TuplePointer>
{
    public int CompareTo(TuplePointer other)
    {
        int pageCmp = PageId.CompareTo(other.PageId);
        return pageCmp != 0 ? pageCmp : SlotId.CompareTo(other.SlotId);
    }
}

public sealed record TupleVersion(
    int PageId,
    int SlotId,
    uint CreateXid,
    uint DeleteXid,
    int ByteSize,
    bool IsFrozen)
{
    public bool IsLive => DeleteXid == 0;
    public TuplePointer Pointer => new(PageId, SlotId);
}

public sealed record ReclaimResult(
    string Relation,
    int PagesScanned,
    int PagesSkippedAllVisible,
    int DeadTuplesRemoved,
    long BytesReclaimed,
    int TruncatedPages,
    int RemainingLiveTuples,
    uint HorizonXid,
    IReadOnlyList<TuplePointer> RemovedPointers);

public sealed class DeadTupleReclaimer
{
    private readonly object _sync = new();
    private readonly Dictionary<string, SortedDictionary<int, SortedDictionary<int, TupleVersion>>> _relations =
        new(StringComparer.Ordinal);

    public void RegisterTuple(string relation, int pageId, int slotId, uint createXid, int byteSize)
    {
        ValidateRelation(relation);
        ArgumentOutOfRangeException.ThrowIfNegative(pageId);
        ArgumentOutOfRangeException.ThrowIfNegative(slotId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(byteSize);

        if (createXid == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(createXid), "Create XID must be non-zero.");
        }

        lock (_sync)
        {
            var pages = GetOrCreateRelationPages(relation);
            if (!pages.TryGetValue(pageId, out var slots))
            {
                slots = new SortedDictionary<int, TupleVersion>();
                pages[pageId] = slots;
            }

            if (slots.ContainsKey(slotId))
            {
                throw new InvalidOperationException(
                    $"Tuple slot ({pageId}, {slotId}) already exists in relation '{relation}'.");
            }

            bool isFrozen = createXid == FreezeXidWraparoundGuard.FrozenXid;
            slots[slotId] = new TupleVersion(pageId, slotId, createXid, 0, byteSize, isFrozen);
        }
    }

    public void MarkDeleted(string relation, int pageId, int slotId, uint deleteXid)
    {
        ValidateRelation(relation);
        if (deleteXid == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(deleteXid), "Delete XID must be non-zero.");
        }

        lock (_sync)
        {
            if (!_relations.TryGetValue(relation, out var pages) ||
                !pages.TryGetValue(pageId, out var slots) ||
                !slots.TryGetValue(slotId, out var tuple))
            {
                throw new KeyNotFoundException(
                    $"Tuple ({pageId}, {slotId}) not found in relation '{relation}'.");
            }

            if (!tuple.IsLive)
            {
                throw new InvalidOperationException(
                    $"Tuple ({pageId}, {slotId}) in relation '{relation}' is already marked deleted.");
            }

            slots[slotId] = tuple with { DeleteXid = deleteXid };
        }
    }

    public ReclaimResult Reclaim(
        string relation,
        uint horizonXid,
        VisibilityMapTracker? visibilityMap = null)
    {
        ValidateRelation(relation);

        lock (_sync)
        {
            if (!_relations.TryGetValue(relation, out var pages) || pages.Count == 0)
            {
                return new ReclaimResult(relation, 0, 0, 0, 0, 0, 0, horizonXid, Array.Empty<TuplePointer>());
            }

            int pagesScanned = 0;
            int pagesSkipped = 0;
            long bytesReclaimed = 0;
            int remainingLive = 0;
            var removed = new List<TuplePointer>();

            foreach (var (pageId, slots) in pages)
            {
                if (visibilityMap is not null && visibilityMap.IsAllVisible(relation, pageId))
                {
                    pagesSkipped++;
                    remainingLive += slots.Values.Count(static t => t.IsLive);
                    continue;
                }

                pagesScanned++;
                var deadSlots = new List<int>();
                bool pageAllLiveAndVisible = true;

                foreach (var (slotId, tuple) in slots)
                {
                    if (!tuple.IsLive && FreezeXidWraparoundGuard.IsXidOlder(tuple.DeleteXid, horizonXid))
                    {
                        deadSlots.Add(slotId);
                        bytesReclaimed += tuple.ByteSize;
                        removed.Add(tuple.Pointer);
                    }
                    else if (!tuple.IsLive)
                    {
                        pageAllLiveAndVisible = false;
                    }
                    else
                    {
                        remainingLive++;
                        if (!tuple.IsFrozen && !FreezeXidWraparoundGuard.IsXidOlder(tuple.CreateXid, horizonXid))
                        {
                            pageAllLiveAndVisible = false;
                        }
                    }
                }

                foreach (int slotId in deadSlots)
                {
                    slots.Remove(slotId);
                }

                if (visibilityMap is not null && pageAllLiveAndVisible && slots.Count > 0)
                {
                    bool allFrozen = slots.Values.All(static t => t.IsFrozen);
                    visibilityMap.SetAllVisible(relation, pageId, allFrozen);
                }
            }

            int truncated = TruncateTrailingEmptyPages(pages);
            if (visibilityMap is not null && truncated > 0)
            {
                int remainingMaxPage = pages.Count == 0 ? 0 : pages.Keys.Max() + 1;
                visibilityMap.TruncateRelation(relation, remainingMaxPage);
            }

            removed.Sort();
            return new ReclaimResult(
                relation,
                pagesScanned,
                pagesSkipped,
                removed.Count,
                bytesReclaimed,
                truncated,
                remainingLive,
                horizonXid,
                removed);
        }
    }

    public int FreezeOldTuples(string relation, uint freezeCutoffXid)
    {
        ValidateRelation(relation);

        lock (_sync)
        {
            if (!_relations.TryGetValue(relation, out var pages))
            {
                return 0;
            }

            int frozenCount = 0;
            foreach (var slots in pages.Values)
            {
                var keys = slots.Keys.ToList();
                foreach (int slotId in keys)
                {
                    var tuple = slots[slotId];
                    if (tuple.IsLive && !tuple.IsFrozen &&
                        FreezeXidWraparoundGuard.IsXidOlder(tuple.CreateXid, freezeCutoffXid))
                    {
                        slots[slotId] = tuple with { CreateXid = FreezeXidWraparoundGuard.FrozenXid, IsFrozen = true };
                        frozenCount++;
                    }
                }
            }

            return frozenCount;
        }
    }

    public int GetLiveTupleCount(string relation)
    {
        ValidateRelation(relation);
        lock (_sync)
        {
            if (!_relations.TryGetValue(relation, out var pages))
            {
                return 0;
            }

            return pages.Values.Sum(static s => s.Values.Count(static t => t.IsLive));
        }
    }

    public int GetDeadTupleCount(string relation)
    {
        ValidateRelation(relation);
        lock (_sync)
        {
            if (!_relations.TryGetValue(relation, out var pages))
            {
                return 0;
            }

            return pages.Values.Sum(static s => s.Values.Count(static t => !t.IsLive));
        }
    }

    public long GetEstimatedDeadBytes(string relation)
    {
        ValidateRelation(relation);
        lock (_sync)
        {
            if (!_relations.TryGetValue(relation, out var pages))
            {
                return 0;
            }

            long total = 0;
            foreach (var slots in pages.Values)
            {
                foreach (var tuple in slots.Values)
                {
                    if (!tuple.IsLive)
                    {
                        total += tuple.ByteSize;
                    }
                }
            }

            return total;
        }
    }

    public IReadOnlyList<TupleVersion> GetTuplesOnPage(string relation, int pageId)
    {
        ValidateRelation(relation);
        lock (_sync)
        {
            if (!_relations.TryGetValue(relation, out var pages) || !pages.TryGetValue(pageId, out var slots))
            {
                return Array.Empty<TupleVersion>();
            }

            return slots.Values.ToList();
        }
    }

    private SortedDictionary<int, SortedDictionary<int, TupleVersion>> GetOrCreateRelationPages(string relation)
    {
        if (!_relations.TryGetValue(relation, out var pages))
        {
            pages = new SortedDictionary<int, SortedDictionary<int, TupleVersion>>();
            _relations[relation] = pages;
        }

        return pages;
    }

    private static int TruncateTrailingEmptyPages(
        SortedDictionary<int, SortedDictionary<int, TupleVersion>> pages)
    {
        int truncated = 0;
        var orderedKeys = pages.Keys.ToList();
        for (int i = orderedKeys.Count - 1; i >= 0; i--)
        {
            int pageId = orderedKeys[i];
            if (pages[pageId].Count == 0)
            {
                pages.Remove(pageId);
                truncated++;
            }
            else
            {
                break;
            }
        }

        return truncated;
    }

    private static void ValidateRelation(string relation)
    {
        if (string.IsNullOrWhiteSpace(relation))
        {
            throw new ArgumentException("Relation name cannot be null or whitespace.", nameof(relation));
        }
    }
}
