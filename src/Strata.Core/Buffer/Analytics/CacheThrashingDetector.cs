using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Storage;

namespace Strata.Core.Buffer.Analytics;

public enum ThrashingSeverity : byte
{
    None = 0,
    Mild = 1,
    Moderate = 2,
    Severe = 3,
    Critical = 4
}

public enum ThrashingPattern : byte
{
    Healthy = 0,
    CapacityUndersized = 1,
    SequentialScanPollution = 2,
    PinContention = 3,
    CyclicOscillation = 4
}

public sealed record PrematureEvictionRecord(
    PageId PageId,
    int ReFaultCount,
    long LastEvictionTick,
    long LastReFaultTick,
    long EvictionDistance);

public sealed record ThrashingAssessment(
    long SnapshotTick,
    ThrashingSeverity Severity,
    ThrashingPattern PrimaryPattern,
    double ThrashingScore,
    double WindowMissRate,
    double GhostHitRate,
    double EvictionTurnoverRate,
    double DirtyEvictionRatio,
    double PinnedOccupancyRatio,
    long WindowFetches,
    long WindowMisses,
    long WindowEvictions,
    long PrematureReFaults,
    string DiagnosticSummary);

/// <summary>
/// Detects buffer pool thrashing, premature eviction oscillations, sequential scan
/// pollution, and pin contention using ghost eviction history and sliding churn windows.
/// </summary>
public sealed class CacheThrashingDetector
{
    private readonly record struct FetchOutcome(bool IsHit, bool IsPrematureReFault, bool IsSequentialScan);
    private readonly record struct EvictionOutcome(bool WasDirty);
    private readonly record struct GhostEntry(long EvictionTick, long EvictionSequence);

    private sealed class MutableReFaultTracker
    {
        public MutableReFaultTracker(PageId pageId)
        {
            PageId = pageId;
        }

        public PageId PageId { get; }
        public int ReFaultCount { get; set; }
        public long LastEvictionTick { get; set; }
        public long LastReFaultTick { get; set; }
        public long LastEvictionDistance { get; set; }
    }

    private readonly int _poolCapacityPages;
    private readonly int _windowSizeFetches;
    private readonly int _maxGhostEntries;
    private readonly long _prematureWindowTicks;
    private readonly int _prematureEvictionSpan;

    private readonly Queue<FetchOutcome> _fetchWindow = new();
    private readonly Queue<EvictionOutcome> _evictionWindow = new();
    private readonly Queue<(int PageKey, long Sequence)> _ghostOrder = new();
    private readonly Dictionary<int, GhostEntry> _ghostMap = new();
    private readonly Dictionary<int, MutableReFaultTracker> _reFaultTrackers = new();

    private long _evictionSequence;
    private long _windowHits;
    private long _windowMisses;
    private long _windowPrematureReFaults;
    private long _windowSequentialMisses;
    private long _windowDirtyEvictions;
    private long _totalPrematureReFaults;
    private int _currentPinnedFrames;

    public CacheThrashingDetector(
        int poolCapacityPages,
        int windowSizeFetches = 128,
        int maxGhostEntries = 256,
        long prematureWindowTicks = 500,
        int? prematureEvictionSpan = null)
    {
        if (poolCapacityPages < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(poolCapacityPages), "Pool capacity must be >= 2 pages.");
        }
        if (windowSizeFetches < 8)
        {
            throw new ArgumentOutOfRangeException(nameof(windowSizeFetches), "Window size must be >= 8 fetches.");
        }
        if (maxGhostEntries < 4)
        {
            throw new ArgumentOutOfRangeException(nameof(maxGhostEntries), "Max ghost entries must be >= 4.");
        }
        if (prematureWindowTicks < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(prematureWindowTicks), "Premature window ticks must be >= 1.");
        }

        int resolvedSpan = prematureEvictionSpan ?? Math.Max(poolCapacityPages, 16);
        if (resolvedSpan < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(prematureEvictionSpan), "Premature eviction span must be >= 1.");
        }

        _poolCapacityPages = poolCapacityPages;
        _windowSizeFetches = windowSizeFetches;
        _maxGhostEntries = maxGhostEntries;
        _prematureWindowTicks = prematureWindowTicks;
        _prematureEvictionSpan = resolvedSpan;
    }

    public int PoolCapacityPages => _poolCapacityPages;
    public int GhostEntryCount => _ghostMap.Count;
    public long TotalPrematureReFaults => _totalPrematureReFaults;
    public int CurrentPinnedFrames => _currentPinnedFrames;

    public bool RecordFetch(PageId pageId, bool isHit, long tick, bool isSequentialScan = false)
    {
        if (!pageId.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), "PageId must be valid.");
        }
        if (tick < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(tick), "Tick cannot be negative.");
        }

        bool isPrematureReFault = false;
        if (!isHit && _ghostMap.TryGetValue(pageId.Value, out GhostEntry ghost))
        {
            long tickDelta = Math.Max(0L, tick - ghost.EvictionTick);
            long evictDelta = _evictionSequence - ghost.EvictionSequence;
            if (tickDelta <= _prematureWindowTicks || evictDelta <= _prematureEvictionSpan)
            {
                isPrematureReFault = true;
                _totalPrematureReFaults += 1;
                TrackPrematureReFault(pageId, ghost.EvictionTick, tick, evictDelta);
            }
            _ghostMap.Remove(pageId.Value);
        }

        FetchOutcome outcome = new(isHit, isPrematureReFault, isSequentialScan);
        _fetchWindow.Enqueue(outcome);
        if (outcome.IsHit)
        {
            _windowHits += 1;
        }
        else
        {
            _windowMisses += 1;
            if (outcome.IsPrematureReFault)
            {
                _windowPrematureReFaults += 1;
            }
            if (outcome.IsSequentialScan)
            {
                _windowSequentialMisses += 1;
            }
        }

        if (_fetchWindow.Count > _windowSizeFetches)
        {
            FetchOutcome dropped = _fetchWindow.Dequeue();
            if (dropped.IsHit)
            {
                _windowHits -= 1;
            }
            else
            {
                _windowMisses -= 1;
                if (dropped.IsPrematureReFault)
                {
                    _windowPrematureReFaults -= 1;
                }
                if (dropped.IsSequentialScan)
                {
                    _windowSequentialMisses -= 1;
                }
            }
        }

        return isPrematureReFault;
    }

    public void RecordEviction(PageId pageId, long tick, bool wasDirty = false)
    {
        if (!pageId.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), "PageId must be valid.");
        }
        if (tick < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(tick), "Tick cannot be negative.");
        }

        _evictionSequence += 1;
        _ghostMap[pageId.Value] = new GhostEntry(tick, _evictionSequence);
        _ghostOrder.Enqueue((pageId.Value, _evictionSequence));

        while (_ghostOrder.Count > _maxGhostEntries)
        {
            (int evictedKey, long evictedSeq) = _ghostOrder.Dequeue();
            if (_ghostMap.TryGetValue(evictedKey, out GhostEntry current) && current.EvictionSequence == evictedSeq)
            {
                _ghostMap.Remove(evictedKey);
            }
        }

        EvictionOutcome outcome = new(wasDirty);
        _evictionWindow.Enqueue(outcome);
        if (outcome.WasDirty)
        {
            _windowDirtyEvictions += 1;
        }

        if (_evictionWindow.Count > _windowSizeFetches)
        {
            EvictionOutcome dropped = _evictionWindow.Dequeue();
            if (dropped.WasDirty)
            {
                _windowDirtyEvictions -= 1;
            }
        }
    }

    public void UpdatePinnedFrameCount(int pinnedFrames)
    {
        if (pinnedFrames < 0 || pinnedFrames > _poolCapacityPages)
        {
            throw new ArgumentOutOfRangeException(
                nameof(pinnedFrames),
                $"Pinned frames ({pinnedFrames}) must be in [0..{_poolCapacityPages}].");
        }
        _currentPinnedFrames = pinnedFrames;
    }

    public ThrashingAssessment Evaluate(long currentTick)
    {
        if (currentTick < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTick), "Current tick cannot be negative.");
        }

        long windowFetches = _fetchWindow.Count;
        long windowEvictions = _evictionWindow.Count;
        double missRate = windowFetches == 0 ? 0.0 : (double)_windowMisses / windowFetches;
        double ghostHitRate = _windowMisses == 0 ? 0.0 : (double)_windowPrematureReFaults / _windowMisses;
        double turnoverRate = (double)windowEvictions / _poolCapacityPages;
        double dirtyRatio = windowEvictions == 0 ? 0.0 : (double)_windowDirtyEvictions / windowEvictions;
        double pinnedRatio = (double)_currentPinnedFrames / _poolCapacityPages;
        double seqMissRatio = _windowMisses == 0 ? 0.0 : (double)_windowSequentialMisses / _windowMisses;

        double rawScore =
            (0.40 * ghostHitRate) +
            (0.25 * Math.Min(1.0, turnoverRate / 2.0)) +
            (0.20 * missRate) +
            (0.15 * Math.Max(pinnedRatio, dirtyRatio * 0.5));

        double confidence = windowFetches >= 4 || pinnedRatio >= 0.85
            ? 1.0
            : windowFetches / 4.0;
        double thrashingScore = Math.Clamp(rawScore * confidence, 0.0, 1.0);
        if (pinnedRatio >= 0.90)
        {
            thrashingScore = Math.Max(thrashingScore, 0.75);
        }

        ThrashingSeverity severity = ResolveSeverity(thrashingScore);
        ThrashingPattern pattern = ResolvePattern(severity, pinnedRatio, seqMissRatio, ghostHitRate);
        string summary = BuildSummary(severity, pattern, thrashingScore, missRate, ghostHitRate, turnoverRate);

        return new ThrashingAssessment(
            currentTick,
            severity,
            pattern,
            thrashingScore,
            missRate,
            ghostHitRate,
            turnoverRate,
            dirtyRatio,
            pinnedRatio,
            windowFetches,
            _windowMisses,
            windowEvictions,
            _windowPrematureReFaults,
            summary);
    }

    public IReadOnlyList<PrematureEvictionRecord> GetPrematurelyEvictedPages(int maxResults = 10)
    {
        if (maxResults < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxResults), "Max results cannot be negative.");
        }
        if (maxResults == 0 || _reFaultTrackers.Count == 0)
        {
            return Array.Empty<PrematureEvictionRecord>();
        }

        return _reFaultTrackers.Values
            .Select(t => new PrematureEvictionRecord(
                t.PageId,
                t.ReFaultCount,
                t.LastEvictionTick,
                t.LastReFaultTick,
                t.LastEvictionDistance))
            .OrderByDescending(r => r.ReFaultCount)
            .ThenByDescending(r => r.LastReFaultTick)
            .ThenBy(r => r.PageId.Value)
            .Take(maxResults)
            .ToArray();
    }

    public void Reset()
    {
        _fetchWindow.Clear();
        _evictionWindow.Clear();
        _ghostOrder.Clear();
        _ghostMap.Clear();
        _reFaultTrackers.Clear();
        _evictionSequence = 0;
        _windowHits = 0;
        _windowMisses = 0;
        _windowPrematureReFaults = 0;
        _windowSequentialMisses = 0;
        _windowDirtyEvictions = 0;
        _totalPrematureReFaults = 0;
        _currentPinnedFrames = 0;
    }

    private void TrackPrematureReFault(PageId pageId, long lastEvictionTick, long reFaultTick, long evictionDistance)
    {
        if (!_reFaultTrackers.TryGetValue(pageId.Value, out MutableReFaultTracker? tracker))
        {
            if (_reFaultTrackers.Count >= _maxGhostEntries)
            {
                int oldestKey = _reFaultTrackers.Values
                    .OrderBy(t => t.LastReFaultTick)
                    .First()
                    .PageId.Value;
                _reFaultTrackers.Remove(oldestKey);
            }
            tracker = new MutableReFaultTracker(pageId);
            _reFaultTrackers[pageId.Value] = tracker;
        }

        tracker.ReFaultCount += 1;
        tracker.LastEvictionTick = lastEvictionTick;
        tracker.LastReFaultTick = reFaultTick;
        tracker.LastEvictionDistance = evictionDistance;
    }

    private ThrashingPattern ResolvePattern(
        ThrashingSeverity severity,
        double pinnedRatio,
        double seqMissRatio,
        double ghostHitRate)
    {
        if (severity == ThrashingSeverity.None)
        {
            return ThrashingPattern.Healthy;
        }
        if (pinnedRatio >= 0.75)
        {
            return ThrashingPattern.PinContention;
        }
        if (seqMissRatio >= 0.55 && ghostHitRate < 0.50)
        {
            return ThrashingPattern.SequentialScanPollution;
        }
        int maxReFaults = _reFaultTrackers.Count == 0
            ? 0
            : _reFaultTrackers.Values.Max(t => t.ReFaultCount);
        if (maxReFaults >= 2 && ghostHitRate >= 0.35)
        {
            return ThrashingPattern.CyclicOscillation;
        }
        return ThrashingPattern.CapacityUndersized;
    }

    private static ThrashingSeverity ResolveSeverity(double score)
    {
        if (score >= 0.80)
        {
            return ThrashingSeverity.Critical;
        }
        if (score >= 0.60)
        {
            return ThrashingSeverity.Severe;
        }
        if (score >= 0.40)
        {
            return ThrashingSeverity.Moderate;
        }
        if (score >= 0.20)
        {
            return ThrashingSeverity.Mild;
        }
        return ThrashingSeverity.None;
    }

    private static string BuildSummary(
        ThrashingSeverity severity,
        ThrashingPattern pattern,
        double score,
        double missRate,
        double ghostHitRate,
        double turnoverRate)
    {
        if (severity == ThrashingSeverity.None)
        {
            return $"Buffer cache healthy (score={score:F2}, missRate={missRate:P1}).";
        }
        return $"{severity} thrashing ({pattern}): score={score:F2}, missRate={missRate:P1}, ghostHitRate={ghostHitRate:P1}, turnover={turnoverRate:F2}x.";
    }
}
