using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Optimizer.Feedback;

public enum MemoryGrantState
{
    Stable,
    UnderGranted,
    OverGranted,
    DisabledOscillating
}

public sealed record MemoryExecutionSample(
    string QueryFingerprint,
    double GrantedMb,
    double PeakUsedMb,
    double SpilledMb,
    DateTimeOffset ExecutedAtUtc);

public sealed record MemoryGrantDecision(
    string QueryFingerprint,
    double PreviousGrantMb,
    double RecommendedGrantMb,
    double UtilizationRatio,
    double SpilledMb,
    MemoryGrantState State,
    int ConsecutiveAdjustments,
    bool FeedbackDisabled);

public sealed class MemoryGrantFeedbackLoop
{
    private sealed class GrantTracker
    {
        public string QueryFingerprint { get; init; } = string.Empty;
        public List<double> DemandHistoryMb { get; } = new();
        public double CurrentGrantMb { get; set; }
        public int LastAdjustmentSign { get; set; }
        public int OscillationCount { get; set; }
        public int ConsecutiveAdjustments { get; set; }
        public bool Disabled { get; set; }
        public MemoryGrantDecision? LastDecision { get; set; }
    }

    private readonly Dictionary<string, GrantTracker> _trackers = new(StringComparer.Ordinal);
    private readonly double _minGrantMb;
    private readonly double _maxGrantMb;
    private readonly double _wasteUtilizationThreshold;
    private readonly double _headroomMultiplier;
    private readonly double _spillSafetyMultiplier;
    private readonly int _maxOscillations;
    private readonly int _historyWindowSize;

    public MemoryGrantFeedbackLoop(
        double minGrantMb = 4.0,
        double maxGrantMb = 32768.0,
        double wasteUtilizationThreshold = 0.5,
        double headroomMultiplier = 1.25,
        double spillSafetyMultiplier = 1.5,
        int maxOscillations = 3,
        int historyWindowSize = 20)
    {
        if (minGrantMb <= 0.0 || double.IsNaN(minGrantMb))
        {
            throw new ArgumentOutOfRangeException(nameof(minGrantMb), "Min grant must be positive.");
        }

        if (maxGrantMb < minGrantMb || double.IsNaN(maxGrantMb))
        {
            throw new ArgumentOutOfRangeException(nameof(maxGrantMb), "Max grant must be >= min grant.");
        }

        if (wasteUtilizationThreshold <= 0.0 || wasteUtilizationThreshold >= 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(wasteUtilizationThreshold), "Threshold must be in (0, 1).");
        }

        if (headroomMultiplier < 1.0 || spillSafetyMultiplier < 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(headroomMultiplier), "Multipliers must be >= 1.0.");
        }

        if (maxOscillations < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxOscillations), "Max oscillations must be >= 1.");
        }

        if (historyWindowSize < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(historyWindowSize), "History window must be >= 2.");
        }

        _minGrantMb = minGrantMb;
        _maxGrantMb = maxGrantMb;
        _wasteUtilizationThreshold = wasteUtilizationThreshold;
        _headroomMultiplier = headroomMultiplier;
        _spillSafetyMultiplier = spillSafetyMultiplier;
        _maxOscillations = maxOscillations;
        _historyWindowSize = historyWindowSize;
    }

    public MemoryGrantDecision RecordExecution(MemoryExecutionSample sample)
    {
        ArgumentNullException.ThrowIfNull(sample);
        if (string.IsNullOrWhiteSpace(sample.QueryFingerprint))
        {
            throw new ArgumentException("Query fingerprint cannot be empty.", nameof(sample));
        }

        if (sample.GrantedMb <= 0.0 || sample.PeakUsedMb < 0.0 || sample.SpilledMb < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(sample), "Memory values must be valid and granted > 0.");
        }

        if (!_trackers.TryGetValue(sample.QueryFingerprint, out var tracker))
        {
            tracker = new GrantTracker
            {
                QueryFingerprint = sample.QueryFingerprint,
                CurrentGrantMb = Math.Clamp(sample.GrantedMb, _minGrantMb, _maxGrantMb)
            };
            _trackers[sample.QueryFingerprint] = tracker;
        }

        var effectiveDemand = sample.PeakUsedMb + (sample.SpilledMb * _spillSafetyMultiplier);
        tracker.DemandHistoryMb.Add(effectiveDemand);
        if (tracker.DemandHistoryMb.Count > _historyWindowSize)
        {
            tracker.DemandHistoryMb.RemoveAt(0);
        }

        var utilization = sample.PeakUsedMb / sample.GrantedMb;
        if (tracker.Disabled)
        {
            var safeBaseline = Math.Clamp(
                ComputePercentile(tracker.DemandHistoryMb, 95.0) * _headroomMultiplier,
                _minGrantMb,
                _maxGrantMb);
            tracker.CurrentGrantMb = safeBaseline;
            var disabledDecision = new MemoryGrantDecision(
                sample.QueryFingerprint,
                sample.GrantedMb,
                safeBaseline,
                utilization,
                sample.SpilledMb,
                MemoryGrantState.DisabledOscillating,
                tracker.ConsecutiveAdjustments,
                FeedbackDisabled: true);
            tracker.LastDecision = disabledDecision;
            return disabledDecision;
        }

        MemoryGrantState state;
        double recommendedMb;
        int adjustmentSign = 0;

        if (sample.SpilledMb > 0.0 || utilization > 0.98)
        {
            state = MemoryGrantState.UnderGranted;
            var grownFromDemand = effectiveDemand * _headroomMultiplier;
            var minimumStepUp = sample.GrantedMb * 1.25;
            recommendedMb = Math.Clamp(Math.Max(grownFromDemand, minimumStepUp), _minGrantMb, _maxGrantMb);
            adjustmentSign = 1;
        }
        else if (utilization < _wasteUtilizationThreshold)
        {
            state = MemoryGrantState.OverGranted;
            var targetMb = Math.Max(sample.PeakUsedMb * _headroomMultiplier, _minGrantMb);
            var boundedShrink = sample.GrantedMb - ((sample.GrantedMb - targetMb) * 0.65);
            recommendedMb = Math.Clamp(boundedShrink, _minGrantMb, _maxGrantMb);
            if (Math.Abs(recommendedMb - sample.GrantedMb) > 0.25)
            {
                adjustmentSign = -1;
            }
            else
            {
                state = MemoryGrantState.Stable;
                recommendedMb = sample.GrantedMb;
            }
        }
        else
        {
            state = MemoryGrantState.Stable;
            recommendedMb = Math.Clamp(sample.GrantedMb, _minGrantMb, _maxGrantMb);
        }

        if (adjustmentSign != 0)
        {
            if (tracker.LastAdjustmentSign != 0 && adjustmentSign != tracker.LastAdjustmentSign)
            {
                tracker.OscillationCount++;
            }

            tracker.LastAdjustmentSign = adjustmentSign;
            tracker.ConsecutiveAdjustments++;
        }
        else
        {
            tracker.ConsecutiveAdjustments = 0;
        }

        if (tracker.OscillationCount >= _maxOscillations)
        {
            tracker.Disabled = true;
            state = MemoryGrantState.DisabledOscillating;
            recommendedMb = Math.Clamp(
                ComputePercentile(tracker.DemandHistoryMb, 95.0) * _headroomMultiplier,
                _minGrantMb,
                _maxGrantMb);
        }

        tracker.CurrentGrantMb = recommendedMb;
        var decision = new MemoryGrantDecision(
            sample.QueryFingerprint,
            sample.GrantedMb,
            recommendedMb,
            utilization,
            sample.SpilledMb,
            state,
            tracker.ConsecutiveAdjustments,
            tracker.Disabled);
        tracker.LastDecision = decision;
        return decision;
    }

    public double RecommendGrantMb(string queryFingerprint, double defaultEstimateMb)
    {
        if (defaultEstimateMb <= 0.0 || double.IsNaN(defaultEstimateMb))
        {
            throw new ArgumentOutOfRangeException(nameof(defaultEstimateMb), "Default estimate must be positive.");
        }

        if (!_trackers.TryGetValue(queryFingerprint, out var tracker))
        {
            return Math.Clamp(defaultEstimateMb, _minGrantMb, _maxGrantMb);
        }

        return tracker.CurrentGrantMb;
    }

    public MemoryGrantDecision? GetDecision(string queryFingerprint)
    {
        return _trackers.TryGetValue(queryFingerprint, out var tracker) ? tracker.LastDecision : null;
    }

    public bool Reset(string queryFingerprint)
    {
        return _trackers.Remove(queryFingerprint);
    }

    public static double ComputePercentile(IReadOnlyList<double> values, double percentile)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Count == 0)
        {
            return 0.0;
        }

        if (percentile < 0.0 || percentile > 100.0 || double.IsNaN(percentile))
        {
            throw new ArgumentOutOfRangeException(nameof(percentile), "Percentile must be in [0, 100].");
        }

        var sorted = values.OrderBy(v => v).ToList();
        if (sorted.Count == 1)
        {
            return sorted[0];
        }

        var rank = (percentile / 100.0) * (sorted.Count - 1);
        var lower = (int)Math.Floor(rank);
        var upper = (int)Math.Ceiling(rank);
        var weight = rank - lower;
        return sorted[lower] + ((sorted[upper] - sorted[lower]) * weight);
    }
}
