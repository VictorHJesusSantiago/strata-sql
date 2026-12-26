using System;
using System.Collections.Generic;
using Strata.Core.Storage;

namespace Strata.Core.Buffer.Eviction;

public enum FramePriority : byte
{
    BulkScan = 0,
    UserHeap = 1,
    IndexLeaf = 2,
    IndexInternal = 3,
    CatalogMetadata = 4,
    SystemRoot = 5
}

public readonly record struct PinnedFrameSnapshot(
    int FrameId,
    int PageId,
    FramePriority Priority,
    int PinCount,
    bool IsDirty,
    long LastAccessTick,
    long PinnedSinceTick,
    int LastOwnerId);

public readonly record struct EvictionCandidateScore(
    int FrameId,
    int PageId,
    FramePriority Priority,
    bool IsDirty,
    long EffectiveScoreTick,
    long IdleTicks);

public sealed record PriorityPoolStats(
    int Capacity,
    int OccupiedFrames,
    int PinnedFrames,
    int UnpinnedOccupiedFrames,
    int DirtyFrames,
    int MaxPinnedFrames,
    IReadOnlyDictionary<FramePriority, int> CountByPriority,
    long TotalPins,
    long TotalUnpins,
    long PinRejections,
    long Evictions);

/// <summary>
/// Pool de frames com contagem de pinos, proteção por cotas de prioridade
/// (Catálogo/Root/Índice vs Scan), rastreamento de proprietários e penalidade para páginas sujas no despejo.
/// </summary>
public sealed class PriorityFramePinnedPool
{
    private sealed class FrameState
    {
        public FrameState(int frameId)
        {
            FrameId = frameId;
        }

        public int FrameId { get; }
        public bool Occupied { get; set; }
        public int PageId { get; set; } = -1;
        public FramePriority Priority { get; set; }
        public int PinCount { get; set; }
        public bool IsDirty { get; set; }
        public long LastAccessTick { get; set; }
        public long PinnedSinceTick { get; set; }
        public int LastOwnerId { get; set; }
        public Dictionary<int, int> OwnerPins { get; } = new();

        public PinnedFrameSnapshot ToSnapshot()
        {
            return new PinnedFrameSnapshot(
                FrameId,
                PageId,
                Priority,
                PinCount,
                IsDirty,
                LastAccessTick,
                PinnedSinceTick,
                LastOwnerId);
        }

        public void Clear()
        {
            Occupied = false;
            PageId = -1;
            Priority = FramePriority.BulkScan;
            PinCount = 0;
            IsDirty = false;
            LastAccessTick = 0;
            PinnedSinceTick = 0;
            LastOwnerId = 0;
            OwnerPins.Clear();
        }
    }

    private readonly FrameState[] _frames;
    private readonly int _maxPinnedFrames;
    private readonly long _dirtyPenaltyTicks;
    private readonly Dictionary<FramePriority, int> _priorityPinQuotas = new();
    private readonly Dictionary<FramePriority, int> _pinnedByPriority = new();

    private long _tick;
    private int _occupiedFrames;
    private int _pinnedFrames;
    private long _totalPins;
    private long _totalUnpins;
    private long _pinRejections;
    private long _evictions;

    public PriorityFramePinnedPool(int capacity, int? maxPinnedFrames = null, long dirtyPenaltyTicks = 4)
    {
        if (capacity < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "Pool capacity must be positive.");
        }

        int resolvedMaxPinned = maxPinnedFrames ?? capacity;
        if (resolvedMaxPinned < 1 || resolvedMaxPinned > capacity)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxPinnedFrames),
                $"Max pinned frames must be in [1..{capacity}].");
        }
        if (dirtyPenaltyTicks < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(dirtyPenaltyTicks),
                "Dirty penalty ticks cannot be negative.");
        }

        _maxPinnedFrames = resolvedMaxPinned;
        _dirtyPenaltyTicks = dirtyPenaltyTicks;
        _frames = new FrameState[capacity];
        for (int i = 0; i < capacity; i++)
        {
            _frames[i] = new FrameState(i);
        }
        foreach (FramePriority p in Enum.GetValues<FramePriority>())
        {
            _pinnedByPriority[p] = 0;
        }
    }

    public int Capacity => _frames.Length;
    public int MaxPinnedFrames => _maxPinnedFrames;
    public long DirtyPenaltyTicks => _dirtyPenaltyTicks;
    public int OccupiedFrames => _occupiedFrames;
    public int PinnedFrames => _pinnedFrames;
    public int UnpinnedOccupiedFrames => _occupiedFrames - _pinnedFrames;

    public void SetPriorityPinQuota(FramePriority priority, int maxPinnedCount)
    {
        ValidatePriority(priority);
        if (maxPinnedCount < 0 || maxPinnedCount > _maxPinnedFrames)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxPinnedCount),
                $"Priority quota must be in [0..{_maxPinnedFrames}].");
        }
        _priorityPinQuotas[priority] = maxPinnedCount;
    }

    public int PinFrame(int frameId, int pageId, FramePriority priority, int ownerId = 0)
    {
        if (!TryPinFrame(frameId, pageId, priority, out int newPinCount, ownerId))
        {
            throw new StrataStorageException(
                "ST1340",
                $"Pin rejected for frame {frameId}, page {pageId}, priority {priority}.");
        }
        return newPinCount;
    }

    public bool TryPinFrame(int frameId, int pageId, FramePriority priority, out int newPinCount, int ownerId = 0)
    {
        ValidateFrameId(frameId);
        ValidatePageId(pageId);
        ValidatePriority(priority);

        FrameState frame = _frames[frameId];
        if (frame.Occupied && frame.PageId != pageId)
        {
            newPinCount = 0;
            _pinRejections += 1;
            return false;
        }

        FramePriority effectivePriority = frame.Occupied && (byte)frame.Priority > (byte)priority
            ? frame.Priority
            : priority;

        if (frame.PinCount == 0)
        {
            if (_pinnedFrames + 1 > _maxPinnedFrames)
            {
                newPinCount = 0;
                _pinRejections += 1;
                return false;
            }
            if (_priorityPinQuotas.TryGetValue(effectivePriority, out int quota)
                && _pinnedByPriority[effectivePriority] + 1 > quota)
            {
                newPinCount = 0;
                _pinRejections += 1;
                return false;
            }
        }
        else if (effectivePriority != frame.Priority)
        {
            if (_priorityPinQuotas.TryGetValue(effectivePriority, out int quota)
                && _pinnedByPriority[effectivePriority] + 1 > quota)
            {
                newPinCount = 0;
                _pinRejections += 1;
                return false;
            }
        }

        _tick += 1;
        if (!frame.Occupied)
        {
            frame.Occupied = true;
            frame.PageId = pageId;
            frame.Priority = effectivePriority;
            frame.IsDirty = false;
            _occupiedFrames += 1;
        }
        else if (effectivePriority != frame.Priority)
        {
            if (frame.PinCount > 0)
            {
                _pinnedByPriority[frame.Priority] -= 1;
                _pinnedByPriority[effectivePriority] += 1;
            }
            frame.Priority = effectivePriority;
        }

        if (frame.PinCount == 0)
        {
            _pinnedFrames += 1;
            _pinnedByPriority[frame.Priority] += 1;
            frame.PinnedSinceTick = _tick;
        }

        frame.PinCount += 1;
        frame.LastAccessTick = _tick;
        frame.LastOwnerId = ownerId;
        frame.OwnerPins[ownerId] = frame.OwnerPins.GetValueOrDefault(ownerId) + 1;
        _totalPins += 1;

        newPinCount = frame.PinCount;
        return true;
    }

    public int UnpinFrame(int frameId, bool markDirty = false, int ownerId = 0)
    {
        ValidateFrameId(frameId);
        FrameState frame = _frames[frameId];
        if (!frame.Occupied || frame.PinCount <= 0)
        {
            throw new StrataStorageException("ST1342", $"Frame {frameId} is not currently pinned.");
        }

        if (ownerId != 0)
        {
            if (!frame.OwnerPins.TryGetValue(ownerId, out int owned) || owned <= 0)
            {
                throw new StrataStorageException(
                    "ST1343",
                    $"Owner {ownerId} does not hold a pin on frame {frameId}.");
            }
            DecrementOwnerPin(frame, ownerId, owned);
        }
        else if (frame.OwnerPins.TryGetValue(0, out int defaultOwned) && defaultOwned > 0)
        {
            DecrementOwnerPin(frame, 0, defaultOwned);
        }
        else
        {
            int fallbackOwner = 0;
            int fallbackCount = 0;
            foreach (KeyValuePair<int, int> pair in frame.OwnerPins)
            {
                if (pair.Value > 0)
                {
                    fallbackOwner = pair.Key;
                    fallbackCount = pair.Value;
                    break;
                }
            }
            if (fallbackCount > 0)
            {
                DecrementOwnerPin(frame, fallbackOwner, fallbackCount);
            }
        }

        if (markDirty)
        {
            frame.IsDirty = true;
        }

        frame.PinCount -= 1;
        _totalUnpins += 1;
        if (frame.PinCount == 0)
        {
            _pinnedFrames -= 1;
            _pinnedByPriority[frame.Priority] -= 1;
            frame.PinnedSinceTick = 0;
            frame.OwnerPins.Clear();
        }

        return frame.PinCount;
    }

    public int ReleaseAllPinsForOwner(int ownerId)
    {
        int releasedPins = 0;
        for (int i = 0; i < _frames.Length; i++)
        {
            FrameState frame = _frames[i];
            if (!frame.Occupied || !frame.OwnerPins.TryGetValue(ownerId, out int owned) || owned <= 0)
            {
                continue;
            }

            frame.OwnerPins.Remove(ownerId);
            frame.PinCount -= owned;
            _totalUnpins += owned;
            releasedPins += owned;

            if (frame.PinCount <= 0)
            {
                frame.PinCount = 0;
                _pinnedFrames -= 1;
                _pinnedByPriority[frame.Priority] -= 1;
                frame.PinnedSinceTick = 0;
                frame.OwnerPins.Clear();
            }
        }
        return releasedPins;
    }

    public void TouchFrame(int frameId)
    {
        ValidateFrameId(frameId);
        FrameState frame = _frames[frameId];
        if (!frame.Occupied)
        {
            throw new StrataStorageException("ST1344", $"Frame {frameId} is unoccupied.");
        }
        _tick += 1;
        frame.LastAccessTick = _tick;
    }

    public void PromotePriority(int frameId, FramePriority newPriority)
    {
        ValidateFrameId(frameId);
        ValidatePriority(newPriority);
        FrameState frame = _frames[frameId];
        if (!frame.Occupied)
        {
            throw new StrataStorageException("ST1344", $"Frame {frameId} is unoccupied.");
        }
        if (frame.Priority == newPriority)
        {
            return;
        }

        if (frame.PinCount > 0)
        {
            if (_priorityPinQuotas.TryGetValue(newPriority, out int quota)
                && _pinnedByPriority[newPriority] + 1 > quota)
            {
                throw new StrataStorageException(
                    "ST1340",
                    $"Promoting frame {frameId} to {newPriority} exceeds priority quota {quota}.");
            }
            _pinnedByPriority[frame.Priority] -= 1;
            _pinnedByPriority[newPriority] += 1;
        }

        frame.Priority = newPriority;
    }

    public void MarkDirty(int frameId) => SetDirtyState(frameId, true);

    public void MarkClean(int frameId) => SetDirtyState(frameId, false);

    public PinnedFrameSnapshot PickVictim(FramePriority? maxEvictablePriority = null)
    {
        if (!TryPickVictim(out PinnedFrameSnapshot victim, maxEvictablePriority))
        {
            throw new StrataStorageException("ST1345", "No unpinned victim frame matches priority criteria.");
        }
        return victim;
    }

    public bool TryPickVictim(out PinnedFrameSnapshot victim, FramePriority? maxEvictablePriority = null)
    {
        if (maxEvictablePriority.HasValue)
        {
            ValidatePriority(maxEvictablePriority.Value);
        }

        FrameState? best = null;
        for (int i = 0; i < _frames.Length; i++)
        {
            FrameState candidate = _frames[i];
            if (!candidate.Occupied || candidate.PinCount > 0)
            {
                continue;
            }
            if (maxEvictablePriority.HasValue && (byte)candidate.Priority > (byte)maxEvictablePriority.Value)
            {
                continue;
            }
            if (best is null || IsBetterVictim(candidate, best))
            {
                best = candidate;
            }
        }

        if (best is null)
        {
            victim = default;
            return false;
        }

        victim = best.ToSnapshot();
        best.Clear();
        _occupiedFrames -= 1;
        _evictions += 1;
        return true;
    }

    public bool FreeUnpinnedFrame(int frameId)
    {
        ValidateFrameId(frameId);
        FrameState frame = _frames[frameId];
        if (!frame.Occupied)
        {
            return false;
        }
        if (frame.PinCount > 0)
        {
            throw new StrataStorageException(
                "ST1346",
                $"Cannot free frame {frameId}: pin count is {frame.PinCount}.");
        }
        frame.Clear();
        _occupiedFrames -= 1;
        return true;
    }

    public PinnedFrameSnapshot GetFrame(int frameId)
    {
        ValidateFrameId(frameId);
        return _frames[frameId].ToSnapshot();
    }

    public bool TryFindFrameByPage(int pageId, out PinnedFrameSnapshot snapshot)
    {
        ValidatePageId(pageId);
        for (int i = 0; i < _frames.Length; i++)
        {
            if (_frames[i].Occupied && _frames[i].PageId == pageId)
            {
                snapshot = _frames[i].ToSnapshot();
                return true;
            }
        }
        snapshot = default;
        return false;
    }

    public IReadOnlyList<PinnedFrameSnapshot> FindStalePins(long maxPinAgeTicks)
    {
        if (maxPinAgeTicks < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxPinAgeTicks), "Max pin age ticks cannot be negative.");
        }

        List<PinnedFrameSnapshot> stale = new();
        for (int i = 0; i < _frames.Length; i++)
        {
            FrameState frame = _frames[i];
            if (frame.Occupied && frame.PinCount > 0 && (_tick - frame.PinnedSinceTick) >= maxPinAgeTicks)
            {
                stale.Add(frame.ToSnapshot());
            }
        }

        stale.Sort(static (a, b) =>
        {
            int cmp = a.PinnedSinceTick.CompareTo(b.PinnedSinceTick);
            return cmp != 0 ? cmp : a.FrameId.CompareTo(b.FrameId);
        });
        return stale;
    }

    public IReadOnlyList<EvictionCandidateScore> RankEvictionCandidates(FramePriority? maxEvictablePriority = null)
    {
        if (maxEvictablePriority.HasValue)
        {
            ValidatePriority(maxEvictablePriority.Value);
        }

        List<FrameState> candidates = new();
        for (int i = 0; i < _frames.Length; i++)
        {
            FrameState frame = _frames[i];
            if (!frame.Occupied || frame.PinCount > 0)
            {
                continue;
            }
            if (maxEvictablePriority.HasValue && (byte)frame.Priority > (byte)maxEvictablePriority.Value)
            {
                continue;
            }
            candidates.Add(frame);
        }

        candidates.Sort((a, b) => ReferenceEquals(a, b) ? 0 : (IsBetterVictim(a, b) ? -1 : 1));
        List<EvictionCandidateScore> result = new(candidates.Count);
        foreach (FrameState f in candidates)
        {
            result.Add(new EvictionCandidateScore(
                f.FrameId,
                f.PageId,
                f.Priority,
                f.IsDirty,
                ComputeEffectiveScoreTick(f),
                _tick - f.LastAccessTick));
        }
        return result;
    }

    public PriorityPoolStats GetStats()
    {
        Dictionary<FramePriority, int> counts = new();
        foreach (FramePriority p in Enum.GetValues<FramePriority>())
        {
            counts[p] = 0;
        }

        int dirtyCount = 0;
        for (int i = 0; i < _frames.Length; i++)
        {
            FrameState frame = _frames[i];
            if (!frame.Occupied)
            {
                continue;
            }
            counts[frame.Priority] += 1;
            if (frame.IsDirty)
            {
                dirtyCount += 1;
            }
        }

        return new PriorityPoolStats(
            _frames.Length,
            _occupiedFrames,
            _pinnedFrames,
            _occupiedFrames - _pinnedFrames,
            dirtyCount,
            _maxPinnedFrames,
            counts,
            _totalPins,
            _totalUnpins,
            _pinRejections,
            _evictions);
    }

    public void Reset()
    {
        for (int i = 0; i < _frames.Length; i++)
        {
            _frames[i].Clear();
        }
        foreach (FramePriority p in Enum.GetValues<FramePriority>())
        {
            _pinnedByPriority[p] = 0;
        }
        _tick = 0;
        _occupiedFrames = 0;
        _pinnedFrames = 0;
        _totalPins = 0;
        _totalUnpins = 0;
        _pinRejections = 0;
        _evictions = 0;
    }

    private void SetDirtyState(int frameId, bool dirty)
    {
        ValidateFrameId(frameId);
        FrameState frame = _frames[frameId];
        if (!frame.Occupied)
        {
            throw new StrataStorageException("ST1344", $"Frame {frameId} is unoccupied.");
        }
        frame.IsDirty = dirty;
    }

    private long ComputeEffectiveScoreTick(FrameState frame)
    {
        return frame.LastAccessTick + (frame.IsDirty ? _dirtyPenaltyTicks : 0L);
    }

    private bool IsBetterVictim(FrameState candidate, FrameState currentBest)
    {
        if (candidate.Priority != currentBest.Priority)
        {
            return (byte)candidate.Priority < (byte)currentBest.Priority;
        }

        long candScore = ComputeEffectiveScoreTick(candidate);
        long bestScore = ComputeEffectiveScoreTick(currentBest);
        if (candScore != bestScore)
        {
            return candScore < bestScore;
        }

        if (candidate.IsDirty != currentBest.IsDirty)
        {
            return !candidate.IsDirty;
        }

        if (candidate.LastAccessTick != currentBest.LastAccessTick)
        {
            return candidate.LastAccessTick < currentBest.LastAccessTick;
        }

        return candidate.FrameId < currentBest.FrameId;
    }

    private static void DecrementOwnerPin(FrameState frame, int ownerId, int currentOwned)
    {
        if (currentOwned <= 1)
        {
            frame.OwnerPins.Remove(ownerId);
        }
        else
        {
            frame.OwnerPins[ownerId] = currentOwned - 1;
        }
    }

    private void ValidateFrameId(int frameId)
    {
        if (frameId < 0 || frameId >= _frames.Length)
        {
            throw new ArgumentOutOfRangeException(
                nameof(frameId),
                $"Frame {frameId} out of range [0..{_frames.Length - 1}].");
        }
    }

    private static void ValidatePageId(int pageId)
    {
        if (pageId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), $"PageId {pageId} cannot be negative.");
        }
    }

    private static void ValidatePriority(FramePriority priority)
    {
        if (!Enum.IsDefined(priority))
        {
            throw new ArgumentOutOfRangeException(nameof(priority), $"Unknown FramePriority: {priority}.");
        }
    }
}
