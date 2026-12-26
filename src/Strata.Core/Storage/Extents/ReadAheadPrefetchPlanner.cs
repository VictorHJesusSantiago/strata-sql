using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Storage;

namespace Strata.Core.Storage.Extents;

public enum AccessPatternKind : byte
{
    Random = 0,
    SequentialForward = 1,
    SequentialBackward = 2,
    Strided = 3
}

public readonly record struct PageRangeRun(int StartPage, int PageCount);

public sealed record PrefetchPlan(
    int StreamId,
    AccessPatternKind Pattern,
    int Stride,
    IReadOnlyList<PageId> PagesToPrefetch,
    int EffectiveDepth,
    bool ThrottledByPressure);

public sealed record PrefetchStreamStats(
    int StreamId,
    AccessPatternKind LastPattern,
    int CurrentDepth,
    long TotalObservations,
    long TotalPrefetchedPages,
    long PrefetchHits,
    long PrefetchWaste,
    double AccuracyRatio);

public sealed class ReadAheadPrefetchPlanner
{
    private sealed class StreamTracker
    {
        public List<int> History { get; } = new();
        public Queue<int> PendingOrder { get; } = new();
        public HashSet<int> PendingSet { get; } = new();
        public AccessPatternKind LastPattern { get; set; }
        public int CurrentDepth { get; set; }
        public long TotalObservations { get; set; }
        public long TotalPrefetchedPages { get; set; }
        public long PrefetchHits { get; set; }
        public long PrefetchWaste { get; set; }
    }

    private readonly int _minSequentialStreak;
    private readonly int _initialPrefetchDepth;
    private readonly int _maxPrefetchDepth;
    private readonly int _pagesPerExtent;
    private readonly int _maxStride;
    private readonly int _historyCapacity;
    private readonly Dictionary<int, StreamTracker> _streams = new();

    public ReadAheadPrefetchPlanner(
        int minSequentialStreak = 3,
        int initialPrefetchDepth = 4,
        int maxPrefetchDepth = 32,
        int pagesPerExtent = 8,
        int maxStride = 16,
        int historyCapacity = 16)
    {
        if (minSequentialStreak < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(minSequentialStreak), "Sequential streak must be >= 2.");
        }
        if (initialPrefetchDepth < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(initialPrefetchDepth), "Initial depth must be >= 1.");
        }
        if (maxPrefetchDepth < initialPrefetchDepth)
        {
            throw new ArgumentOutOfRangeException(nameof(maxPrefetchDepth), "Max depth must be >= initial depth.");
        }
        if (pagesPerExtent < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(pagesPerExtent), "Pages per extent must be >= 1.");
        }
        if (maxStride < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(maxStride), "Max stride must be >= 2.");
        }
        if (historyCapacity < minSequentialStreak)
        {
            throw new ArgumentOutOfRangeException(nameof(historyCapacity), "History capacity must cover streak.");
        }

        _minSequentialStreak = minSequentialStreak;
        _initialPrefetchDepth = initialPrefetchDepth;
        _maxPrefetchDepth = maxPrefetchDepth;
        _pagesPerExtent = pagesPerExtent;
        _maxStride = maxStride;
        _historyCapacity = historyCapacity;
    }

    public PrefetchPlan ObserveRead(
        int streamId,
        PageId pageId,
        int totalPagesInRelation,
        int freeBufferFrames,
        Func<PageId, bool>? isAlreadyBuffered = null)
    {
        if (streamId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(streamId), "StreamId cannot be negative.");
        }
        if (!pageId.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), "PageId must be valid.");
        }
        if (totalPagesInRelation <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(totalPagesInRelation), "Relation must contain >= 1 page.");
        }
        if (pageId.Value >= totalPagesInRelation)
        {
            throw new ArgumentOutOfRangeException(
                nameof(pageId),
                $"PageId {pageId.Value} exceeds relation size {totalPagesInRelation}.");
        }
        if (freeBufferFrames < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(freeBufferFrames), "Free buffer frames cannot be negative.");
        }

        if (!_streams.TryGetValue(streamId, out StreamTracker? tracker))
        {
            tracker = new StreamTracker();
            _streams[streamId] = tracker;
        }

        tracker.TotalObservations += 1;
        if (tracker.PendingSet.Remove(pageId.Value))
        {
            tracker.PrefetchHits += 1;
        }
        ExpireStalePendingPredictions(tracker);

        tracker.History.Add(pageId.Value);
        if (tracker.History.Count > _historyCapacity)
        {
            tracker.History.RemoveAt(0);
        }

        AccessPatternKind pattern = DetectPattern(tracker.History, out int stride);
        if (pattern == AccessPatternKind.Random)
        {
            tracker.LastPattern = AccessPatternKind.Random;
            tracker.CurrentDepth = 0;
            return new PrefetchPlan(streamId, AccessPatternKind.Random, 0, Array.Empty<PageId>(), 0, false);
        }

        int desiredDepth = ComputeDesiredDepth(tracker, pattern);
        bool throttledByPressure = false;
        int pressureLimit = freeBufferFrames <= 1 ? 0 : Math.Max(1, freeBufferFrames / 2);
        if (desiredDepth > pressureLimit)
        {
            desiredDepth = pressureLimit;
            throttledByPressure = true;
        }

        tracker.LastPattern = pattern;
        tracker.CurrentDepth = desiredDepth;

        if (desiredDepth == 0)
        {
            return new PrefetchPlan(streamId, pattern, stride, Array.Empty<PageId>(), 0, throttledByPressure);
        }

        List<int> rawCandidates = BuildCandidatePages(
            pageId.Value,
            pattern,
            stride,
            desiredDepth,
            totalPagesInRelation,
            !throttledByPressure);

        List<PageId> planned = new(rawCandidates.Count);
        foreach (int candidate in rawCandidates)
        {
            PageId candidatePage = new(candidate);
            if (tracker.PendingSet.Contains(candidate))
            {
                continue;
            }
            if (isAlreadyBuffered is not null && isAlreadyBuffered(candidatePage))
            {
                continue;
            }
            tracker.PendingSet.Add(candidate);
            tracker.PendingOrder.Enqueue(candidate);
            tracker.TotalPrefetchedPages += 1;
            planned.Add(candidatePage);
        }

        return new PrefetchPlan(streamId, pattern, stride, planned, desiredDepth, throttledByPressure);
    }

    public void NotifyBufferEviction(int streamId, PageId pageId)
    {
        if (!_streams.TryGetValue(streamId, out StreamTracker? tracker))
        {
            return;
        }
        if (tracker.PendingSet.Remove(pageId.Value))
        {
            tracker.PrefetchWaste += 1;
        }
    }

    public PrefetchStreamStats GetStreamStats(int streamId)
    {
        if (!_streams.TryGetValue(streamId, out StreamTracker? tracker))
        {
            throw new StrataStorageException("ST1230", $"Prefetch stream {streamId} has no recorded observations.");
        }
        long resolved = tracker.PrefetchHits + tracker.PrefetchWaste;
        double accuracy = resolved == 0 ? 1.0 : (double)tracker.PrefetchHits / resolved;
        return new PrefetchStreamStats(
            streamId,
            tracker.LastPattern,
            tracker.CurrentDepth,
            tracker.TotalObservations,
            tracker.TotalPrefetchedPages,
            tracker.PrefetchHits,
            tracker.PrefetchWaste,
            accuracy);
    }

    public bool ResetStream(int streamId) => _streams.Remove(streamId);

    public static IReadOnlyList<PageRangeRun> MergeAdjacentRanges(IReadOnlyList<PageId> pages, int maxGapPages = 0)
    {
        ArgumentNullException.ThrowIfNull(pages);
        if (maxGapPages < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxGapPages), "Gap tolerance cannot be negative.");
        }

        int[] sorted = pages
            .Where(static p => p.IsValid)
            .Select(static p => p.Value)
            .Distinct()
            .OrderBy(static v => v)
            .ToArray();

        if (sorted.Length == 0)
        {
            return Array.Empty<PageRangeRun>();
        }

        List<PageRangeRun> merged = new();
        int runStart = sorted[0];
        int runEnd = sorted[0];

        for (int i = 1; i < sorted.Length; i++)
        {
            int next = sorted[i];
            if (next - runEnd - 1 <= maxGapPages)
            {
                runEnd = next;
            }
            else
            {
                merged.Add(new PageRangeRun(runStart, runEnd - runStart + 1));
                runStart = next;
                runEnd = next;
            }
        }
        merged.Add(new PageRangeRun(runStart, runEnd - runStart + 1));
        return merged;
    }

    private AccessPatternKind DetectPattern(List<int> history, out int stride)
    {
        if (history.Count < _minSequentialStreak)
        {
            stride = 0;
            return AccessPatternKind.Random;
        }

        int startIdx = history.Count - _minSequentialStreak;
        int expectedDelta = history[startIdx + 1] - history[startIdx];
        if (expectedDelta == 0 || Math.Abs(expectedDelta) > _maxStride)
        {
            stride = 0;
            return AccessPatternKind.Random;
        }

        for (int i = startIdx + 1; i < history.Count - 1; i++)
        {
            if (history[i + 1] - history[i] != expectedDelta)
            {
                stride = 0;
                return AccessPatternKind.Random;
            }
        }

        stride = expectedDelta;
        if (expectedDelta == 1)
        {
            return AccessPatternKind.SequentialForward;
        }
        if (expectedDelta == -1)
        {
            return AccessPatternKind.SequentialBackward;
        }
        return AccessPatternKind.Strided;
    }

    private int ComputeDesiredDepth(StreamTracker tracker, AccessPatternKind pattern)
    {
        int nextDepth = tracker.LastPattern == pattern && tracker.CurrentDepth > 0
            ? Math.Min(_maxPrefetchDepth, tracker.CurrentDepth * 2)
            : _initialPrefetchDepth;

        long resolved = tracker.PrefetchHits + tracker.PrefetchWaste;
        if (resolved >= 8)
        {
            double wasteRatio = (double)tracker.PrefetchWaste / resolved;
            if (wasteRatio > 0.65)
            {
                nextDepth = Math.Max(1, nextDepth / 2);
            }
        }
        return nextDepth;
    }

    private List<int> BuildCandidatePages(
        int currentPage,
        AccessPatternKind pattern,
        int stride,
        int desiredDepth,
        int totalPagesInRelation,
        bool alignToExtent)
    {
        List<int> candidates = new(desiredDepth);
        if (pattern == AccessPatternKind.SequentialForward)
        {
            int start = currentPage + 1;
            int targetEnd = Math.Min(totalPagesInRelation, start + desiredDepth);
            if (alignToExtent && desiredDepth >= _pagesPerExtent && targetEnd < totalPagesInRelation)
            {
                int alignedEnd = ((targetEnd + _pagesPerExtent - 1) / _pagesPerExtent) * _pagesPerExtent;
                int maxAllowedEnd = Math.Min(totalPagesInRelation, start + _maxPrefetchDepth);
                targetEnd = Math.Min(alignedEnd, maxAllowedEnd);
            }
            for (int p = start; p < targetEnd; p++)
            {
                candidates.Add(p);
            }
        }
        else if (pattern == AccessPatternKind.SequentialBackward)
        {
            int start = Math.Max(0, currentPage - desiredDepth);
            for (int p = start; p < currentPage; p++)
            {
                candidates.Add(p);
            }
        }
        else if (pattern == AccessPatternKind.Strided)
        {
            for (int step = 1; step <= desiredDepth; step++)
            {
                long next = (long)currentPage + (long)step * stride;
                if (next < 0 || next >= totalPagesInRelation)
                {
                    break;
                }
                candidates.Add((int)next);
            }
        }
        return candidates;
    }

    private void ExpireStalePendingPredictions(StreamTracker tracker)
    {
        int maxPending = _maxPrefetchDepth * 2;
        while (tracker.PendingOrder.Count > maxPending)
        {
            int stale = tracker.PendingOrder.Dequeue();
            if (tracker.PendingSet.Remove(stale))
            {
                tracker.PrefetchWaste += 1;
            }
        }
    }
}
