using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Optimizer.Cascades;

public enum AdaptiveAction
{
    KeepPlan = 0,
    InvalidateMemoWinner = 1,
    SwitchToHashJoin = 2,
    SwitchToNestedLoop = 3,
    IncreaseMemoryGrant = 4,
    Reoptimize = 5
}

public sealed record ExecutionFeedbackSample(
    string OperatorSignature,
    double EstimatedRows,
    double ActualRows,
    double ElapsedMs,
    long MemoryUsedBytes,
    long MemoryGrantedBytes);

public sealed record CardinalityFeedbackState(
    string OperatorSignature,
    int SampleCount,
    double CorrectionFactor,
    double LastQError,
    double Confidence,
    double AverageElapsedMs);

public sealed record AdaptiveRecommendation(
    string OperatorSignature,
    AdaptiveAction Action,
    double QError,
    double RecommendedRowEstimate,
    string Reason);

public sealed class AdaptiveExecutionFeedback
{
    private readonly Dictionary<string, CardinalityFeedbackState> _states = new(StringComparer.Ordinal);
    private readonly Queue<string> _insertionOrder = new();
    private readonly int _maxEntries;
    private readonly double _emaAlpha;
    private readonly double _minCorrectionFactor;
    private readonly double _maxCorrectionFactor;
    private readonly double _reoptimizeQErrorThreshold;

    public AdaptiveExecutionFeedback(
        int maxEntries = 1024,
        double emaAlpha = 0.35,
        double minCorrectionFactor = 0.05,
        double maxCorrectionFactor = 50.0,
        double reoptimizeQErrorThreshold = 4.0)
    {
        if (maxEntries <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEntries));
        }

        if (emaAlpha <= 0.0 || emaAlpha > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(emaAlpha));
        }

        if (minCorrectionFactor <= 0.0 || minCorrectionFactor >= maxCorrectionFactor)
        {
            throw new ArgumentOutOfRangeException(nameof(minCorrectionFactor));
        }

        if (reoptimizeQErrorThreshold < 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(reoptimizeQErrorThreshold));
        }

        _maxEntries = maxEntries;
        _emaAlpha = emaAlpha;
        _minCorrectionFactor = minCorrectionFactor;
        _maxCorrectionFactor = maxCorrectionFactor;
        _reoptimizeQErrorThreshold = reoptimizeQErrorThreshold;
    }

    public int TrackedOperatorCount => _states.Count;

    public static double ComputeQError(double estimatedRows, double actualRows)
    {
        if (double.IsNaN(estimatedRows) || double.IsInfinity(estimatedRows) || estimatedRows < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(estimatedRows));
        }

        if (double.IsNaN(actualRows) || double.IsInfinity(actualRows) || actualRows < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(actualRows));
        }

        var safeEst = Math.Max(1.0, estimatedRows);
        var safeAct = Math.Max(1.0, actualRows);
        return Math.Max(safeEst / safeAct, safeAct / safeEst);
    }

    public AdaptiveRecommendation RecordSample(ExecutionFeedbackSample sample)
    {
        ArgumentNullException.ThrowIfNull(sample);
        if (string.IsNullOrWhiteSpace(sample.OperatorSignature))
        {
            throw new ArgumentException("Operator signature must not be blank.", nameof(sample));
        }

        if (sample.ElapsedMs < 0.0 || double.IsNaN(sample.ElapsedMs) || double.IsInfinity(sample.ElapsedMs))
        {
            throw new ArgumentOutOfRangeException(nameof(sample), "ElapsedMs must be finite and non-negative.");
        }

        if (sample.MemoryUsedBytes < 0 || sample.MemoryGrantedBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sample), "Memory metrics must be non-negative.");
        }

        var qError = ComputeQError(sample.EstimatedRows, sample.ActualRows);
        var rawRatio = Math.Max(1.0, sample.ActualRows) / Math.Max(1.0, sample.EstimatedRows);
        var clampedRatio = Math.Clamp(rawRatio, _minCorrectionFactor, _maxCorrectionFactor);

        if (_states.TryGetValue(sample.OperatorSignature, out var previous))
        {
            var newFactor = (_emaAlpha * clampedRatio) + ((1.0 - _emaAlpha) * previous.CorrectionFactor);
            var newSamples = previous.SampleCount + 1;
            var newConfidence = Math.Min(1.0, newSamples / 5.0);
            var newAvgMs = (_emaAlpha * sample.ElapsedMs) + ((1.0 - _emaAlpha) * previous.AverageElapsedMs);
            _states[sample.OperatorSignature] = new CardinalityFeedbackState(
                sample.OperatorSignature,
                newSamples,
                newFactor,
                qError,
                newConfidence,
                newAvgMs);
        }
        else
        {
            EvictIfFull();
            _states[sample.OperatorSignature] = new CardinalityFeedbackState(
                sample.OperatorSignature,
                SampleCount: 1,
                CorrectionFactor: clampedRatio,
                LastQError: qError,
                Confidence: 0.2,
                AverageElapsedMs: sample.ElapsedMs);
            _insertionOrder.Enqueue(sample.OperatorSignature);
        }

        var updated = _states[sample.OperatorSignature];
        var adjustedRows = Math.Max(0.0, sample.EstimatedRows * updated.CorrectionFactor);
        return EvaluateRecommendation(sample, qError, adjustedRows);
    }

    public double AdjustEstimate(string operatorSignature, double rawEstimate)
    {
        if (string.IsNullOrWhiteSpace(operatorSignature))
        {
            return rawEstimate;
        }

        if (double.IsNaN(rawEstimate) || double.IsInfinity(rawEstimate) || rawEstimate < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(rawEstimate));
        }

        if (!_states.TryGetValue(operatorSignature, out var state))
        {
            return rawEstimate;
        }

        var blendedFactor = 1.0 + ((state.CorrectionFactor - 1.0) * state.Confidence);
        return Math.Max(0.0, rawEstimate * blendedFactor);
    }

    public bool TryGetState(string operatorSignature, out CardinalityFeedbackState? state)
    {
        if (string.IsNullOrWhiteSpace(operatorSignature))
        {
            state = null;
            return false;
        }

        return _states.TryGetValue(operatorSignature, out state);
    }

    public IReadOnlyList<CardinalityFeedbackState> GetWorstMisestimations(int maxCount = 5)
    {
        if (maxCount <= 0)
        {
            return Array.Empty<CardinalityFeedbackState>();
        }

        return _states.Values
            .OrderByDescending(s => s.LastQError)
            .ThenByDescending(s => s.SampleCount)
            .Take(maxCount)
            .ToArray();
    }

    private AdaptiveRecommendation EvaluateRecommendation(
        ExecutionFeedbackSample sample,
        double qError,
        double adjustedRows)
    {
        if (sample.MemoryGrantedBytes > 0 && sample.MemoryUsedBytes > sample.MemoryGrantedBytes)
        {
            return new AdaptiveRecommendation(
                sample.OperatorSignature,
                AdaptiveAction.IncreaseMemoryGrant,
                qError,
                adjustedRows,
                "Observed memory usage exceeded granted memory budget.");
        }

        if (qError >= _reoptimizeQErrorThreshold * 2.0)
        {
            var isSevereUnder = sample.ActualRows > sample.EstimatedRows;
            var action = isSevereUnder ? AdaptiveAction.SwitchToHashJoin : AdaptiveAction.SwitchToNestedLoop;
            return new AdaptiveRecommendation(
                sample.OperatorSignature,
                action,
                qError,
                adjustedRows,
                isSevereUnder
                    ? "Severe cardinality underestimation detected."
                    : "Severe cardinality overestimation detected.");
        }

        if (qError >= _reoptimizeQErrorThreshold)
        {
            return new AdaptiveRecommendation(
                sample.OperatorSignature,
                AdaptiveAction.Reoptimize,
                qError,
                adjustedRows,
                "Cardinality q-error crossed reoptimization threshold.");
        }

        if (qError >= 2.0)
        {
            return new AdaptiveRecommendation(
                sample.OperatorSignature,
                AdaptiveAction.InvalidateMemoWinner,
                qError,
                adjustedRows,
                "Moderate cardinality drift; invalidate cached memo winner.");
        }

        return new AdaptiveRecommendation(
            sample.OperatorSignature,
            AdaptiveAction.KeepPlan,
            qError,
            adjustedRows,
            "Estimate within acceptable tolerance.");
    }

    private void EvictIfFull()
    {
        while (_states.Count >= _maxEntries && _insertionOrder.Count > 0)
        {
            var oldest = _insertionOrder.Dequeue();
            _states.Remove(oldest);
        }
    }
}
