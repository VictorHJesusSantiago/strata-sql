using System;
using System.Collections.Generic;
using System.Threading;

namespace Strata.Core.Observability.SlowLog;

public enum RegressionSeverity
{
    None = 0,
    Warning = 1,
    Critical = 2
}

public sealed record RegressionReport(
    string Fingerprint,
    double ObservedDurationMs,
    double BaselineEwmaMs,
    double BaselineStdDevMs,
    double RatioToBaseline,
    double ZScore,
    int SampleCount,
    RegressionSeverity Severity,
    DateTimeOffset Timestamp,
    string Reason);

public sealed record RegressionDetectorOptions(
    double EwmaAlpha = 0.2,
    int MinBaselineSamples = 5,
    double WarningRatioThreshold = 1.8,
    double CriticalRatioThreshold = 3.0,
    double WarningZScoreThreshold = 2.5,
    double CriticalZScoreThreshold = 4.0,
    double MinAbsoluteDeltaMs = 5.0,
    int MaxRecentRegressions = 256)
{
    public void Validate()
    {
        if (EwmaAlpha <= 0.0 || EwmaAlpha >= 1.0 || !double.IsFinite(EwmaAlpha))
        {
            throw new ArgumentOutOfRangeException(nameof(EwmaAlpha), "EWMA alpha must be strictly between 0 and 1.");
        }

        if (MinBaselineSamples < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(MinBaselineSamples), "Minimum baseline samples must be at least 1.");
        }

        if (WarningRatioThreshold <= 1.0 || !double.IsFinite(WarningRatioThreshold))
        {
            throw new ArgumentOutOfRangeException(nameof(WarningRatioThreshold), "Warning ratio threshold must be greater than 1.");
        }

        if (CriticalRatioThreshold < WarningRatioThreshold || !double.IsFinite(CriticalRatioThreshold))
        {
            throw new ArgumentOutOfRangeException(nameof(CriticalRatioThreshold), "Critical ratio threshold must be >= warning threshold.");
        }

        if (WarningZScoreThreshold <= 0.0 || !double.IsFinite(WarningZScoreThreshold))
        {
            throw new ArgumentOutOfRangeException(nameof(WarningZScoreThreshold), "Warning z-score threshold must be positive.");
        }

        if (CriticalZScoreThreshold < WarningZScoreThreshold || !double.IsFinite(CriticalZScoreThreshold))
        {
            throw new ArgumentOutOfRangeException(nameof(CriticalZScoreThreshold), "Critical z-score threshold must be >= warning threshold.");
        }

        if (MinAbsoluteDeltaMs < 0.0 || !double.IsFinite(MinAbsoluteDeltaMs))
        {
            throw new ArgumentOutOfRangeException(nameof(MinAbsoluteDeltaMs), "Minimum absolute delta must be non-negative.");
        }

        if (MaxRecentRegressions <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxRecentRegressions), "Max recent regressions must be positive.");
        }
    }
}

public sealed class ExecutionRegressionDetector
{
    private readonly RegressionDetectorOptions _options;
    private readonly Dictionary<string, BaselineState> _baselines = new(StringComparer.Ordinal);
    private readonly LinkedList<RegressionReport> _recentRegressions = new();
    private readonly Lock _gate = new();

    public ExecutionRegressionDetector(RegressionDetectorOptions? options = null)
    {
        _options = options ?? new RegressionDetectorOptions();
        _options.Validate();
    }

    public RegressionDetectorOptions Options => _options;

    public RegressionReport Observe(SlowQueryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return Observe(entry.Fingerprint, entry.DurationMs, entry.Timestamp);
    }

    public RegressionReport Observe(string fingerprint, double durationMs, DateTimeOffset timestamp)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fingerprint);

        if (durationMs < 0.0 || !double.IsFinite(durationMs))
        {
            throw new ArgumentOutOfRangeException(nameof(durationMs), "Duration must be a finite non-negative number.");
        }

        lock (_gate)
        {
            if (!_baselines.TryGetValue(fingerprint, out BaselineState? state))
            {
                state = new BaselineState(durationMs);
                _baselines[fingerprint] = state;
                return new RegressionReport(
                    fingerprint,
                    durationMs,
                    durationMs,
                    0.0,
                    1.0,
                    0.0,
                    1,
                    RegressionSeverity.None,
                    timestamp,
                    "Initialized baseline from first observation.");
            }

            double prevMean = state.EwmaMean;
            double prevStdDev = Math.Sqrt(Math.Max(state.EwmaVariance, 0.0));
            int prevCount = state.SampleCount;

            RegressionSeverity severity = RegressionSeverity.None;
            double ratio = prevMean > 1e-9 ? durationMs / prevMean : (durationMs > 0.0 ? double.PositiveInfinity : 1.0);
            double delta = durationMs - prevMean;
            double zScore = prevStdDev > 1e-9 ? delta / prevStdDev : (delta > 0.0 ? double.PositiveInfinity : 0.0);
            string reason = "Within baseline expectations.";

            if (prevCount >= _options.MinBaselineSamples && delta >= _options.MinAbsoluteDeltaMs)
            {
                bool criticalRatio = ratio >= _options.CriticalRatioThreshold;
                bool criticalZ = zScore >= _options.CriticalZScoreThreshold && prevStdDev > 1e-9;
                bool warningRatio = ratio >= _options.WarningRatioThreshold;
                bool warningZ = zScore >= _options.WarningZScoreThreshold && prevStdDev > 1e-9;

                if (criticalRatio || criticalZ)
                {
                    severity = RegressionSeverity.Critical;
                    reason = criticalRatio
                        ? $"Duration {durationMs:F2}ms is {ratio:F2}x baseline {prevMean:F2}ms."
                        : $"Duration {durationMs:F2}ms exceeded baseline {prevMean:F2}ms by z-score {zScore:F2}.";
                }
                else if (warningRatio || warningZ)
                {
                    severity = RegressionSeverity.Warning;
                    reason = warningRatio
                        ? $"Duration {durationMs:F2}ms is {ratio:F2}x baseline {prevMean:F2}ms."
                        : $"Duration {durationMs:F2}ms exceeded baseline {prevMean:F2}ms by z-score {zScore:F2}.";
                }
            }
            else if (prevCount < _options.MinBaselineSamples)
            {
                reason = $"Warming up baseline ({prevCount}/{_options.MinBaselineSamples} samples).";
            }

            if (severity != RegressionSeverity.Critical)
            {
                state.Update(durationMs, _options.EwmaAlpha);
            }
            else
            {
                state.SampleCount++;
            }

            double reportedZ = double.IsFinite(zScore) ? zScore : 0.0;
            double reportedRatio = double.IsFinite(ratio) ? ratio : 0.0;

            var report = new RegressionReport(
                fingerprint,
                durationMs,
                prevMean,
                prevStdDev,
                reportedRatio,
                reportedZ,
                prevCount,
                severity,
                timestamp,
                reason);

            if (severity != RegressionSeverity.None)
            {
                _recentRegressions.AddFirst(report);
                while (_recentRegressions.Count > _options.MaxRecentRegressions)
                {
                    _recentRegressions.RemoveLast();
                }
            }

            return report;
        }
    }

    public bool TryGetBaseline(string fingerprint, out double ewmaMs, out double stdDevMs, out int sampleCount)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fingerprint);

        lock (_gate)
        {
            if (_baselines.TryGetValue(fingerprint, out BaselineState? state))
            {
                ewmaMs = state.EwmaMean;
                stdDevMs = Math.Sqrt(Math.Max(state.EwmaVariance, 0.0));
                sampleCount = state.SampleCount;
                return true;
            }

            ewmaMs = 0.0;
            stdDevMs = 0.0;
            sampleCount = 0;
            return false;
        }
    }

    public IReadOnlyList<RegressionReport> GetRecentRegressions(int maxCount = 50)
    {
        if (maxCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCount), "Maximum count cannot be negative.");
        }

        lock (_gate)
        {
            var result = new List<RegressionReport>(Math.Min(maxCount, _recentRegressions.Count));
            foreach (RegressionReport report in _recentRegressions)
            {
                if (result.Count >= maxCount)
                {
                    break;
                }

                result.Add(report);
            }

            return result;
        }
    }

    public void ResetFingerprint(string fingerprint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fingerprint);

        lock (_gate)
        {
            _baselines.Remove(fingerprint);
        }
    }

    public void ResetAll()
    {
        lock (_gate)
        {
            _baselines.Clear();
            _recentRegressions.Clear();
        }
    }

    private sealed class BaselineState
    {
        public BaselineState(double initialValue)
        {
            EwmaMean = initialValue;
            EwmaVariance = 0.0;
            SampleCount = 1;
        }

        public double EwmaMean { get; private set; }

        public double EwmaVariance { get; private set; }

        public int SampleCount { get; set; }

        public void Update(double value, double alpha)
        {
            double diff = value - EwmaMean;
            double newMean = EwmaMean + alpha * diff;
            double newVariance = (1.0 - alpha) * (EwmaVariance + alpha * diff * diff);
            EwmaMean = newMean;
            EwmaVariance = Math.Max(newVariance, 0.0);
            SampleCount++;
        }
    }
}
