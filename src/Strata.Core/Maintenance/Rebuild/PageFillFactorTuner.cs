using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Maintenance.Rebuild;

public sealed record TableWorkloadSample(
    string TableName,
    double PageSplitRate,
    double InPageUpdateRatio,
    double SequentialInsertRatio,
    double BloatRatio,
    double ReadScanRatio,
    long ObservedWrites);

public sealed record FillFactorRecommendation(
    string TableName,
    int CurrentFillFactor,
    int RecommendedFillFactor,
    double SmoothedSplitRate,
    double SmoothedUpdateRatio,
    bool Changed,
    string Reason);

public sealed class PageFillFactorTuner
{
    private sealed class SmoothedWorkload
    {
        public double SplitRate { get; set; }
        public double UpdateRatio { get; set; }
        public double SequentialInsertRatio { get; set; }
        public double BloatRatio { get; set; }
        public double ReadScanRatio { get; set; }
        public long CumulativeWrites { get; set; }
        public int SampleCount { get; set; }
    }

    private readonly Dictionary<string, SmoothedWorkload> _state = new(StringComparer.Ordinal);
    private readonly int _minFillFactor;
    private readonly int _maxFillFactor;
    private readonly double _smoothingAlpha;
    private readonly int _hysteresisStep;
    private readonly long _minWritesThreshold;
    private readonly int _maxAdjustmentPerStep;

    public PageFillFactorTuner(
        int minFillFactor = 50,
        int maxFillFactor = 100,
        double smoothingAlpha = 0.35,
        int hysteresisStep = 2,
        long minWritesThreshold = 100,
        int maxAdjustmentPerStep = 15)
    {
        if (minFillFactor is < 10 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(minFillFactor), "Minimum fill factor must be in [10, 100].");
        }

        if (maxFillFactor < minFillFactor || maxFillFactor > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(maxFillFactor), "Maximum fill factor must be in [minFillFactor, 100].");
        }

        if (smoothingAlpha <= 0.0 || smoothingAlpha > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(smoothingAlpha), "Smoothing alpha must be in (0.0, 1.0].");
        }

        if (hysteresisStep < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(hysteresisStep), "Hysteresis step must be non-negative.");
        }

        if (minWritesThreshold < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minWritesThreshold), "Minimum writes threshold must be non-negative.");
        }

        if (maxAdjustmentPerStep <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxAdjustmentPerStep), "Max adjustment per step must be positive.");
        }

        _minFillFactor = minFillFactor;
        _maxFillFactor = maxFillFactor;
        _smoothingAlpha = smoothingAlpha;
        _hysteresisStep = hysteresisStep;
        _minWritesThreshold = minWritesThreshold;
        _maxAdjustmentPerStep = maxAdjustmentPerStep;
    }

    public FillFactorRecommendation Recommend(TableWorkloadSample sample, int currentFillFactor)
    {
        ValidateSample(sample);
        if (currentFillFactor is < 10 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(currentFillFactor), "Current fill factor must be in [10, 100].");
        }

        SmoothedWorkload state = UpdateState(sample);
        if (state.CumulativeWrites < _minWritesThreshold)
        {
            return new FillFactorRecommendation(
                sample.TableName,
                currentFillFactor,
                currentFillFactor,
                state.SplitRate,
                state.UpdateRatio,
                false,
                "Insufficient write volume to justify fill factor change.");
        }

        double rawTarget = 90.0;
        List<string> reasons = [];

        if (state.SplitRate > 0.05)
        {
            double splitPenalty = Math.Min(35.0, (state.SplitRate - 0.02) * 140.0);
            rawTarget -= splitPenalty;
            reasons.Add("high page split rate");
        }

        if (state.UpdateRatio > 0.25)
        {
            double updatePenalty = Math.Min(20.0, (state.UpdateRatio - 0.20) * 35.0);
            rawTarget -= updatePenalty;
            reasons.Add("update-heavy workload");
        }

        if (state.SequentialInsertRatio > 0.70)
        {
            double seqBonus = Math.Min(10.0, (state.SequentialInsertRatio - 0.65) * 28.0);
            rawTarget += seqBonus;
            reasons.Add("sequential append pattern");
        }

        if (state.ReadScanRatio > 0.65 && state.SplitRate < 0.05)
        {
            rawTarget += Math.Min(8.0, (state.ReadScanRatio - 0.60) * 20.0);
            reasons.Add("scan-dominated workload");
        }

        if (state.BloatRatio > 0.30 && state.SplitRate < 0.08)
        {
            rawTarget += Math.Min(6.0, (state.BloatRatio - 0.25) * 15.0);
            reasons.Add("elevated bloat ratio");
        }

        int clampedTarget = Math.Clamp((int)Math.Round(rawTarget), _minFillFactor, _maxFillFactor);
        int delta = clampedTarget - currentFillFactor;

        if (Math.Abs(delta) < _hysteresisStep)
        {
            return new FillFactorRecommendation(
                sample.TableName,
                currentFillFactor,
                currentFillFactor,
                state.SplitRate,
                state.UpdateRatio,
                false,
                "Change within hysteresis deadband; holding current fill factor.");
        }

        int boundedDelta = Math.Clamp(delta, -_maxAdjustmentPerStep, _maxAdjustmentPerStep);
        int recommended = Math.Clamp(currentFillFactor + boundedDelta, _minFillFactor, _maxFillFactor);
        bool changed = recommended != currentFillFactor;
        string reason = reasons.Count == 0
            ? "Balanced workload tuned toward default density."
            : $"Adjusted for {string.Join(", ", reasons)}.";

        return new FillFactorRecommendation(
            sample.TableName,
            currentFillFactor,
            recommended,
            state.SplitRate,
            state.UpdateRatio,
            changed,
            reason);
    }

    public IReadOnlyList<FillFactorRecommendation> RecommendBatch(
        IEnumerable<TableWorkloadSample> samples,
        IReadOnlyDictionary<string, int> currentFillFactors)
    {
        ArgumentNullException.ThrowIfNull(samples);
        ArgumentNullException.ThrowIfNull(currentFillFactors);

        List<FillFactorRecommendation> results = [];
        foreach (TableWorkloadSample sample in samples)
        {
            ArgumentNullException.ThrowIfNull(sample);
            int current = currentFillFactors.TryGetValue(sample.TableName, out int value) ? value : 90;
            results.Add(Recommend(sample, current));
        }

        return results
            .OrderByDescending(r => r.Changed)
            .ThenByDescending(r => Math.Abs(r.RecommendedFillFactor - r.CurrentFillFactor))
            .ThenBy(r => r.TableName, StringComparer.Ordinal)
            .ToList();
    }

    public bool TryGetCumulativeWrites(string tableName, out long cumulativeWrites)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        if (_state.TryGetValue(tableName, out SmoothedWorkload? state))
        {
            cumulativeWrites = state.CumulativeWrites;
            return true;
        }

        cumulativeWrites = 0;
        return false;
    }

    public bool ResetTable(string tableName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        return _state.Remove(tableName);
    }

    public void ResetAll() => _state.Clear();

    private SmoothedWorkload UpdateState(TableWorkloadSample sample)
    {
        if (!_state.TryGetValue(sample.TableName, out SmoothedWorkload? state))
        {
            state = new SmoothedWorkload
            {
                SplitRate = sample.PageSplitRate,
                UpdateRatio = sample.InPageUpdateRatio,
                SequentialInsertRatio = sample.SequentialInsertRatio,
                BloatRatio = sample.BloatRatio,
                ReadScanRatio = sample.ReadScanRatio,
                CumulativeWrites = sample.ObservedWrites,
                SampleCount = 1
            };
            _state[sample.TableName] = state;
            return state;
        }

        double a = _smoothingAlpha;
        double inv = 1.0 - a;
        state.SplitRate = (a * sample.PageSplitRate) + (inv * state.SplitRate);
        state.UpdateRatio = (a * sample.InPageUpdateRatio) + (inv * state.UpdateRatio);
        state.SequentialInsertRatio = (a * sample.SequentialInsertRatio) + (inv * state.SequentialInsertRatio);
        state.BloatRatio = (a * sample.BloatRatio) + (inv * state.BloatRatio);
        state.ReadScanRatio = (a * sample.ReadScanRatio) + (inv * state.ReadScanRatio);
        state.CumulativeWrites += sample.ObservedWrites;
        state.SampleCount++;
        return state;
    }

    private static void ValidateSample(TableWorkloadSample sample)
    {
        ArgumentNullException.ThrowIfNull(sample);
        ArgumentException.ThrowIfNullOrWhiteSpace(sample.TableName);
        ValidateUnitRatio(sample.PageSplitRate, nameof(sample.PageSplitRate));
        ValidateUnitRatio(sample.InPageUpdateRatio, nameof(sample.InPageUpdateRatio));
        ValidateUnitRatio(sample.SequentialInsertRatio, nameof(sample.SequentialInsertRatio));
        ValidateUnitRatio(sample.BloatRatio, nameof(sample.BloatRatio));
        ValidateUnitRatio(sample.ReadScanRatio, nameof(sample.ReadScanRatio));
        if (sample.ObservedWrites < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sample.ObservedWrites), "Observed writes must be non-negative.");
        }
    }

    private static void ValidateUnitRatio(double value, string name)
    {
        if (double.IsNaN(value) || value < 0.0 || value > 1.0)
        {
            throw new ArgumentOutOfRangeException(name, $"{name} must be within [0.0, 1.0].");
        }
    }
}
