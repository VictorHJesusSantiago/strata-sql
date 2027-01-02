using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.TimeSeries.Rollups;

public enum AnomalySeverity
{
    None,
    Watch,
    Warning,
    Critical
}

public sealed record AnomalyScoreResult(
    DateTimeOffset Timestamp,
    double Value,
    double Mean,
    double StdDev,
    double ZScore,
    double ModifiedZScore,
    AnomalySeverity Severity,
    bool IsAnomaly,
    bool SuppressedByCooldown);

public sealed class AnomalyZScoreDetector
{
    private const double MadScaleConstant = 0.6744897501960817;

    private readonly int _windowSize;
    private readonly int _warmupSamples;
    private readonly double _watchThreshold;
    private readonly double _warningThreshold;
    private readonly double _criticalThreshold;
    private readonly int _cooldownSteps;
    private readonly bool _useModifiedZScore;
    private readonly Queue<double> _window = new Queue<double>();
    private int _remainingCooldown;
    private long _totalEvaluated;
    private long _totalAnomalies;

    public int WindowSize => _windowSize;
    public int WarmupSamples => _warmupSamples;
    public long TotalEvaluated => _totalEvaluated;
    public long TotalAnomalies => _totalAnomalies;
    public int CurrentWindowCount => _window.Count;

    public AnomalyZScoreDetector(
        int windowSize = 30,
        int warmupSamples = 10,
        double watchThreshold = 2.5,
        double warningThreshold = 3.0,
        double criticalThreshold = 4.0,
        int cooldownSteps = 0,
        bool useModifiedZScore = false)
    {
        if (windowSize < 3)
        {
            throw new ArgumentOutOfRangeException(nameof(windowSize), "Window size must be at least 3.");
        }

        if (warmupSamples < 2 || warmupSamples > windowSize)
        {
            throw new ArgumentOutOfRangeException(nameof(warmupSamples), "Warmup samples must be between 2 and window size.");
        }

        if (watchThreshold <= 0 || warningThreshold < watchThreshold || criticalThreshold < warningThreshold)
        {
            throw new ArgumentException("Thresholds must be positive and ordered: watch <= warning <= critical.");
        }

        if (cooldownSteps < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(cooldownSteps), "Cooldown steps cannot be negative.");
        }

        _windowSize = windowSize;
        _warmupSamples = warmupSamples;
        _watchThreshold = watchThreshold;
        _warningThreshold = warningThreshold;
        _criticalThreshold = criticalThreshold;
        _cooldownSteps = cooldownSteps;
        _useModifiedZScore = useModifiedZScore;
    }

    public AnomalyScoreResult Evaluate(DateTimeOffset timestamp, double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            throw new ArgumentException("Sample value must be finite.", nameof(value));
        }

        _totalEvaluated++;
        double mean = 0.0;
        double stdDev = 0.0;
        double zScore = 0.0;
        double modifiedZ = 0.0;
        AnomalySeverity severity = AnomalySeverity.None;
        bool isAnomaly = false;
        bool suppressed = false;

        if (_window.Count >= _warmupSamples)
        {
            double[] snapshot = _window.ToArray();
            (mean, stdDev) = ComputeMeanAndStdDev(snapshot);
            zScore = stdDev > 1e-12
                ? (value - mean) / stdDev
                : (Math.Abs(value - mean) > 1e-12 ? Math.CopySign(double.MaxValue, value - mean) : 0.0);

            modifiedZ = ComputeModifiedZScore(snapshot, value);
            double activeScore = Math.Abs(_useModifiedZScore ? modifiedZ : zScore);
            severity = Classify(activeScore);

            if (severity >= AnomalySeverity.Warning)
            {
                if (_remainingCooldown > 0)
                {
                    suppressed = true;
                }
                else
                {
                    isAnomaly = true;
                    _totalAnomalies++;
                    _remainingCooldown = _cooldownSteps;
                }
            }
        }

        if (_remainingCooldown > 0 && !isAnomaly)
        {
            _remainingCooldown--;
        }

        if (!isAnomaly)
        {
            AppendWindow(value);
        }

        return new AnomalyScoreResult(
            timestamp, value, mean, stdDev, zScore, modifiedZ, severity, isAnomaly, suppressed);
    }

    public IReadOnlyList<AnomalyScoreResult> EvaluateBatch(IEnumerable<(DateTimeOffset Timestamp, double Value)> samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        List<AnomalyScoreResult> results = new List<AnomalyScoreResult>();
        foreach ((DateTimeOffset ts, double val) in samples)
        {
            results.Add(Evaluate(ts, val));
        }
        return results;
    }

    public void Reset()
    {
        _window.Clear();
        _remainingCooldown = 0;
        _totalEvaluated = 0;
        _totalAnomalies = 0;
    }

    private void AppendWindow(double value)
    {
        if (_window.Count == _windowSize)
        {
            _window.Dequeue();
        }
        _window.Enqueue(value);
    }

    private AnomalySeverity Classify(double absScore)
    {
        if (absScore >= _criticalThreshold)
        {
            return AnomalySeverity.Critical;
        }
        if (absScore >= _warningThreshold)
        {
            return AnomalySeverity.Warning;
        }
        if (absScore >= _watchThreshold)
        {
            return AnomalySeverity.Watch;
        }
        return AnomalySeverity.None;
    }

    private static (double Mean, double StdDev) ComputeMeanAndStdDev(double[] values)
    {
        double mean = 0.0;
        double m2 = 0.0;
        for (int i = 0; i < values.Length; i++)
        {
            double delta = values[i] - mean;
            mean += delta / (i + 1);
            m2 += delta * (values[i] - mean);
        }

        double variance = values.Length < 2 ? 0.0 : m2 / (values.Length - 1);
        return (mean, Math.Sqrt(Math.Max(0.0, variance)));
    }

    private static double ComputeModifiedZScore(double[] values, double candidate)
    {
        double median = ComputeMedian(values);
        double[] deviations = values.Select(v => Math.Abs(v - median)).ToArray();
        double mad = ComputeMedian(deviations);
        if (mad <= 1e-12)
        {
            return Math.Abs(candidate - median) > 1e-12 ? Math.CopySign(double.MaxValue, candidate - median) : 0.0;
        }

        return MadScaleConstant * (candidate - median) / mad;
    }

    private static double ComputeMedian(double[] values)
    {
        double[] sorted = (double[])values.Clone();
        Array.Sort(sorted);
        int mid = sorted.Length / 2;
        if (sorted.Length % 2 == 0)
        {
            return (sorted[mid - 1] + sorted[mid]) * 0.5;
        }
        return sorted[mid];
    }
}
