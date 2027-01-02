using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.TimeSeries.Queries;

public sealed class RateDeltaCalculator
{
    public enum CounterResetMode
    {
        None,
        AssumeResetToZero,
        SkipResetInterval,
        WrapAround
    }

    public readonly record struct MetricPoint(long TimestampMs, double Value);

    public readonly record struct DeltaPoint(
        long TimestampMs,
        long ElapsedMs,
        double? Delta,
        bool ResetDetected);

    public readonly record struct RatePoint(
        long TimestampMs,
        long ElapsedMs,
        double? RatePerUnit,
        bool ResetDetected);

    public sealed record RateOptions(
        double UnitScaleMs = 1000.0,
        CounterResetMode ResetMode = CounterResetMode.AssumeResetToZero,
        double? WrapAroundMaxValue = null,
        long MinElapsedMs = 1);

    public IReadOnlyList<DeltaPoint> CalculateDeltas(
        IReadOnlyList<MetricPoint> points,
        CounterResetMode resetMode = CounterResetMode.None,
        double? wrapAroundMaxValue = null)
    {
        ArgumentNullException.ThrowIfNull(points);
        ValidateOrderedFinite(points);
        ValidateResetConfiguration(resetMode, wrapAroundMaxValue);

        if (points.Count == 0)
        {
            return Array.Empty<DeltaPoint>();
        }

        DeltaPoint[] result = new DeltaPoint[points.Count];
        result[0] = new DeltaPoint(points[0].TimestampMs, 0, null, false);

        for (int i = 1; i < points.Count; i++)
        {
            long elapsed = points[i].TimestampMs - points[i - 1].TimestampMs;
            (double? delta, bool reset) = ComputeCounterDelta(
                points[i - 1].Value,
                points[i].Value,
                resetMode,
                wrapAroundMaxValue);
            result[i] = new DeltaPoint(points[i].TimestampMs, elapsed, delta, reset);
        }

        return result;
    }

    public IReadOnlyList<RatePoint> CalculateRates(
        IReadOnlyList<MetricPoint> points,
        RateOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(points);
        RateOptions effective = options ?? new RateOptions();
        ValidateRateOptions(effective);
        ValidateOrderedFinite(points);

        if (points.Count == 0)
        {
            return Array.Empty<RatePoint>();
        }

        RatePoint[] result = new RatePoint[points.Count];
        result[0] = new RatePoint(points[0].TimestampMs, 0, null, false);

        for (int i = 1; i < points.Count; i++)
        {
            long elapsed = points[i].TimestampMs - points[i - 1].TimestampMs;
            (double? delta, bool reset) = ComputeCounterDelta(
                points[i - 1].Value,
                points[i].Value,
                effective.ResetMode,
                effective.WrapAroundMaxValue);

            if (!delta.HasValue || elapsed < effective.MinElapsedMs)
            {
                result[i] = new RatePoint(points[i].TimestampMs, elapsed, null, reset);
                continue;
            }

            double rate = (delta.Value / elapsed) * effective.UnitScaleMs;
            result[i] = new RatePoint(points[i].TimestampMs, elapsed, rate, reset);
        }

        return result;
    }

    public double CalculateCounterIncrease(
        IReadOnlyList<MetricPoint> points,
        CounterResetMode resetMode = CounterResetMode.AssumeResetToZero,
        double? wrapAroundMaxValue = null)
    {
        IReadOnlyList<DeltaPoint> deltas = CalculateDeltas(points, resetMode, wrapAroundMaxValue);
        double total = 0.0;

        for (int i = 1; i < deltas.Count; i++)
        {
            if (deltas[i].Delta.HasValue)
            {
                total += deltas[i].Delta!.Value;
            }
        }

        return total;
    }

    public double? CalculateInstantRate(
        IReadOnlyList<MetricPoint> points,
        long lookbackWindowMs,
        RateOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(points);
        if (lookbackWindowMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(lookbackWindowMs), "Lookback window must be positive.");
        }

        RateOptions effective = options ?? new RateOptions();
        ValidateRateOptions(effective);
        ValidateOrderedFinite(points);

        if (points.Count < 2)
        {
            return null;
        }

        MetricPoint latest = points[^1];
        long cutoff = latest.TimestampMs - lookbackWindowMs;
        int startIndex = 0;
        for (int i = points.Count - 1; i >= 0; i--)
        {
            if (points[i].TimestampMs <= cutoff)
            {
                startIndex = i;
                break;
            }
        }

        if (startIndex >= points.Count - 1)
        {
            return null;
        }

        List<MetricPoint> slice = points.Skip(startIndex).ToList();
        long span = slice[^1].TimestampMs - slice[0].TimestampMs;
        if (span < effective.MinElapsedMs)
        {
            return null;
        }

        double increase = CalculateCounterIncrease(slice, effective.ResetMode, effective.WrapAroundMaxValue);
        return (increase / span) * effective.UnitScaleMs;
    }

    public IReadOnlyList<double?> CalculatePercentChanges(
        IReadOnlyList<MetricPoint> points,
        double? zeroDenominatorFallback = null)
    {
        ArgumentNullException.ThrowIfNull(points);
        ValidateOrderedFinite(points);

        if (zeroDenominatorFallback.HasValue && !double.IsFinite(zeroDenominatorFallback.Value))
        {
            throw new ArgumentException("Fallback value must be finite.", nameof(zeroDenominatorFallback));
        }

        double?[] result = new double?[points.Count];
        for (int i = 1; i < points.Count; i++)
        {
            double prev = points[i - 1].Value;
            double curr = points[i].Value;
            if (prev == 0.0)
            {
                result[i] = zeroDenominatorFallback;
                continue;
            }

            result[i] = ((curr - prev) / Math.Abs(prev)) * 100.0;
        }

        return result;
    }

    public IReadOnlyList<double?> CalculateAcceleration(
        IReadOnlyList<MetricPoint> points,
        RateOptions? options = null)
    {
        IReadOnlyList<RatePoint> rates = CalculateRates(points, options);
        RateOptions effective = options ?? new RateOptions();
        double?[] acceleration = new double?[rates.Count];

        for (int i = 2; i < rates.Count; i++)
        {
            if (!rates[i].RatePerUnit.HasValue || !rates[i - 1].RatePerUnit.HasValue)
            {
                acceleration[i] = null;
                continue;
            }

            long elapsed = rates[i].ElapsedMs;
            if (elapsed < effective.MinElapsedMs)
            {
                acceleration[i] = null;
                continue;
            }

            double deltaRate = rates[i].RatePerUnit!.Value - rates[i - 1].RatePerUnit!.Value;
            acceleration[i] = (deltaRate / elapsed) * effective.UnitScaleMs;
        }

        return acceleration;
    }

    private static (double? Delta, bool ResetDetected) ComputeCounterDelta(
        double previous,
        double current,
        CounterResetMode mode,
        double? wrapAroundMaxValue)
    {
        double raw = current - previous;
        if (raw >= 0.0 || mode == CounterResetMode.None)
        {
            return (raw, false);
        }

        return mode switch
        {
            CounterResetMode.AssumeResetToZero => (current, true),
            CounterResetMode.SkipResetInterval => (null, true),
            CounterResetMode.WrapAround => ((wrapAroundMaxValue!.Value - previous) + current, true),
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported counter reset mode.")
        };
    }

    private static void ValidateRateOptions(RateOptions options)
    {
        if (!double.IsFinite(options.UnitScaleMs) || options.UnitScaleMs <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Unit scale must be finite and positive.");
        }

        if (options.MinElapsedMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Minimum elapsed time must be positive.");
        }

        ValidateResetConfiguration(options.ResetMode, options.WrapAroundMaxValue);
    }

    private static void ValidateResetConfiguration(CounterResetMode mode, double? wrapAroundMaxValue)
    {
        if (mode == CounterResetMode.WrapAround)
        {
            if (!wrapAroundMaxValue.HasValue || !double.IsFinite(wrapAroundMaxValue.Value) || wrapAroundMaxValue.Value <= 0.0)
            {
                throw new ArgumentException("Wrap-around mode requires a positive finite WrapAroundMaxValue.");
            }
        }
    }

    private static void ValidateOrderedFinite(IReadOnlyList<MetricPoint> points)
    {
        for (int i = 0; i < points.Count; i++)
        {
            if (!double.IsFinite(points[i].Value))
            {
                throw new ArgumentException($"Point at index {i} contains a non-finite value.", nameof(points));
            }

            if (i > 0 && points[i].TimestampMs < points[i - 1].TimestampMs)
            {
                throw new ArgumentException("Points must be sorted by ascending timestamp.", nameof(points));
            }
        }
    }
}
