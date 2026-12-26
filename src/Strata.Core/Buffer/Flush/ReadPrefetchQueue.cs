using System;
using System.Collections.Generic;
using Strata.Core.Storage;

namespace Strata.Core.Buffer.Flush;

public enum PrefetchPriority : byte
{
    Background = 0,
    SequentialScan = 1,
    IndexLookup = 2,
    CriticalRecovery = 3
}

public enum PrefetchOutcome : byte
{
    Enqueued = 0,
    UpgradedPriority = 1,
    Deduplicated = 2,
    RejectedDuplicateInFlight = 3,
    RejectedCapacityFull = 4,
    RejectedAlreadyBuffered = 5
}

public sealed record PrefetchRequest(
    PageId PageId,
    int StreamId,
    PrefetchPriority Priority,
    long EnqueuedTick,
    long DeadlineTick,
    long SequenceNumber);

public sealed record PrefetchExtentBatch(
    int StartPageId,
    int PageCount,
    PrefetchPriority MaxPriority,
    IReadOnlyList<PageId> Pages);

public sealed record PrefetchQueueSnapshot(
    int PendingCount,
    int InFlightCount,
    int Capacity,
    int MaxInFlight,
    long TotalEnqueued,
    long TotalDeduplicated,
    long TotalPreempted,
    long TotalDroppedFull,
    long TotalExpired,
    long TotalCompleted,
    long TotalCancelled);

public sealed class ReadPrefetchQueue
{
    private readonly int _capacity;
    private readonly int _maxInFlight;
    private readonly int _maxCoalescedReadPages;
    private readonly Dictionary<int, PrefetchRequest> _pending = new();
    private readonly Dictionary<int, PrefetchRequest> _inFlight = new();

    private long _nextSequence;
    private long _totalEnqueued;
    private long _totalDeduplicated;
    private long _totalPreempted;
    private long _totalDroppedFull;
    private long _totalExpired;
    private long _totalCompleted;
    private long _totalCancelled;

    public ReadPrefetchQueue(
        int capacity = 256,
        int maxInFlight = 32,
        int maxCoalescedReadPages = 16)
    {
        if (capacity < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "Queue capacity must be positive.");
        }
        if (maxInFlight < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxInFlight), "Max in-flight reads must be positive.");
        }
        if (maxCoalescedReadPages < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxCoalescedReadPages),
                "Max coalesced read pages must be positive.");
        }

        _capacity = capacity;
        _maxInFlight = maxInFlight;
        _maxCoalescedReadPages = maxCoalescedReadPages;
    }

    public int Capacity => _capacity;
    public int MaxInFlight => _maxInFlight;
    public int MaxCoalescedReadPages => _maxCoalescedReadPages;
    public int PendingCount => _pending.Count;
    public int InFlightCount => _inFlight.Count;

    public PrefetchOutcome TryEnqueue(
        PageId pageId,
        int streamId,
        PrefetchPriority priority,
        long currentTick,
        long deadlineTick = long.MaxValue,
        Func<PageId, bool>? isAlreadyBuffered = null)
    {
        if (!pageId.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), "PageId must be valid.");
        }
        if (streamId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(streamId), "StreamId cannot be negative.");
        }
        if (currentTick < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTick), "Current tick cannot be negative.");
        }
        if (deadlineTick < currentTick)
        {
            throw new ArgumentOutOfRangeException(
                nameof(deadlineTick),
                "Deadline tick cannot precede current tick.");
        }

        if (isAlreadyBuffered is not null && isAlreadyBuffered(pageId))
        {
            return PrefetchOutcome.RejectedAlreadyBuffered;
        }

        if (_inFlight.ContainsKey(pageId.Value))
        {
            _totalDeduplicated += 1;
            return PrefetchOutcome.RejectedDuplicateInFlight;
        }

        if (_pending.TryGetValue(pageId.Value, out PrefetchRequest? existing))
        {
            _totalDeduplicated += 1;
            long tightenedDeadline = Math.Min(existing.DeadlineTick, deadlineTick);
            if (priority > existing.Priority)
            {
                _pending[pageId.Value] = existing with
                {
                    Priority = priority,
                    DeadlineTick = tightenedDeadline
                };
                return PrefetchOutcome.UpgradedPriority;
            }
            if (tightenedDeadline < existing.DeadlineTick)
            {
                _pending[pageId.Value] = existing with { DeadlineTick = tightenedDeadline };
            }
            return PrefetchOutcome.Deduplicated;
        }

        if (_pending.Count >= _capacity)
        {
            PrefetchRequest? victim = FindLowestPriorityVictim();
            if (victim is not null && priority > victim.Priority)
            {
                _pending.Remove(victim.PageId.Value);
                _totalPreempted += 1;
            }
            else
            {
                _totalDroppedFull += 1;
                return PrefetchOutcome.RejectedCapacityFull;
            }
        }

        _nextSequence += 1;
        _pending[pageId.Value] = new PrefetchRequest(
            pageId,
            streamId,
            priority,
            currentTick,
            deadlineTick,
            _nextSequence);
        _totalEnqueued += 1;
        return PrefetchOutcome.Enqueued;
    }

    public int ExpireStale(long currentTick)
    {
        if (currentTick < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTick), "Current tick cannot be negative.");
        }
        if (_pending.Count == 0)
        {
            return 0;
        }

        List<int> expiredKeys = new();
        foreach (PrefetchRequest request in _pending.Values)
        {
            if (request.DeadlineTick < currentTick)
            {
                expiredKeys.Add(request.PageId.Value);
            }
        }

        foreach (int key in expiredKeys)
        {
            _pending.Remove(key);
        }

        _totalExpired += expiredKeys.Count;
        return expiredKeys.Count;
    }

    public IReadOnlyList<PrefetchRequest> DequeueBatch(int maxCount, long currentTick)
    {
        if (maxCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCount), "Max count cannot be negative.");
        }
        if (currentTick < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTick), "Current tick cannot be negative.");
        }

        ExpireStale(currentTick);

        int availableSlots = Math.Max(0, _maxInFlight - _inFlight.Count);
        int toDequeue = Math.Min(maxCount, availableSlots);
        if (toDequeue == 0 || _pending.Count == 0)
        {
            return Array.Empty<PrefetchRequest>();
        }

        List<PrefetchRequest> ordered = new(_pending.Values);
        ordered.Sort(static (a, b) =>
        {
            int prioCmp = b.Priority.CompareTo(a.Priority);
            return prioCmp != 0 ? prioCmp : a.SequenceNumber.CompareTo(b.SequenceNumber);
        });

        int count = Math.Min(toDequeue, ordered.Count);
        List<PrefetchRequest> dispatched = new(count);
        for (int i = 0; i < count; i++)
        {
            PrefetchRequest req = ordered[i];
            _pending.Remove(req.PageId.Value);
            _inFlight[req.PageId.Value] = req;
            dispatched.Add(req);
        }

        return dispatched;
    }

    public IReadOnlyList<PrefetchExtentBatch> DequeueCoalescedExtents(int maxPages, long currentTick)
    {
        IReadOnlyList<PrefetchRequest> dispatched = DequeueBatch(maxPages, currentTick);
        if (dispatched.Count == 0)
        {
            return Array.Empty<PrefetchExtentBatch>();
        }

        List<PrefetchRequest> byPage = new(dispatched);
        byPage.Sort(static (a, b) => a.PageId.Value.CompareTo(b.PageId.Value));

        List<PrefetchExtentBatch> extents = new();
        int idx = 0;
        while (idx < byPage.Count)
        {
            PrefetchRequest first = byPage[idx];
            int startPage = first.PageId.Value;
            int prevPage = startPage;
            PrefetchPriority maxPrio = first.Priority;
            List<PageId> pages = new() { first.PageId };
            idx += 1;

            while (idx < byPage.Count && pages.Count < _maxCoalescedReadPages)
            {
                PrefetchRequest next = byPage[idx];
                if (next.PageId.Value != prevPage + 1)
                {
                    break;
                }
                pages.Add(next.PageId);
                if (next.Priority > maxPrio)
                {
                    maxPrio = next.Priority;
                }
                prevPage = next.PageId.Value;
                idx += 1;
            }

            extents.Add(new PrefetchExtentBatch(startPage, pages.Count, maxPrio, pages));
        }

        return extents;
    }

    public bool MarkCompleted(PageId pageId)
    {
        if (!pageId.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), "PageId must be valid.");
        }
        if (_inFlight.Remove(pageId.Value))
        {
            _totalCompleted += 1;
            return true;
        }
        return false;
    }

    public bool CancelPage(PageId pageId)
    {
        if (!pageId.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), "PageId must be valid.");
        }
        if (_pending.Remove(pageId.Value))
        {
            _totalCancelled += 1;
            return true;
        }
        return false;
    }

    public int CancelStream(int streamId)
    {
        if (streamId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(streamId), "StreamId cannot be negative.");
        }

        List<int> toCancel = new();
        foreach (PrefetchRequest request in _pending.Values)
        {
            if (request.StreamId == streamId)
            {
                toCancel.Add(request.PageId.Value);
            }
        }

        foreach (int key in toCancel)
        {
            _pending.Remove(key);
        }
        _totalCancelled += toCancel.Count;
        return toCancel.Count;
    }

    public bool IsPending(PageId pageId)
    {
        if (!pageId.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), "PageId must be valid.");
        }
        return _pending.ContainsKey(pageId.Value);
    }

    public bool IsInFlight(PageId pageId)
    {
        if (!pageId.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), "PageId must be valid.");
        }
        return _inFlight.ContainsKey(pageId.Value);
    }

    public int ClearPending()
    {
        int count = _pending.Count;
        _pending.Clear();
        _totalCancelled += count;
        return count;
    }

    public PrefetchQueueSnapshot GetSnapshot()
    {
        return new PrefetchQueueSnapshot(
            _pending.Count,
            _inFlight.Count,
            _capacity,
            _maxInFlight,
            _totalEnqueued,
            _totalDeduplicated,
            _totalPreempted,
            _totalDroppedFull,
            _totalExpired,
            _totalCompleted,
            _totalCancelled);
    }

    private PrefetchRequest? FindLowestPriorityVictim()
    {
        PrefetchRequest? victim = null;
        foreach (PrefetchRequest candidate in _pending.Values)
        {
            if (victim is null
                || candidate.Priority < victim.Priority
                || (candidate.Priority == victim.Priority && candidate.SequenceNumber < victim.SequenceNumber))
            {
                victim = candidate;
            }
        }
        return victim;
    }
}
