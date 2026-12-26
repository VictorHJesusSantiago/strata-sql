using System;
using System.Collections.Generic;
using Strata.Core.Storage;

namespace Strata.Core.Buffer.Flush;

public enum FlushReason : byte
{
    Periodic = 0,
    WatermarkPressure = 1,
    CheckpointAdvance = 2,
    EvictionRelief = 3
}

public sealed record DirtyPageEntry(
    PageId PageId,
    long RecLsn,
    long LastModifiedLsn,
    long LastAccessTick,
    long DirtiedTick,
    bool IsPinned,
    bool FlushInFlight,
    int PriorityWeight);

public sealed record PlannedFlushCandidate(
    PageId PageId,
    long RecLsn,
    long LastModifiedLsn,
    double PriorityScore,
    FlushReason Reason);

public sealed record FlushBatchPlan(
    FlushReason Reason,
    IReadOnlyList<PlannedFlushCandidate> Candidates,
    long ProjectedNewOldestRecLsn,
    int SkippedPinnedCount,
    int SkippedInFlightCount,
    int TotalDirtyCount);

public sealed class BackgroundFlushPlanner
{
    private sealed class DirtyPageState
    {
        public DirtyPageState(
            PageId pageId,
            long recLsn,
            long lastModifiedLsn,
            long lastAccessTick,
            long dirtiedTick,
            bool isPinned,
            int priorityWeight)
        {
            PageId = pageId;
            RecLsn = recLsn;
            LastModifiedLsn = lastModifiedLsn;
            LastAccessTick = lastAccessTick;
            DirtiedTick = dirtiedTick;
            IsPinned = isPinned;
            PriorityWeight = priorityWeight;
        }

        public PageId PageId { get; }
        public long RecLsn { get; set; }
        public long LastModifiedLsn { get; set; }
        public long LastAccessTick { get; set; }
        public long DirtiedTick { get; }
        public bool IsPinned { get; set; }
        public bool FlushInFlight { get; set; }
        public int PriorityWeight { get; set; }
    }

    private sealed class ScoredCandidate
    {
        public required DirtyPageState State { get; init; }
        public required double Score { get; init; }
    }

    private readonly int _maxBatchSize;
    private readonly double _lsnAgeWeight;
    private readonly double _coldnessWeight;
    private readonly Dictionary<int, DirtyPageState> _dirtyPages = new();

    public BackgroundFlushPlanner(
        int maxBatchSize = 64,
        double lsnAgeWeight = 0.60,
        double coldnessWeight = 0.40)
    {
        if (maxBatchSize < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBatchSize), "Max batch size must be positive.");
        }
        if (!double.IsFinite(lsnAgeWeight) || lsnAgeWeight < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(lsnAgeWeight), "LSN age weight cannot be negative.");
        }
        if (!double.IsFinite(coldnessWeight) || coldnessWeight < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(coldnessWeight), "Coldness weight cannot be negative.");
        }
        if (lsnAgeWeight + coldnessWeight <= 0.0)
        {
            throw new ArgumentException("At least one scoring weight must be positive.");
        }

        _maxBatchSize = maxBatchSize;
        _lsnAgeWeight = lsnAgeWeight;
        _coldnessWeight = coldnessWeight;
    }

    public int MaxBatchSize => _maxBatchSize;
    public double LsnAgeWeight => _lsnAgeWeight;
    public double ColdnessWeight => _coldnessWeight;
    public int DirtyCount => _dirtyPages.Count;

    public void MarkDirty(
        PageId pageId,
        long lsn,
        long currentTick,
        bool isPinned = false,
        int priorityWeight = 1)
    {
        if (!pageId.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), "PageId must be valid.");
        }
        if (lsn <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(lsn), "LSN must be positive.");
        }
        if (currentTick < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTick), "Current tick cannot be negative.");
        }
        if (priorityWeight < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(priorityWeight), "Priority weight must be >= 1.");
        }

        if (_dirtyPages.TryGetValue(pageId.Value, out DirtyPageState? existing))
        {
            existing.LastModifiedLsn = Math.Max(existing.LastModifiedLsn, lsn);
            existing.LastAccessTick = Math.Max(existing.LastAccessTick, currentTick);
            existing.IsPinned = isPinned;
            existing.PriorityWeight = Math.Max(existing.PriorityWeight, priorityWeight);
            return;
        }

        _dirtyPages[pageId.Value] = new DirtyPageState(
            pageId,
            recLsn: lsn,
            lastModifiedLsn: lsn,
            lastAccessTick: currentTick,
            dirtiedTick: currentTick,
            isPinned: isPinned,
            priorityWeight: priorityWeight);
    }

    public bool UpdatePageAccess(PageId pageId, long currentTick, bool isPinned)
    {
        if (!pageId.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), "PageId must be valid.");
        }
        if (currentTick < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTick), "Current tick cannot be negative.");
        }

        if (!_dirtyPages.TryGetValue(pageId.Value, out DirtyPageState? state))
        {
            return false;
        }
        state.LastAccessTick = Math.Max(state.LastAccessTick, currentTick);
        state.IsPinned = isPinned;
        return true;
    }

    public bool MarkFlushInFlight(PageId pageId, bool inFlight)
    {
        if (!pageId.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), "PageId must be valid.");
        }
        if (!_dirtyPages.TryGetValue(pageId.Value, out DirtyPageState? state))
        {
            return false;
        }
        state.FlushInFlight = inFlight;
        return true;
    }

    public bool MarkFlushed(PageId pageId, long flushedThroughLsn)
    {
        if (!pageId.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), "PageId must be valid.");
        }
        if (flushedThroughLsn < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(flushedThroughLsn), "Flushed LSN cannot be negative.");
        }
        if (!_dirtyPages.TryGetValue(pageId.Value, out DirtyPageState? state))
        {
            return false;
        }

        state.FlushInFlight = false;
        if (state.LastModifiedLsn > flushedThroughLsn)
        {
            long advancedRecLsn = Math.Min(state.LastModifiedLsn, flushedThroughLsn + 1);
            state.RecLsn = Math.Max(state.RecLsn, advancedRecLsn);
            return false;
        }

        _dirtyPages.Remove(pageId.Value);
        return true;
    }

    public long? GetOldestRecLsn()
    {
        if (_dirtyPages.Count == 0)
        {
            return null;
        }
        long oldest = long.MaxValue;
        foreach (DirtyPageState state in _dirtyPages.Values)
        {
            if (state.RecLsn < oldest)
            {
                oldest = state.RecLsn;
            }
        }
        return oldest;
    }

    public bool TryGetEntry(PageId pageId, out DirtyPageEntry? entry)
    {
        if (!pageId.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), "PageId must be valid.");
        }
        if (_dirtyPages.TryGetValue(pageId.Value, out DirtyPageState? state))
        {
            entry = ToSnapshot(state);
            return true;
        }
        entry = null;
        return false;
    }

    public FlushBatchPlan PlanFlushBatch(
        int requestedPages,
        FlushReason reason,
        long currentWalLsn,
        long currentTick,
        bool excludePinned = true)
    {
        if (requestedPages < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(requestedPages), "Requested pages cannot be negative.");
        }
        if (currentWalLsn < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentWalLsn), "Current WAL LSN cannot be negative.");
        }
        if (currentTick < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTick), "Current tick cannot be negative.");
        }

        int skippedPinned = 0;
        int skippedInFlight = 0;
        List<DirtyPageState> eligible = new();
        long minRecLsn = long.MaxValue;
        long minAccessTick = long.MaxValue;

        foreach (DirtyPageState state in _dirtyPages.Values)
        {
            if (state.FlushInFlight)
            {
                skippedInFlight += 1;
                continue;
            }
            if (excludePinned && state.IsPinned)
            {
                skippedPinned += 1;
                continue;
            }
            eligible.Add(state);
            if (state.RecLsn < minRecLsn)
            {
                minRecLsn = state.RecLsn;
            }
            if (state.LastAccessTick < minAccessTick)
            {
                minAccessTick = state.LastAccessTick;
            }
        }

        int budget = Math.Min(requestedPages, _maxBatchSize);
        if (budget == 0 || eligible.Count == 0)
        {
            long currentOldest = GetOldestRecLsn() ?? currentWalLsn;
            return new FlushBatchPlan(
                reason,
                Array.Empty<PlannedFlushCandidate>(),
                currentOldest,
                skippedPinned,
                skippedInFlight,
                _dirtyPages.Count);
        }

        long maxLsnAge = Math.Max(1L, currentWalLsn - minRecLsn);
        long maxIdleAge = Math.Max(1L, currentTick - minAccessTick);
        List<ScoredCandidate> scored = new(eligible.Count);

        foreach (DirtyPageState state in eligible)
        {
            double lsnNorm = Math.Clamp((double)Math.Max(0L, currentWalLsn - state.RecLsn) / maxLsnAge, 0.0, 1.0);
            double idleNorm = Math.Clamp((double)Math.Max(0L, currentTick - state.LastAccessTick) / maxIdleAge, 0.0, 1.0);
            double weightFactor = 1.0 + (0.10 * Math.Min(10, state.PriorityWeight - 1));
            double localityBonus = (_dirtyPages.ContainsKey(state.PageId.Value - 1) || _dirtyPages.ContainsKey(state.PageId.Value + 1))
                ? 0.05
                : 0.0;

            double score = reason switch
            {
                FlushReason.CheckpointAdvance => lsnNorm * weightFactor,
                FlushReason.EvictionRelief => idleNorm * weightFactor,
                _ => ((_lsnAgeWeight * lsnNorm) + (_coldnessWeight * idleNorm) + localityBonus) * weightFactor
            };

            scored.Add(new ScoredCandidate { State = state, Score = score });
        }

        scored.Sort((left, right) => CompareCandidates(left, right, reason));

        int selectedCount = Math.Min(budget, scored.Count);
        List<PlannedFlushCandidate> candidates = new(selectedCount);
        HashSet<int> selectedIds = new(selectedCount);

        for (int i = 0; i < selectedCount; i++)
        {
            ScoredCandidate item = scored[i];
            selectedIds.Add(item.State.PageId.Value);
            candidates.Add(new PlannedFlushCandidate(
                item.State.PageId,
                item.State.RecLsn,
                item.State.LastModifiedLsn,
                item.Score,
                reason));
        }

        long projectedOldest = long.MaxValue;
        foreach (DirtyPageState state in _dirtyPages.Values)
        {
            if (!selectedIds.Contains(state.PageId.Value) && state.RecLsn < projectedOldest)
            {
                projectedOldest = state.RecLsn;
            }
        }
        if (projectedOldest == long.MaxValue)
        {
            projectedOldest = currentWalLsn;
        }

        return new FlushBatchPlan(
            reason,
            candidates,
            projectedOldest,
            skippedPinned,
            skippedInFlight,
            _dirtyPages.Count);
    }

    public IReadOnlyList<DirtyPageEntry> GetDirtySnapshotSortedByRecLsn()
    {
        if (_dirtyPages.Count == 0)
        {
            return Array.Empty<DirtyPageEntry>();
        }
        List<DirtyPageEntry> entries = new(_dirtyPages.Count);
        foreach (DirtyPageState state in _dirtyPages.Values)
        {
            entries.Add(ToSnapshot(state));
        }
        entries.Sort(static (a, b) =>
        {
            int lsnCmp = a.RecLsn.CompareTo(b.RecLsn);
            return lsnCmp != 0 ? lsnCmp : a.PageId.Value.CompareTo(b.PageId.Value);
        });
        return entries;
    }

    public void Clear() => _dirtyPages.Clear();

    private static int CompareCandidates(ScoredCandidate left, ScoredCandidate right, FlushReason reason)
    {
        if (reason == FlushReason.CheckpointAdvance)
        {
            int lsnCmp = left.State.RecLsn.CompareTo(right.State.RecLsn);
            if (lsnCmp != 0)
            {
                return lsnCmp;
            }
            return left.State.PageId.Value.CompareTo(right.State.PageId.Value);
        }

        if (reason == FlushReason.EvictionRelief)
        {
            int tickCmp = left.State.LastAccessTick.CompareTo(right.State.LastAccessTick);
            if (tickCmp != 0)
            {
                return tickCmp;
            }
            int lsnCmp = left.State.RecLsn.CompareTo(right.State.RecLsn);
            if (lsnCmp != 0)
            {
                return lsnCmp;
            }
            return left.State.PageId.Value.CompareTo(right.State.PageId.Value);
        }

        int scoreCmp = right.Score.CompareTo(left.Score);
        if (scoreCmp != 0)
        {
            return scoreCmp;
        }
        int fallbackLsn = left.State.RecLsn.CompareTo(right.State.RecLsn);
        if (fallbackLsn != 0)
        {
            return fallbackLsn;
        }
        return left.State.PageId.Value.CompareTo(right.State.PageId.Value);
    }

    private static DirtyPageEntry ToSnapshot(DirtyPageState state)
    {
        return new DirtyPageEntry(
            state.PageId,
            state.RecLsn,
            state.LastModifiedLsn,
            state.LastAccessTick,
            state.DirtiedTick,
            state.IsPinned,
            state.FlushInFlight,
            state.PriorityWeight);
    }
}
