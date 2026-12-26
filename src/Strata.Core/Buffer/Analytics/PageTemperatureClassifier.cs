using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Storage;

namespace Strata.Core.Buffer.Analytics;

public enum PageTemperatureTier : byte
{
    SequentialOnce = 0,
    Cold = 1,
    Cool = 2,
    Warm = 3,
    Hot = 4
}

public sealed record PageTemperatureInfo(
    PageId PageId,
    PageTemperatureTier Tier,
    double DecayedHeatScore,
    long TotalAccesses,
    long WriteAccesses,
    double WriteRatio,
    long LastAccessTick,
    bool IsPinned);

public sealed record TemperatureTierSummary(
    long SnapshotTick,
    int TotalTrackedPages,
    int SequentialOnceCount,
    int ColdCount,
    int CoolCount,
    int WarmCount,
    int HotCount,
    double HotShareRatio,
    double ColdAndScanShareRatio);

/// <summary>
/// Classifies buffer pages into Hot, Warm, Cool, Cold, and SequentialOnce tiers
/// using exponentially decayed frequency-recency scoring and scan-resistance guards.
/// </summary>
public sealed class PageTemperatureClassifier
{
    private sealed class PageHeatEntry
    {
        public PageHeatEntry(PageId pageId, double rawHeat, long lastAccessTick, bool isPinned, bool lastWasSequential)
        {
            PageId = pageId;
            RawHeat = rawHeat;
            LastAccessTick = lastAccessTick;
            IsPinned = isPinned;
            LastWasSequential = lastWasSequential;
        }

        public PageId PageId { get; }
        public double RawHeat { get; set; }
        public long LastAccessTick { get; set; }
        public long TotalAccesses { get; set; }
        public long WriteAccesses { get; set; }
        public bool IsPinned { get; set; }
        public bool LastWasSequential { get; set; }
    }

    private readonly double _halfLifeTicks;
    private readonly double _readWeight;
    private readonly double _writeWeight;
    private readonly double _coolThreshold;
    private readonly double _warmThreshold;
    private readonly double _hotThreshold;
    private readonly double _pinHeatBonus;
    private readonly int _maxTrackedPages;
    private readonly Dictionary<int, PageHeatEntry> _entries = new();

    public PageTemperatureClassifier(
        double halfLifeTicks = 1000.0,
        double readWeight = 1.0,
        double writeWeight = 1.5,
        double coolThreshold = 1.25,
        double warmThreshold = 3.5,
        double hotThreshold = 8.0,
        double pinHeatBonus = 2.0,
        int maxTrackedPages = 16384)
    {
        ValidatePositiveFinite(halfLifeTicks, nameof(halfLifeTicks));
        ValidatePositiveFinite(readWeight, nameof(readWeight));
        ValidatePositiveFinite(writeWeight, nameof(writeWeight));
        ValidatePositiveFinite(coolThreshold, nameof(coolThreshold));
        ValidatePositiveFinite(warmThreshold, nameof(warmThreshold));
        ValidatePositiveFinite(hotThreshold, nameof(hotThreshold));
        if (double.IsNaN(pinHeatBonus) || double.IsInfinity(pinHeatBonus) || pinHeatBonus < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(pinHeatBonus), "Pin bonus must be finite and >= 0.");
        }
        if (warmThreshold <= coolThreshold || hotThreshold <= warmThreshold)
        {
            throw new ArgumentException("Thresholds must satisfy 0 < cool < warm < hot.");
        }
        if (maxTrackedPages < 16)
        {
            throw new ArgumentOutOfRangeException(nameof(maxTrackedPages), "Max tracked pages must be >= 16.");
        }

        _halfLifeTicks = halfLifeTicks;
        _readWeight = readWeight;
        _writeWeight = writeWeight;
        _coolThreshold = coolThreshold;
        _warmThreshold = warmThreshold;
        _hotThreshold = hotThreshold;
        _pinHeatBonus = pinHeatBonus;
        _maxTrackedPages = maxTrackedPages;
    }

    public int TrackedPageCount => _entries.Count;
    public double HalfLifeTicks => _halfLifeTicks;
    public int MaxTrackedPages => _maxTrackedPages;

    public PageTemperatureInfo RecordPageAccess(
        PageId pageId,
        long tick,
        bool isWrite = false,
        bool isSequentialScan = false,
        bool isPinned = false)
    {
        if (!pageId.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), "PageId must be valid.");
        }
        if (tick < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(tick), "Tick cannot be negative.");
        }

        if (_entries.TryGetValue(pageId.Value, out PageHeatEntry? entry))
        {
            long elapsed = Math.Max(0L, tick - entry.LastAccessTick);
            entry.RawHeat = DecayScore(entry.RawHeat, elapsed);
            entry.TotalAccesses += 1;
            if (isWrite)
            {
                entry.WriteAccesses += 1;
            }

            double gain = isWrite ? _writeWeight : _readWeight;
            if (isSequentialScan && entry.TotalAccesses <= 2 && !isWrite)
            {
                gain *= 0.5;
            }

            entry.RawHeat += gain;
            entry.LastAccessTick = Math.Max(entry.LastAccessTick, tick);
            entry.IsPinned = isPinned;
            entry.LastWasSequential = isSequentialScan;
            return BuildInfo(entry, tick);
        }

        if (_entries.Count >= _maxTrackedPages)
        {
            EvictColdestTrackedEntry(tick);
        }

        double initialHeat = isSequentialScan && !isWrite
            ? _readWeight * 0.25
            : (isWrite ? _writeWeight : _readWeight);
        PageHeatEntry fresh = new(pageId, initialHeat, tick, isPinned, isSequentialScan)
        {
            TotalAccesses = 1,
            WriteAccesses = isWrite ? 1L : 0L
        };
        _entries[pageId.Value] = fresh;
        return BuildInfo(fresh, tick);
    }

    public bool TrySetPinned(PageId pageId, bool isPinned)
    {
        if (!pageId.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), "PageId must be valid.");
        }
        if (_entries.TryGetValue(pageId.Value, out PageHeatEntry? entry))
        {
            entry.IsPinned = isPinned;
            return true;
        }
        return false;
    }

    public bool TryClassifyPage(PageId pageId, long currentTick, out PageTemperatureInfo? info)
    {
        if (!pageId.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), "PageId must be valid.");
        }
        if (currentTick < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTick), "Current tick cannot be negative.");
        }

        if (_entries.TryGetValue(pageId.Value, out PageHeatEntry? entry))
        {
            info = BuildInfo(entry, currentTick);
            return true;
        }

        info = null;
        return false;
    }

    public PageTemperatureInfo ClassifyPage(PageId pageId, long currentTick)
    {
        if (!TryClassifyPage(pageId, currentTick, out PageTemperatureInfo? info) || info is null)
        {
            throw new KeyNotFoundException($"PageId {pageId.Value} is not currently tracked.");
        }
        return info;
    }

    public TemperatureTierSummary GetTierSummary(long currentTick)
    {
        if (currentTick < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTick), "Current tick cannot be negative.");
        }

        int seqCount = 0;
        int coldCount = 0;
        int coolCount = 0;
        int warmCount = 0;
        int hotCount = 0;

        foreach (PageHeatEntry entry in _entries.Values)
        {
            PageTemperatureTier tier = ResolveTier(entry, currentTick, out _);
            switch (tier)
            {
                case PageTemperatureTier.SequentialOnce:
                    seqCount += 1;
                    break;
                case PageTemperatureTier.Cold:
                    coldCount += 1;
                    break;
                case PageTemperatureTier.Cool:
                    coolCount += 1;
                    break;
                case PageTemperatureTier.Warm:
                    warmCount += 1;
                    break;
                case PageTemperatureTier.Hot:
                    hotCount += 1;
                    break;
            }
        }

        int total = _entries.Count;
        double hotShare = total == 0 ? 0.0 : (double)hotCount / total;
        double coldAndScanShare = total == 0 ? 0.0 : (double)(seqCount + coldCount) / total;
        return new TemperatureTierSummary(
            currentTick,
            total,
            seqCount,
            coldCount,
            coolCount,
            warmCount,
            hotCount,
            hotShare,
            coldAndScanShare);
    }

    public IReadOnlyList<PageTemperatureInfo> GetHottestPages(long currentTick, int limit)
    {
        ValidateQueryLimit(currentTick, limit);
        if (limit == 0 || _entries.Count == 0)
        {
            return Array.Empty<PageTemperatureInfo>();
        }

        return _entries.Values
            .Select(e => BuildInfo(e, currentTick))
            .OrderByDescending(info => info.DecayedHeatScore)
            .ThenByDescending(info => info.TotalAccesses)
            .ThenBy(info => info.PageId.Value)
            .Take(limit)
            .ToArray();
    }

    public IReadOnlyList<PageTemperatureInfo> GetEvictionCandidates(long currentTick, int limit)
    {
        ValidateQueryLimit(currentTick, limit);
        if (limit == 0 || _entries.Count == 0)
        {
            return Array.Empty<PageTemperatureInfo>();
        }

        return _entries.Values
            .Where(e => !e.IsPinned)
            .Select(e => BuildInfo(e, currentTick))
            .OrderBy(info => (int)info.Tier)
            .ThenBy(info => info.DecayedHeatScore)
            .ThenBy(info => info.LastAccessTick)
            .ThenBy(info => info.PageId.Value)
            .Take(limit)
            .ToArray();
    }

    public int PruneBelowHeat(long currentTick, double minHeatThreshold)
    {
        if (currentTick < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTick), "Current tick cannot be negative.");
        }
        if (double.IsNaN(minHeatThreshold) || double.IsInfinity(minHeatThreshold) || minHeatThreshold < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(minHeatThreshold), "Min heat threshold must be finite and >= 0.");
        }

        List<int> toRemove = new();
        foreach (PageHeatEntry entry in _entries.Values)
        {
            if (entry.IsPinned)
            {
                continue;
            }
            ResolveTier(entry, currentTick, out double effectiveHeat);
            if (effectiveHeat < minHeatThreshold)
            {
                toRemove.Add(entry.PageId.Value);
            }
        }

        foreach (int key in toRemove)
        {
            _entries.Remove(key);
        }
        return toRemove.Count;
    }

    public bool RemovePage(PageId pageId)
    {
        if (!pageId.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), "PageId must be valid.");
        }
        return _entries.Remove(pageId.Value);
    }

    public void Reset()
    {
        _entries.Clear();
    }

    private PageTemperatureInfo BuildInfo(PageHeatEntry entry, long currentTick)
    {
        PageTemperatureTier tier = ResolveTier(entry, currentTick, out double effectiveHeat);
        double writeRatio = entry.TotalAccesses == 0 ? 0.0 : (double)entry.WriteAccesses / entry.TotalAccesses;
        return new PageTemperatureInfo(
            entry.PageId,
            tier,
            effectiveHeat,
            entry.TotalAccesses,
            entry.WriteAccesses,
            writeRatio,
            entry.LastAccessTick,
            entry.IsPinned);
    }

    private PageTemperatureTier ResolveTier(PageHeatEntry entry, long currentTick, out double effectiveHeat)
    {
        long elapsed = Math.Max(0L, currentTick - entry.LastAccessTick);
        double decayed = DecayScore(entry.RawHeat, elapsed);
        effectiveHeat = decayed + (entry.IsPinned ? _pinHeatBonus : 0.0);

        if (entry.TotalAccesses == 1 && entry.LastWasSequential && !entry.IsPinned)
        {
            return PageTemperatureTier.SequentialOnce;
        }
        if (effectiveHeat >= _hotThreshold)
        {
            return PageTemperatureTier.Hot;
        }
        if (effectiveHeat >= _warmThreshold)
        {
            return PageTemperatureTier.Warm;
        }
        if (effectiveHeat >= _coolThreshold)
        {
            return PageTemperatureTier.Cool;
        }
        return PageTemperatureTier.Cold;
    }

    private double DecayScore(double rawHeat, long elapsedTicks)
    {
        if (elapsedTicks <= 0 || rawHeat <= 0.0)
        {
            return rawHeat;
        }
        return rawHeat * Math.Pow(0.5, elapsedTicks / _halfLifeTicks);
    }

    private void EvictColdestTrackedEntry(long currentTick)
    {
        PageHeatEntry? victim = null;
        double lowestScore = double.MaxValue;
        foreach (PageHeatEntry entry in _entries.Values)
        {
            if (entry.IsPinned)
            {
                continue;
            }
            ResolveTier(entry, currentTick, out double score);
            if (victim is null || score < lowestScore || (Math.Abs(score - lowestScore) < 1e-9 && entry.LastAccessTick < victim.LastAccessTick))
            {
                victim = entry;
                lowestScore = score;
            }
        }

        if (victim is not null)
        {
            _entries.Remove(victim.PageId.Value);
        }
        else if (_entries.Count > 0)
        {
            int firstKey = _entries.Keys.First();
            _entries.Remove(firstKey);
        }
    }

    private static void ValidatePositiveFinite(double value, string paramName)
    {
        if (double.IsNaN(value) || double.IsInfinity(value) || value <= 0.0)
        {
            throw new ArgumentOutOfRangeException(paramName, $"{paramName} must be finite and > 0.");
        }
    }

    private static void ValidateQueryLimit(long currentTick, int limit)
    {
        if (currentTick < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTick), "Current tick cannot be negative.");
        }
        if (limit < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "Limit cannot be negative.");
        }
    }
}
