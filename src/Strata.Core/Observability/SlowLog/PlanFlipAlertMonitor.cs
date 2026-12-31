using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Strata.Core.Observability.SlowLog;

public enum PlanFlipSeverity
{
    Info = 0,
    Warning = 1,
    Critical = 2
}

public sealed record PlanPerformanceStats(
    string PlanHash,
    int ExecutionCount,
    double AverageDurationMs,
    double MaxDurationMs,
    DateTimeOffset FirstSeen,
    DateTimeOffset LastSeen);

public sealed record PlanFlipAlert(
    string Fingerprint,
    string PreviousPlanHash,
    string NewPlanHash,
    double PreviousAvgDurationMs,
    double NewDurationMs,
    double DurationDeltaRatio,
    int FlipsInWindow,
    bool IsOscillating,
    PlanFlipSeverity Severity,
    DateTimeOffset Timestamp,
    string Summary);

public sealed class PlanFlipAlertMonitor
{
    private readonly TimeSpan _oscillationWindow;
    private readonly int _oscillationThreshold;
    private readonly double _regressionRatioThreshold;
    private readonly int _maxAlertsRetained;
    private readonly Dictionary<string, FingerprintPlanTracker> _trackers = new(StringComparer.Ordinal);
    private readonly LinkedList<PlanFlipAlert> _alerts = new();
    private readonly Lock _gate = new();

    public PlanFlipAlertMonitor(
        TimeSpan? oscillationWindow = null,
        int oscillationThreshold = 3,
        double regressionRatioThreshold = 1.5,
        int maxAlertsRetained = 256)
    {
        TimeSpan window = oscillationWindow ?? TimeSpan.FromMinutes(10);
        if (window <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(oscillationWindow), "Oscillation window must be positive.");
        }

        if (oscillationThreshold < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(oscillationThreshold), "Oscillation threshold must be at least 2.");
        }

        if (regressionRatioThreshold <= 1.0 || !double.IsFinite(regressionRatioThreshold))
        {
            throw new ArgumentOutOfRangeException(nameof(regressionRatioThreshold), "Regression ratio threshold must be greater than 1.");
        }

        if (maxAlertsRetained <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxAlertsRetained), "Max alerts retained must be positive.");
        }

        _oscillationWindow = window;
        _oscillationThreshold = oscillationThreshold;
        _regressionRatioThreshold = regressionRatioThreshold;
        _maxAlertsRetained = maxAlertsRetained;
    }

    public PlanFlipAlert? RecordExecution(SlowQueryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return RecordExecution(entry.Fingerprint, entry.PlanHash, entry.DurationMs, entry.Timestamp);
    }

    public PlanFlipAlert? RecordExecution(string fingerprint, string planHash, double durationMs, DateTimeOffset timestamp)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fingerprint);
        ArgumentException.ThrowIfNullOrWhiteSpace(planHash);

        if (durationMs < 0.0 || !double.IsFinite(durationMs))
        {
            throw new ArgumentOutOfRangeException(nameof(durationMs), "Duration must be a finite non-negative number.");
        }

        lock (_gate)
        {
            if (!_trackers.TryGetValue(fingerprint, out FingerprintPlanTracker? tracker))
            {
                tracker = new FingerprintPlanTracker(planHash);
                tracker.RecordStats(planHash, durationMs, timestamp);
                _trackers[fingerprint] = tracker;
                return null;
            }

            if (string.Equals(tracker.ActivePlanHash, planHash, StringComparison.Ordinal))
            {
                tracker.RecordStats(planHash, durationMs, timestamp);
                return null;
            }

            string previousPlan = tracker.ActivePlanHash;
            double previousAvg = tracker.GetAverageDuration(previousPlan);
            tracker.ActivePlanHash = planHash;
            tracker.RecordStats(planHash, durationMs, timestamp);
            tracker.FlipTimestamps.Enqueue(timestamp);
            PruneOldFlips(tracker.FlipTimestamps, timestamp);

            int flipsInWindow = tracker.FlipTimestamps.Count;
            bool isOscillating = flipsInWindow >= _oscillationThreshold;
            double ratio = previousAvg > 1e-9 ? durationMs / previousAvg : 1.0;
            bool regressed = ratio >= _regressionRatioThreshold;

            PlanFlipSeverity severity = PlanFlipSeverity.Info;
            if (isOscillating && regressed)
            {
                severity = PlanFlipSeverity.Critical;
            }
            else if (isOscillating || regressed)
            {
                severity = PlanFlipSeverity.Warning;
            }

            string summary = isOscillating
                ? $"Plan oscillating ({flipsInWindow} flips in window): {previousPlan} -> {planHash} ({ratio:F2}x avg)."
                : $"Plan changed: {previousPlan} -> {planHash} ({durationMs:F2}ms vs {previousAvg:F2}ms avg, {ratio:F2}x).";

            var alert = new PlanFlipAlert(
                fingerprint,
                previousPlan,
                planHash,
                previousAvg,
                durationMs,
                ratio,
                flipsInWindow,
                isOscillating,
                severity,
                timestamp,
                summary);

            _alerts.AddFirst(alert);
            while (_alerts.Count > _maxAlertsRetained)
            {
                _alerts.RemoveLast();
            }

            return alert;
        }
    }

    public IReadOnlyList<PlanPerformanceStats> GetPlanStats(string fingerprint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fingerprint);

        lock (_gate)
        {
            if (!_trackers.TryGetValue(fingerprint, out FingerprintPlanTracker? tracker))
            {
                return Array.Empty<PlanPerformanceStats>();
            }

            return tracker.StatsByPlan.Values
                .Select(s => new PlanPerformanceStats(
                    s.PlanHash,
                    s.ExecutionCount,
                    s.ExecutionCount > 0 ? s.TotalDurationMs / s.ExecutionCount : 0.0,
                    s.MaxDurationMs,
                    s.FirstSeen,
                    s.LastSeen))
                .OrderByDescending(s => s.ExecutionCount)
                .ThenBy(s => s.PlanHash, StringComparer.Ordinal)
                .ToList();
        }
    }

    public IReadOnlyList<PlanFlipAlert> GetAlerts(string? fingerprint = null, int maxCount = 100)
    {
        if (maxCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCount), "Maximum count cannot be negative.");
        }

        lock (_gate)
        {
            var results = new List<PlanFlipAlert>();
            foreach (PlanFlipAlert alert in _alerts)
            {
                if (results.Count >= maxCount)
                {
                    break;
                }

                if (fingerprint is null || string.Equals(alert.Fingerprint, fingerprint, StringComparison.Ordinal))
                {
                    results.Add(alert);
                }
            }

            return results;
        }
    }

    public int GetActiveFlipCount(string fingerprint, DateTimeOffset asOf)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fingerprint);

        lock (_gate)
        {
            if (!_trackers.TryGetValue(fingerprint, out FingerprintPlanTracker? tracker))
            {
                return 0;
            }

            PruneOldFlips(tracker.FlipTimestamps, asOf);
            return tracker.FlipTimestamps.Count;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _trackers.Clear();
            _alerts.Clear();
        }
    }

    private void PruneOldFlips(Queue<DateTimeOffset> flips, DateTimeOffset referenceTime)
    {
        DateTimeOffset cutoff = referenceTime - _oscillationWindow;
        while (flips.Count > 0 && flips.Peek() < cutoff)
        {
            flips.Dequeue();
        }
    }

    private sealed class MutablePlanStats
    {
        public MutablePlanStats(string planHash, DateTimeOffset firstSeen)
        {
            PlanHash = planHash;
            FirstSeen = firstSeen;
            LastSeen = firstSeen;
        }

        public string PlanHash { get; }

        public int ExecutionCount { get; set; }

        public double TotalDurationMs { get; set; }

        public double MaxDurationMs { get; set; }

        public DateTimeOffset FirstSeen { get; set; }

        public DateTimeOffset LastSeen { get; set; }
    }

    private sealed class FingerprintPlanTracker
    {
        public FingerprintPlanTracker(string initialPlanHash)
        {
            ActivePlanHash = initialPlanHash;
        }

        public string ActivePlanHash { get; set; }

        public Dictionary<string, MutablePlanStats> StatsByPlan { get; } = new(StringComparer.Ordinal);

        public Queue<DateTimeOffset> FlipTimestamps { get; } = new();

        public void RecordStats(string planHash, double durationMs, DateTimeOffset timestamp)
        {
            if (!StatsByPlan.TryGetValue(planHash, out MutablePlanStats? stats))
            {
                stats = new MutablePlanStats(planHash, timestamp);
                StatsByPlan[planHash] = stats;
            }

            stats.ExecutionCount++;
            stats.TotalDurationMs += durationMs;
            if (durationMs > stats.MaxDurationMs)
            {
                stats.MaxDurationMs = durationMs;
            }

            if (timestamp < stats.FirstSeen)
            {
                stats.FirstSeen = timestamp;
            }

            if (timestamp > stats.LastSeen)
            {
                stats.LastSeen = timestamp;
            }
        }

        public double GetAverageDuration(string planHash)
        {
            if (StatsByPlan.TryGetValue(planHash, out MutablePlanStats? stats) && stats.ExecutionCount > 0)
            {
                return stats.TotalDurationMs / stats.ExecutionCount;
            }

            return 0.0;
        }
    }
}
