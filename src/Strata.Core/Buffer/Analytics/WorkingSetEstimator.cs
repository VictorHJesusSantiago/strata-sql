using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Storage;

namespace Strata.Core.Buffer.Analytics;

public sealed record MissRatioCurvePoint(
    int CapacityPages,
    long CapacityBytes,
    long PredictedHits,
    long PredictedMisses,
    double PredictedHitRate,
    double PredictedMissRate,
    double MarginalGainPerPage);

public sealed record WorkingSetEstimate(
    int CurrentWindowDistinctPages,
    long CurrentWindowBytes,
    double EwmaDistinctPages,
    int PeakWindowDistinctPages,
    long TotalObservations,
    int RecommendedPoolPages,
    long RecommendedPoolBytes,
    int? KneeCapacityPages,
    bool TargetAchievableWithinTrackedDepth);

/// <summary>
/// Estimates the active database working set via Denning sliding windows and predicts
/// buffer pool miss-ratio curves (MRC) using Mattson LRU stack-distance tracking.
/// </summary>
public sealed class WorkingSetEstimator
{
    public const int DefaultWindowSize = 256;
    public const int DefaultMaxTrackedStackDepth = 2048;
    public const double DefaultEwmaAlpha = 0.2;

    private readonly int _windowSize;
    private readonly int _maxTrackedStackDepth;
    private readonly double _ewmaAlpha;
    private readonly int _pageSizeBytes;
    private readonly Queue<int> _windowQueue = new();
    private readonly Dictionary<int, int> _windowCounts = new();
    private readonly LinkedList<int> _lruStack = new();
    private readonly Dictionary<int, LinkedListNode<int>> _lruIndex = new();
    private readonly long[] _reuseDistanceHistogram;

    private long _totalObservations;
    private long _beyondDepthMisses;
    private int _peakWindowDistinctPages;
    private double _ewmaDistinctPages;

    public WorkingSetEstimator(
        int windowSize = DefaultWindowSize,
        int maxTrackedStackDepth = DefaultMaxTrackedStackDepth,
        double ewmaAlpha = DefaultEwmaAlpha,
        int pageSizeBytes = PageManager.PageSize)
    {
        if (windowSize < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(windowSize), "Window size must be >= 1.");
        }
        if (maxTrackedStackDepth < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(maxTrackedStackDepth), "Max tracked stack depth must be >= 2.");
        }
        if (double.IsNaN(ewmaAlpha) || double.IsInfinity(ewmaAlpha) || ewmaAlpha <= 0.0 || ewmaAlpha > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(ewmaAlpha), "EWMA alpha must be within (0, 1].");
        }
        if (pageSizeBytes < 512)
        {
            throw new ArgumentOutOfRangeException(nameof(pageSizeBytes), "Page size bytes must be >= 512.");
        }

        _windowSize = windowSize;
        _maxTrackedStackDepth = maxTrackedStackDepth;
        _ewmaAlpha = ewmaAlpha;
        _pageSizeBytes = pageSizeBytes;
        _reuseDistanceHistogram = new long[maxTrackedStackDepth];
    }

    public int WindowSize => _windowSize;
    public int MaxTrackedStackDepth => _maxTrackedStackDepth;
    public int PageSizeBytes => _pageSizeBytes;
    public int CurrentWindowDistinctPages => _windowCounts.Count;
    public int PeakWindowDistinctPages => _peakWindowDistinctPages;
    public double EwmaDistinctPages => _ewmaDistinctPages;
    public long TotalObservations => _totalObservations;
    public long BeyondDepthMisses => _beyondDepthMisses;

    public int ObserveAccess(PageId pageId)
    {
        if (!pageId.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), "PageId must be valid.");
        }

        int key = pageId.Value;
        _totalObservations += 1;

        UpdateDenningWindow(key);
        int reuseDistance = UpdateMattsonStack(key);
        if (reuseDistance >= 0)
        {
            _reuseDistanceHistogram[reuseDistance] += 1;
        }
        else
        {
            _beyondDepthMisses += 1;
        }
        return reuseDistance;
    }

    public void ObserveBatch(IEnumerable<PageId> pageIds)
    {
        ArgumentNullException.ThrowIfNull(pageIds);
        foreach (PageId pageId in pageIds)
        {
            ObserveAccess(pageId);
        }
    }

    public double PredictHitRateForCapacity(int capacityPages)
    {
        if (capacityPages < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(capacityPages), "Capacity must be >= 1 page.");
        }
        if (_totalObservations == 0)
        {
            return 0.0;
        }

        long hits = CountPredictedHits(capacityPages);
        return (double)hits / _totalObservations;
    }

    public IReadOnlyList<MissRatioCurvePoint> BuildMissRatioCurve(IEnumerable<int> candidateCapacities)
    {
        ArgumentNullException.ThrowIfNull(candidateCapacities);
        List<int> sorted = candidateCapacities.Distinct().OrderBy(c => c).ToList();
        if (sorted.Count == 0)
        {
            throw new ArgumentException("At least one candidate capacity is required.", nameof(candidateCapacities));
        }

        List<MissRatioCurvePoint> points = new(sorted.Count);
        int prevCapacity = 0;
        double prevHitRate = 0.0;

        foreach (int capacity in sorted)
        {
            if (capacity < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(candidateCapacities), "Candidate capacity must be >= 1.");
            }

            long hits = _totalObservations == 0 ? 0L : CountPredictedHits(capacity);
            long misses = _totalObservations - hits;
            double hitRate = _totalObservations == 0 ? 0.0 : (double)hits / _totalObservations;
            double missRate = _totalObservations == 0 ? 0.0 : 1.0 - hitRate;
            double marginalGain = points.Count == 0
                ? 0.0
                : (hitRate - prevHitRate) / Math.Max(1, capacity - prevCapacity);

            points.Add(new MissRatioCurvePoint(
                capacity,
                (long)capacity * _pageSizeBytes,
                hits,
                misses,
                hitRate,
                missRate,
                marginalGain));

            prevCapacity = capacity;
            prevHitRate = hitRate;
        }

        return points;
    }

    public int RecommendPoolCapacity(double targetHitRate, out bool targetAchievable)
    {
        ValidateTargetHitRate(targetHitRate);
        if (_totalObservations == 0)
        {
            targetAchievable = false;
            return 0;
        }

        long cumulativeHits = 0;
        for (int depth = 0; depth < _maxTrackedStackDepth; depth++)
        {
            cumulativeHits += _reuseDistanceHistogram[depth];
            double hitRate = (double)cumulativeHits / _totalObservations;
            if (hitRate >= targetHitRate)
            {
                targetAchievable = true;
                return depth + 1;
            }
        }

        targetAchievable = false;
        return _maxTrackedStackDepth;
    }

    public int? DetectKneeCapacity(double minMarginalGainPerPage = 0.002)
    {
        if (double.IsNaN(minMarginalGainPerPage) || double.IsInfinity(minMarginalGainPerPage) || minMarginalGainPerPage < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(minMarginalGainPerPage), "Marginal gain threshold must be >= 0.");
        }
        if (_totalObservations == 0)
        {
            return null;
        }

        double maxAchievable = PredictHitRateForCapacity(_maxTrackedStackDepth);
        if (maxAchievable <= 0.0)
        {
            return null;
        }

        int scanLimit = Math.Max(2, Math.Min(_maxTrackedStackDepth, Math.Max(_lruIndex.Count, 2)));
        double halfAchievable = maxAchievable * 0.5;
        int windowStep = Math.Max(1, Math.Min(4, scanLimit / 4));
        long cumulativeHits = 0;

        for (int depth = 0; depth < scanLimit; depth++)
        {
            cumulativeHits += _reuseDistanceHistogram[depth];
            int capacity = depth + 1;
            double currentRate = (double)cumulativeHits / _totalObservations;
            if (currentRate < halfAchievable)
            {
                continue;
            }

            int lookAheadEnd = Math.Min(_maxTrackedStackDepth, capacity + windowStep);
            if (lookAheadEnd <= capacity)
            {
                return capacity;
            }

            double nextRate = PredictHitRateForCapacity(lookAheadEnd);
            double marginal = (nextRate - currentRate) / (lookAheadEnd - capacity);
            if (marginal <= minMarginalGainPerPage)
            {
                return capacity;
            }
        }

        return scanLimit;
    }

    public WorkingSetEstimate EstimateWorkingSet(double targetHitRate = 0.90)
    {
        ValidateTargetHitRate(targetHitRate);
        int recommended = RecommendPoolCapacity(targetHitRate, out bool achievable);
        int? knee = DetectKneeCapacity();
        return new WorkingSetEstimate(
            _windowCounts.Count,
            (long)_windowCounts.Count * _pageSizeBytes,
            _ewmaDistinctPages,
            _peakWindowDistinctPages,
            _totalObservations,
            recommended,
            (long)recommended * _pageSizeBytes,
            knee,
            achievable);
    }

    public void Reset()
    {
        _windowQueue.Clear();
        _windowCounts.Clear();
        _lruStack.Clear();
        _lruIndex.Clear();
        Array.Clear(_reuseDistanceHistogram);
        _totalObservations = 0;
        _beyondDepthMisses = 0;
        _peakWindowDistinctPages = 0;
        _ewmaDistinctPages = 0.0;
    }

    private void UpdateDenningWindow(int pageKey)
    {
        _windowQueue.Enqueue(pageKey);
        _windowCounts.TryGetValue(pageKey, out int existingCount);
        _windowCounts[pageKey] = existingCount + 1;

        if (_windowQueue.Count > _windowSize)
        {
            int evictedKey = _windowQueue.Dequeue();
            int remaining = _windowCounts[evictedKey] - 1;
            if (remaining <= 0)
            {
                _windowCounts.Remove(evictedKey);
            }
            else
            {
                _windowCounts[evictedKey] = remaining;
            }
        }

        int distinct = _windowCounts.Count;
        if (distinct > _peakWindowDistinctPages)
        {
            _peakWindowDistinctPages = distinct;
        }
        _ewmaDistinctPages = _totalObservations == 1
            ? distinct
            : (_ewmaAlpha * distinct) + ((1.0 - _ewmaAlpha) * _ewmaDistinctPages);
    }

    private int UpdateMattsonStack(int pageKey)
    {
        if (_lruIndex.TryGetValue(pageKey, out LinkedListNode<int>? node))
        {
            int distance = 0;
            LinkedListNode<int>? cursor = _lruStack.First;
            while (cursor is not null && !ReferenceEquals(cursor, node))
            {
                distance += 1;
                cursor = cursor.Next;
            }

            _lruStack.Remove(node);
            _lruStack.AddFirst(node);
            return distance;
        }

        LinkedListNode<int> fresh = new(pageKey);
        _lruStack.AddFirst(fresh);
        _lruIndex[pageKey] = fresh;

        if (_lruStack.Count > _maxTrackedStackDepth)
        {
            LinkedListNode<int>? tail = _lruStack.Last;
            if (tail is not null)
            {
                _lruIndex.Remove(tail.Value);
                _lruStack.RemoveLast();
            }
        }

        return -1;
    }

    private long CountPredictedHits(int capacityPages)
    {
        int limit = Math.Min(capacityPages, _maxTrackedStackDepth);
        long hits = 0;
        for (int i = 0; i < limit; i++)
        {
            hits += _reuseDistanceHistogram[i];
        }
        return hits;
    }

    private static void ValidateTargetHitRate(double targetHitRate)
    {
        if (double.IsNaN(targetHitRate) || double.IsInfinity(targetHitRate) || targetHitRate <= 0.0 || targetHitRate > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(targetHitRate), "Target hit rate must be within (0, 1].");
        }
    }
}
