using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Optimizer.Feedback;

public sealed record RowCountObservation(
    string PlanSignature,
    string OperatorId,
    double EstimatedRows,
    double ActualRows,
    DateTimeOffset TimestampUtc);

public enum FeedbackAction
{
    KeepEstimate,
    AdjustUp,
    AdjustDown,
    DisabledDueToOscillation
}

public sealed record RowCountCorrection(
    string PlanSignature,
    string OperatorId,
    double OriginalEstimate,
    double AdjustedEstimate,
    double CorrectionFactor,
    double ErrorRatio,
    int ObservationCount,
    FeedbackAction Action);

public sealed class RuntimeRowCountFeedback
{
    private const double Epsilon = 1e-6;

    private sealed class OperatorState
    {
        public string PlanSignature { get; init; } = string.Empty;
        public string OperatorId { get; init; } = string.Empty;
        public double SmoothedLogFactor { get; set; }
        public double LastEstimate { get; set; }
        public double LastErrorRatio { get; set; } = 1.0;
        public int LastDirectionSign { get; set; }
        public int DirectionFlipCount { get; set; }
        public int ObservationCount { get; set; }
        public bool Disabled { get; set; }
        public DateTimeOffset LastUpdatedUtc { get; set; }
    }

    private readonly Dictionary<(string Plan, string Operator), OperatorState> _states = new();
    private readonly double _smoothingAlpha;
    private readonly double _minErrorRatioToAdjust;
    private readonly double _maxCorrectionFactor;
    private readonly int _minObservations;
    private readonly int _maxDirectionFlips;

    public RuntimeRowCountFeedback(
        double smoothingAlpha = 0.35,
        double minErrorRatioToAdjust = 1.5,
        double maxCorrectionFactor = 100.0,
        int minObservations = 2,
        int maxDirectionFlips = 3)
    {
        if (smoothingAlpha <= 0.0 || smoothingAlpha > 1.0 || double.IsNaN(smoothingAlpha))
        {
            throw new ArgumentOutOfRangeException(nameof(smoothingAlpha), "Smoothing alpha must be in (0, 1].");
        }

        if (minErrorRatioToAdjust < 1.0 || double.IsNaN(minErrorRatioToAdjust))
        {
            throw new ArgumentOutOfRangeException(nameof(minErrorRatioToAdjust), "Error ratio threshold must be >= 1.");
        }

        if (maxCorrectionFactor < 1.0 || double.IsNaN(maxCorrectionFactor))
        {
            throw new ArgumentOutOfRangeException(nameof(maxCorrectionFactor), "Max correction factor must be >= 1.");
        }

        if (minObservations < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(minObservations), "Minimum observations must be >= 1.");
        }

        if (maxDirectionFlips < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDirectionFlips), "Max direction flips must be >= 1.");
        }

        _smoothingAlpha = smoothingAlpha;
        _minErrorRatioToAdjust = minErrorRatioToAdjust;
        _maxCorrectionFactor = maxCorrectionFactor;
        _minObservations = minObservations;
        _maxDirectionFlips = maxDirectionFlips;
    }

    public static double ComputeQError(double estimatedRows, double actualRows)
    {
        if (estimatedRows < 0.0 || double.IsNaN(estimatedRows))
        {
            throw new ArgumentOutOfRangeException(nameof(estimatedRows), "Estimated rows must be non-negative.");
        }

        if (actualRows < 0.0 || double.IsNaN(actualRows))
        {
            throw new ArgumentOutOfRangeException(nameof(actualRows), "Actual rows must be non-negative.");
        }

        var safeEst = Math.Max(estimatedRows, Epsilon);
        var safeAct = Math.Max(actualRows, Epsilon);
        return Math.Max(safeEst / safeAct, safeAct / safeEst);
    }

    public RowCountCorrection Observe(RowCountObservation observation)
    {
        ArgumentNullException.ThrowIfNull(observation);
        if (string.IsNullOrWhiteSpace(observation.PlanSignature))
        {
            throw new ArgumentException("Plan signature cannot be empty.", nameof(observation));
        }

        if (string.IsNullOrWhiteSpace(observation.OperatorId))
        {
            throw new ArgumentException("Operator id cannot be empty.", nameof(observation));
        }

        var qError = ComputeQError(observation.EstimatedRows, observation.ActualRows);
        var key = (observation.PlanSignature, observation.OperatorId);

        if (!_states.TryGetValue(key, out var state))
        {
            state = new OperatorState
            {
                PlanSignature = observation.PlanSignature,
                OperatorId = observation.OperatorId,
                LastUpdatedUtc = observation.TimestampUtc
            };
            _states[key] = state;
        }

        state.ObservationCount++;
        state.LastEstimate = observation.EstimatedRows;
        state.LastErrorRatio = qError;
        state.LastUpdatedUtc = observation.TimestampUtc;

        if (state.Disabled)
        {
            return BuildCorrection(state, observation.EstimatedRows);
        }

        var safeEst = Math.Max(observation.EstimatedRows, Epsilon);
        var safeAct = Math.Max(observation.ActualRows, Epsilon);
        var rawLogFactor = Math.Log(safeAct / safeEst);
        var maxLogFactor = Math.Log(_maxCorrectionFactor);
        rawLogFactor = Math.Clamp(rawLogFactor, -maxLogFactor, maxLogFactor);

        var currentSign = Math.Abs(rawLogFactor) < Math.Log(_minErrorRatioToAdjust)
            ? 0
            : Math.Sign(rawLogFactor);

        if (currentSign != 0)
        {
            if (state.LastDirectionSign != 0 && currentSign != state.LastDirectionSign)
            {
                state.DirectionFlipCount++;
            }

            state.LastDirectionSign = currentSign;
        }

        if (state.DirectionFlipCount >= _maxDirectionFlips)
        {
            state.Disabled = true;
            state.SmoothedLogFactor = 0.0;
            return BuildCorrection(state, observation.EstimatedRows);
        }

        state.SmoothedLogFactor = state.ObservationCount == 1
            ? rawLogFactor
            : ((1.0 - _smoothingAlpha) * state.SmoothedLogFactor) + (_smoothingAlpha * rawLogFactor);
        state.SmoothedLogFactor = Math.Clamp(state.SmoothedLogFactor, -maxLogFactor, maxLogFactor);

        return BuildCorrection(state, observation.EstimatedRows);
    }

    public double ApplyEstimate(string planSignature, string operatorId, double rawEstimate)
    {
        if (rawEstimate < 0.0 || double.IsNaN(rawEstimate))
        {
            throw new ArgumentOutOfRangeException(nameof(rawEstimate), "Raw estimate must be non-negative.");
        }

        if (!_states.TryGetValue((planSignature, operatorId), out var state))
        {
            return rawEstimate;
        }

        if (state.Disabled || state.ObservationCount < _minObservations)
        {
            return rawEstimate;
        }

        var factor = Math.Exp(state.SmoothedLogFactor);
        if (Math.Max(factor, 1.0 / factor) < _minErrorRatioToAdjust)
        {
            return rawEstimate;
        }

        return Math.Max(0.0, rawEstimate * factor);
    }

    public RowCountCorrection? GetCorrection(string planSignature, string operatorId)
    {
        return _states.TryGetValue((planSignature, operatorId), out var state)
            ? BuildCorrection(state, state.LastEstimate)
            : null;
    }

    public IReadOnlyList<RowCountCorrection> GetAllCorrections()
    {
        return _states.Values
            .OrderBy(s => s.PlanSignature, StringComparer.Ordinal)
            .ThenBy(s => s.OperatorId, StringComparer.Ordinal)
            .Select(s => BuildCorrection(s, s.LastEstimate))
            .ToList();
    }

    public bool ResetOperator(string planSignature, string operatorId)
    {
        return _states.Remove((planSignature, operatorId));
    }

    public int EvictStale(TimeSpan maxAge, DateTimeOffset nowUtc)
    {
        if (maxAge < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maxAge), "Max age cannot be negative.");
        }

        var cutoff = nowUtc - maxAge;
        var staleKeys = _states
            .Where(kv => kv.Value.LastUpdatedUtc < cutoff)
            .Select(kv => kv.Key)
            .ToList();

        foreach (var key in staleKeys)
        {
            _states.Remove(key);
        }

        return staleKeys.Count;
    }

    private RowCountCorrection BuildCorrection(OperatorState state, double originalEstimate)
    {
        if (state.Disabled)
        {
            return new RowCountCorrection(
                state.PlanSignature,
                state.OperatorId,
                originalEstimate,
                originalEstimate,
                1.0,
                state.LastErrorRatio,
                state.ObservationCount,
                FeedbackAction.DisabledDueToOscillation);
        }

        var factor = state.ObservationCount >= _minObservations
            ? Math.Exp(state.SmoothedLogFactor)
            : 1.0;

        var ratio = Math.Max(factor, 1.0 / factor);
        if (ratio < _minErrorRatioToAdjust)
        {
            return new RowCountCorrection(
                state.PlanSignature,
                state.OperatorId,
                originalEstimate,
                originalEstimate,
                1.0,
                state.LastErrorRatio,
                state.ObservationCount,
                FeedbackAction.KeepEstimate);
        }

        var action = factor > 1.0 ? FeedbackAction.AdjustUp : FeedbackAction.AdjustDown;
        var adjusted = Math.Max(0.0, originalEstimate * factor);
        return new RowCountCorrection(
            state.PlanSignature,
            state.OperatorId,
            originalEstimate,
            adjusted,
            factor,
            state.LastErrorRatio,
            state.ObservationCount,
            action);
    }
}
