using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Observability.Metrics;

public enum AlertOperator
{
    GreaterThan,
    GreaterThanOrEqual,
    LessThan,
    LessThanOrEqual,
    Equal,
    NotEqual
}

public enum AlertSeverity
{
    Info,
    Warning,
    Critical
}

public enum AlertState
{
    Inactive,
    Pending,
    Firing,
    Resolved
}

public sealed record AlertRule(
    string Name,
    string MetricName,
    AlertOperator Operator,
    double Threshold,
    AlertSeverity Severity,
    TimeSpan ForDuration,
    TimeSpan CooldownDuration,
    IReadOnlyDictionary<string, string>? RequiredLabels = null,
    double? HistogramQuantile = null,
    string Description = "");

public sealed record AlertEvaluationEvent(
    string RuleName,
    string MetricName,
    string SeriesFingerprint,
    AlertSeverity Severity,
    AlertState State,
    bool StateChanged,
    double ObservedValue,
    double Threshold,
    DateTimeOffset? ActiveSinceUtc,
    DateTimeOffset EvaluatedUtc,
    string Message);

public sealed class AlertThresholdEvaluator
{
    private readonly object _sync = new();
    private readonly Dictionary<string, AlertRule> _rules = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AlertSeriesTracker> _states = new(StringComparer.Ordinal);

    public void AddRule(AlertRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ValidateRule(rule);

        lock (_sync)
        {
            if (_rules.ContainsKey(rule.Name))
            {
                throw new InvalidOperationException($"Alert rule '{rule.Name}' is already registered.");
            }

            _rules[rule.Name] = rule;
        }
    }

    public bool RemoveRule(string ruleName)
    {
        if (string.IsNullOrWhiteSpace(ruleName))
        {
            return false;
        }

        lock (_sync)
        {
            bool removed = _rules.Remove(ruleName);
            if (removed)
            {
                string prefix = ruleName + "|";
                List<string> staleKeys = _states.Keys
                    .Where(k => k.StartsWith(prefix, StringComparison.Ordinal))
                    .ToList();
                foreach (string key in staleKeys)
                {
                    _states.Remove(key);
                }
            }

            return removed;
        }
    }

    public IReadOnlyList<AlertEvaluationEvent> Evaluate(
        CounterGaugeHistogramRegistry registry,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(registry);
        return Evaluate(registry.Snapshot(), nowUtc);
    }

    public IReadOnlyList<AlertEvaluationEvent> Evaluate(
        IReadOnlyList<MetricFamilySnapshot> families,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(families);
        Dictionary<string, MetricFamilySnapshot> familyMap = families.ToDictionary(f => f.Name, StringComparer.Ordinal);
        List<AlertEvaluationEvent> events = new();

        lock (_sync)
        {
            foreach (AlertRule rule in _rules.Values.OrderBy(r => r.Name, StringComparer.Ordinal))
            {
                if (!familyMap.TryGetValue(rule.MetricName, out MetricFamilySnapshot? family))
                {
                    continue;
                }

                foreach (MetricSeriesSnapshot series in family.Series)
                {
                    if (!LabelsMatch(series.Labels, rule.RequiredLabels))
                    {
                        continue;
                    }

                    double observed = ExtractObservedValue(series, rule);
                    bool conditionMet = Compare(observed, rule.Operator, rule.Threshold);
                    string seriesKey = CounterGaugeHistogramRegistry.BuildSeriesKey(series.Labels);
                    string fingerprint = $"{rule.Name}|{seriesKey}";

                    if (!_states.TryGetValue(fingerprint, out AlertSeriesTracker? tracker))
                    {
                        tracker = new AlertSeriesTracker();
                        _states[fingerprint] = tracker;
                    }

                    AlertEvaluationEvent evaluation = TransitionState(rule, seriesKey, tracker, observed, conditionMet, nowUtc);
                    events.Add(evaluation);
                }
            }
        }

        return events;
    }

    public static double EstimateHistogramQuantile(HistogramSnapshot histogram, double quantile)
    {
        ArgumentNullException.ThrowIfNull(histogram);
        if (double.IsNaN(quantile) || quantile < 0.0 || quantile > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(quantile), quantile, "Quantile must be between 0.0 and 1.0.");
        }

        if (histogram.Count == 0)
        {
            return 0.0;
        }

        double rank = quantile * histogram.Count;
        long previousCount = 0;
        double previousBound = 0.0;

        for (int i = 0; i < histogram.BucketBounds.Count; i++)
        {
            long bucketCount = histogram.CumulativeCounts[i];
            double upperBound = histogram.BucketBounds[i];
            if (bucketCount >= rank)
            {
                long countInBucket = bucketCount - previousCount;
                if (countInBucket <= 0)
                {
                    return upperBound;
                }

                double fraction = (rank - previousCount) / countInBucket;
                return previousBound + ((upperBound - previousBound) * fraction);
            }

            previousCount = bucketCount;
            previousBound = upperBound;
        }

        return histogram.Max;
    }

    public static bool Compare(double observed, AlertOperator op, double threshold) => op switch
    {
        AlertOperator.GreaterThan => observed > threshold,
        AlertOperator.GreaterThanOrEqual => observed >= threshold,
        AlertOperator.LessThan => observed < threshold,
        AlertOperator.LessThanOrEqual => observed <= threshold,
        AlertOperator.Equal => Math.Abs(observed - threshold) <= 1e-9,
        AlertOperator.NotEqual => Math.Abs(observed - threshold) > 1e-9,
        _ => throw new ArgumentOutOfRangeException(nameof(op), op, "Unsupported alert operator.")
    };

    private static AlertEvaluationEvent TransitionState(
        AlertRule rule,
        string seriesKey,
        AlertSeriesTracker tracker,
        double observed,
        bool conditionMet,
        DateTimeOffset nowUtc)
    {
        AlertState previous = tracker.State;

        if (conditionMet)
        {
            if (tracker.State == AlertState.Resolved &&
                tracker.ResolvedAtUtc.HasValue &&
                rule.CooldownDuration > TimeSpan.Zero &&
                nowUtc - tracker.ResolvedAtUtc.Value < rule.CooldownDuration)
            {
                return BuildEvent(rule, seriesKey, tracker, observed, stateChanged: false, nowUtc,
                    $"Suppressed during cooldown until {(tracker.ResolvedAtUtc.Value + rule.CooldownDuration):O}");
            }

            if (tracker.State == AlertState.Inactive || tracker.State == AlertState.Resolved)
            {
                tracker.PendingSinceUtc = nowUtc;
                tracker.State = rule.ForDuration <= TimeSpan.Zero ? AlertState.Firing : AlertState.Pending;
                if (tracker.State == AlertState.Firing)
                {
                    tracker.FiringSinceUtc = nowUtc;
                }
            }
            else if (tracker.State == AlertState.Pending &&
                     tracker.PendingSinceUtc.HasValue &&
                     nowUtc - tracker.PendingSinceUtc.Value >= rule.ForDuration)
            {
                tracker.State = AlertState.Firing;
                tracker.FiringSinceUtc = nowUtc;
            }
        }
        else
        {
            if (tracker.State == AlertState.Firing)
            {
                tracker.State = AlertState.Resolved;
                tracker.ResolvedAtUtc = nowUtc;
                tracker.PendingSinceUtc = null;
                tracker.FiringSinceUtc = null;
            }
            else if (tracker.State == AlertState.Pending)
            {
                tracker.State = AlertState.Inactive;
                tracker.PendingSinceUtc = null;
            }
        }

        bool changed = tracker.State != previous;
        string message = string.IsNullOrEmpty(rule.Description)
            ? $"{rule.Name}: {observed:G6} {rule.Operator} {rule.Threshold:G6} => {tracker.State}"
            : $"{rule.Description} ({observed:G6} {rule.Operator} {rule.Threshold:G6} => {tracker.State})";
        return BuildEvent(rule, seriesKey, tracker, observed, changed, nowUtc, message);
    }

    private static AlertEvaluationEvent BuildEvent(
        AlertRule rule,
        string seriesKey,
        AlertSeriesTracker tracker,
        double observed,
        bool stateChanged,
        DateTimeOffset nowUtc,
        string message) =>
        new(
            rule.Name,
            rule.MetricName,
            seriesKey,
            rule.Severity,
            tracker.State,
            stateChanged,
            observed,
            rule.Threshold,
            tracker.FiringSinceUtc ?? tracker.PendingSinceUtc,
            nowUtc,
            message);

    private static double ExtractObservedValue(MetricSeriesSnapshot series, AlertRule rule)
    {
        if (rule.HistogramQuantile.HasValue)
        {
            if (series.Kind != MetricKind.Histogram || series.Histogram is null)
            {
                throw new InvalidOperationException(
                    $"Alert rule '{rule.Name}' specifies a histogram quantile for non-histogram metric '{rule.MetricName}'.");
            }

            return EstimateHistogramQuantile(series.Histogram, rule.HistogramQuantile.Value);
        }

        return series.Value;
    }

    private static bool LabelsMatch(
        IReadOnlyDictionary<string, string> seriesLabels,
        IReadOnlyDictionary<string, string>? requiredLabels)
    {
        if (requiredLabels is null || requiredLabels.Count == 0)
        {
            return true;
        }

        foreach (KeyValuePair<string, string> required in requiredLabels)
        {
            if (!seriesLabels.TryGetValue(required.Key, out string? actual) ||
                !string.Equals(actual, required.Value, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static void ValidateRule(AlertRule rule)
    {
        if (string.IsNullOrWhiteSpace(rule.Name))
        {
            throw new ArgumentException("Alert rule name cannot be null or whitespace.", nameof(rule));
        }

        CounterGaugeHistogramRegistry.ValidateMetricName(rule.MetricName);

        if (double.IsNaN(rule.Threshold) || double.IsInfinity(rule.Threshold))
        {
            throw new ArgumentOutOfRangeException(nameof(rule), "Alert threshold must be finite.");
        }

        if (rule.ForDuration < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(rule), "ForDuration cannot be negative.");
        }

        if (rule.CooldownDuration < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(rule), "CooldownDuration cannot be negative.");
        }

        if (rule.HistogramQuantile.HasValue &&
            (double.IsNaN(rule.HistogramQuantile.Value) ||
             rule.HistogramQuantile.Value < 0.0 ||
             rule.HistogramQuantile.Value > 1.0))
        {
            throw new ArgumentOutOfRangeException(nameof(rule), "HistogramQuantile must be between 0.0 and 1.0.");
        }
    }

    private sealed class AlertSeriesTracker
    {
        public AlertState State { get; set; } = AlertState.Inactive;

        public DateTimeOffset? PendingSinceUtc { get; set; }

        public DateTimeOffset? FiringSinceUtc { get; set; }

        public DateTimeOffset? ResolvedAtUtc { get; set; }
    }
}
