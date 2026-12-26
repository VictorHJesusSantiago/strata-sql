using System;
using System.Collections.Generic;
using Strata.Core.Storage;

namespace Strata.Core.Buffer.Eviction;

public readonly record struct LruKFrameInfo(
    int FrameId,
    bool IsOccupied,
    bool IsEvictable,
    int AccessCount,
    long BackwardKDistance,
    long LastAccessTick,
    long EarliestTrackedTick);

public sealed record LruKStats(
    int Capacity,
    int K,
    long CorrelatedReferencePeriod,
    long CurrentTick,
    int OccupiedCount,
    int EvictableCount,
    long TotalAccesses,
    long IgnoredCorrelatedAccesses,
    long Evictions);

/// <summary>
/// Política de substituição LRU-K (O'Neil, O'Neil &amp; Weikum) baseada em distância
/// regressiva K (backward K-distance), com janela de referências correlacionadas e pin/unpin por frame.
/// </summary>
public sealed class LruKReplacer
{
    private sealed class FrameSlot
    {
        private readonly long[] _history;
        private int _head;
        private int _count;

        public FrameSlot(int k)
        {
            _history = new long[k];
        }

        public bool Occupied { get; set; }
        public bool Evictable { get; set; }
        public int Count => _count;
        public long LastAccessTick { get; set; }
        public long LastUncorrelatedTick { get; set; }

        public void PushTimestamp(long tick)
        {
            int k = _history.Length;
            if (_count < k)
            {
                _history[(_head + _count) % k] = tick;
                _count += 1;
                return;
            }

            _history[_head] = tick;
            _head = (_head + 1) % k;
        }

        public long GetEarliestTrackedTick()
        {
            return _count == 0 ? 0L : _history[_head];
        }

        public long GetBackwardKDistance(long currentTick)
        {
            if (!Occupied || _count < _history.Length)
            {
                return long.MaxValue;
            }
            return currentTick - _history[_head];
        }

        public void Clear()
        {
            Occupied = false;
            Evictable = false;
            _head = 0;
            _count = 0;
            LastAccessTick = 0;
            LastUncorrelatedTick = 0;
            Array.Clear(_history);
        }
    }

    private readonly FrameSlot[] _slots;
    private readonly int _k;
    private readonly long _correlatedReferencePeriod;

    private long _currentTick;
    private int _occupiedCount;
    private int _evictableCount;
    private long _totalAccesses;
    private long _ignoredCorrelatedAccesses;
    private long _evictions;

    public LruKReplacer(int frameCount, int k = 2, long correlatedReferencePeriod = 0)
    {
        if (frameCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(frameCount), "Frame count must be positive.");
        }
        if (k < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(k), "LRU-K parameter k must be >= 1.");
        }
        if (correlatedReferencePeriod < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(correlatedReferencePeriod),
                "Correlated reference period cannot be negative.");
        }

        _k = k;
        _correlatedReferencePeriod = correlatedReferencePeriod;
        _slots = new FrameSlot[frameCount];
        for (int i = 0; i < frameCount; i++)
        {
            _slots[i] = new FrameSlot(k);
        }
    }

    public int Capacity => _slots.Length;
    public int K => _k;
    public long CorrelatedReferencePeriod => _correlatedReferencePeriod;
    public long CurrentTick => _currentTick;
    public int OccupiedCount => _occupiedCount;
    public int EvictableCount => _evictableCount;

    public void RecordAccess(int frameId, long? timestamp = null)
    {
        ValidateFrameId(frameId);

        long tick;
        if (timestamp.HasValue)
        {
            if (timestamp.Value < 0 || timestamp.Value < _currentTick)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(timestamp),
                    $"Timestamp {timestamp.Value} must be non-negative and monotonic (>= {_currentTick}).");
            }
            tick = timestamp.Value;
            _currentTick = tick;
        }
        else
        {
            _currentTick += 1;
            tick = _currentTick;
        }

        _totalAccesses += 1;
        FrameSlot slot = _slots[frameId];

        if (!slot.Occupied)
        {
            slot.Occupied = true;
            slot.Evictable = true;
            _occupiedCount += 1;
            _evictableCount += 1;
            slot.PushTimestamp(tick);
            slot.LastAccessTick = tick;
            slot.LastUncorrelatedTick = tick;
            return;
        }

        if (_correlatedReferencePeriod > 0 && (tick - slot.LastUncorrelatedTick) <= _correlatedReferencePeriod)
        {
            _ignoredCorrelatedAccesses += 1;
            slot.LastAccessTick = tick;
            return;
        }

        slot.PushTimestamp(tick);
        slot.LastAccessTick = tick;
        slot.LastUncorrelatedTick = tick;
    }

    public void Pin(int frameId)
    {
        ValidateFrameId(frameId);
        FrameSlot slot = _slots[frameId];
        if (!slot.Occupied)
        {
            RecordAccess(frameId);
        }
        if (slot.Evictable)
        {
            slot.Evictable = false;
            _evictableCount -= 1;
        }
    }

    public void Unpin(int frameId)
    {
        ValidateFrameId(frameId);
        FrameSlot slot = _slots[frameId];
        if (!slot.Occupied)
        {
            throw new StrataStorageException("ST1310", $"Frame {frameId} is not occupied in LRU-K replacer.");
        }
        if (!slot.Evictable)
        {
            slot.Evictable = true;
            _evictableCount += 1;
        }
    }

    public void SetEvictable(int frameId, bool isEvictable)
    {
        ValidateFrameId(frameId);
        FrameSlot slot = _slots[frameId];
        if (!slot.Occupied)
        {
            throw new StrataStorageException("ST1310", $"Frame {frameId} is not occupied in LRU-K replacer.");
        }
        if (slot.Evictable != isEvictable)
        {
            slot.Evictable = isEvictable;
            _evictableCount += isEvictable ? 1 : -1;
        }
    }

    public int Evict()
    {
        if (!TryPickVictim(out int victimFrameId))
        {
            throw new StrataStorageException("ST1311", "No evictable frame available in LRU-K replacer.");
        }
        return victimFrameId;
    }

    public bool TryPickVictim(out int victimFrameId)
    {
        int bestFrame = -1;
        for (int frameId = 0; frameId < _slots.Length; frameId++)
        {
            FrameSlot slot = _slots[frameId];
            if (!slot.Occupied || !slot.Evictable)
            {
                continue;
            }

            if (bestFrame < 0 || IsBetterVictim(frameId, bestFrame))
            {
                bestFrame = frameId;
            }
        }

        if (bestFrame < 0)
        {
            victimFrameId = -1;
            return false;
        }

        _slots[bestFrame].Clear();
        _occupiedCount -= 1;
        _evictableCount -= 1;
        _evictions += 1;
        victimFrameId = bestFrame;
        return true;
    }

    public bool Remove(int frameId)
    {
        ValidateFrameId(frameId);
        FrameSlot slot = _slots[frameId];
        if (!slot.Occupied)
        {
            return false;
        }

        if (slot.Evictable)
        {
            _evictableCount -= 1;
        }
        slot.Clear();
        _occupiedCount -= 1;
        return true;
    }

    public long GetBackwardKDistance(int frameId)
    {
        ValidateFrameId(frameId);
        FrameSlot slot = _slots[frameId];
        if (!slot.Occupied)
        {
            throw new StrataStorageException("ST1310", $"Frame {frameId} is not occupied in LRU-K replacer.");
        }
        return slot.GetBackwardKDistance(_currentTick);
    }

    public LruKFrameInfo GetFrameInfo(int frameId)
    {
        ValidateFrameId(frameId);
        FrameSlot slot = _slots[frameId];
        return new LruKFrameInfo(
            frameId,
            slot.Occupied,
            slot.Evictable,
            slot.Count,
            slot.GetBackwardKDistance(_currentTick),
            slot.LastAccessTick,
            slot.GetEarliestTrackedTick());
    }

    public IReadOnlyList<int> GetEvictionOrderSnapshot()
    {
        List<int> candidates = new(_evictableCount);
        for (int frameId = 0; frameId < _slots.Length; frameId++)
        {
            FrameSlot slot = _slots[frameId];
            if (slot.Occupied && slot.Evictable)
            {
                candidates.Add(frameId);
            }
        }

        candidates.Sort((left, right) => left == right ? 0 : (IsBetterVictim(left, right) ? -1 : 1));
        return candidates;
    }

    public LruKStats GetStats()
    {
        return new LruKStats(
            _slots.Length,
            _k,
            _correlatedReferencePeriod,
            _currentTick,
            _occupiedCount,
            _evictableCount,
            _totalAccesses,
            _ignoredCorrelatedAccesses,
            _evictions);
    }

    public void Reset()
    {
        for (int i = 0; i < _slots.Length; i++)
        {
            _slots[i].Clear();
        }
        _currentTick = 0;
        _occupiedCount = 0;
        _evictableCount = 0;
        _totalAccesses = 0;
        _ignoredCorrelatedAccesses = 0;
        _evictions = 0;
    }

    private bool IsBetterVictim(int candidateFrameId, int bestFrameId)
    {
        FrameSlot candidate = _slots[candidateFrameId];
        FrameSlot best = _slots[bestFrameId];

        bool candidateInf = candidate.Count < _k;
        bool bestInf = best.Count < _k;
        if (candidateInf != bestInf)
        {
            return candidateInf;
        }

        long candEarliest = candidate.GetEarliestTrackedTick();
        long bestEarliest = best.GetEarliestTrackedTick();
        if (candEarliest != bestEarliest)
        {
            return candEarliest < bestEarliest;
        }

        if (candidate.LastAccessTick != best.LastAccessTick)
        {
            return candidate.LastAccessTick < best.LastAccessTick;
        }

        return candidateFrameId < bestFrameId;
    }

    private void ValidateFrameId(int frameId)
    {
        if (frameId < 0 || frameId >= _slots.Length)
        {
            throw new ArgumentOutOfRangeException(
                nameof(frameId),
                $"Frame {frameId} out of range [0..{_slots.Length - 1}].");
        }
    }
}
