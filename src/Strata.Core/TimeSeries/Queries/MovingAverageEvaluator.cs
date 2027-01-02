using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.TimeSeries.Queries;

public sealed class MovingAverageEvaluator
{
    public readonly record struct TimedValue(long TimestampMs, double? Value);

    public readonly record struct BandPoint(double? Mean, double? StdDev, double? Upper, double? Lower);

    public IReadOnlyList<double?> EvaluateSma(IReadOnlyList<double?> values, int windowSize, int minPeriods = 1)
    {
        ArgumentNullException.ThrowIfNull(values);
        ValidateWindowParameters(windowSize, minPeriods);

        double?[] result = new double?[values.Count];
        double windowSum = 0.0;
        int validCount = 0;

        for (int i = 0; i < values.Count; i++)
        {
            double? incoming = values[i];
            if (incoming.HasValue)
            {
                EnsureFinite(incoming.Value, i);
                windowSum += incoming.Value;
                validCount++;
            }

            if (i >= windowSize)
            {
                double? outgoing = values[i - windowSize];
                if (outgoing.HasValue)
                {
                    windowSum -= outgoing.Value;
                    validCount--;
                }
            }

            if (i > 0 && i % 1024 == 0)
            {
                (windowSum, validCount) = RecomputeWindow(values, i, windowSize);
            }

            result[i] = validCount >= minPeriods ? windowSum / validCount : null;
        }

        return result;
    }

    public IReadOnlyList<double?> EvaluateCenteredSma(IReadOnlyList<double?> values, int windowSize, int minPeriods = 1)
    {
        ArgumentNullException.ThrowIfNull(values);
        ValidateWindowParameters(windowSize, minPeriods);

        int halfBefore = (windowSize - 1) / 2;
        int halfAfter = windowSize - 1 - halfBefore;
        double?[] result = new double?[values.Count];

        for (int i = 0; i < values.Count; i++)
        {
            int start = Math.Max(0, i - halfBefore);
            int end = Math.Min(values.Count - 1, i + halfAfter);
            double sum = 0.0;
            int count = 0;

            for (int j = start; j <= end; j++)
            {
                if (values[j].HasValue)
                {
                    EnsureFinite(values[j]!.Value, j);
                    sum += values[j]!.Value;
                    count++;
                }
            }

            result[i] = count >= minPeriods ? sum / count : null;
        }

        return result;
    }

    public IReadOnlyList<double?> EvaluateEma(IReadOnlyList<double?> values, double alpha)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (!double.IsFinite(alpha) || alpha <= 0.0 || alpha > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(alpha), "Alpha must be in the range (0, 1].");
        }

        double?[] result = new double?[values.Count];
        double? ema = null;

        for (int i = 0; i < values.Count; i++)
        {
            double? current = values[i];
            if (!current.HasValue)
            {
                result[i] = ema;
                continue;
            }

            EnsureFinite(current.Value, i);
            ema = ema.HasValue
                ? (alpha * current.Value) + ((1.0 - alpha) * ema.Value)
                : current.Value;
            result[i] = ema;
        }

        return result;
    }

    public IReadOnlyList<double?> EvaluateEmaBySpan(IReadOnlyList<double?> values, int span)
    {
        if (span < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(span), "EMA span must be at least 1.");
        }

        double alpha = 2.0 / (span + 1.0);
        return EvaluateEma(values, alpha);
    }

    public IReadOnlyList<double?> EvaluateWma(IReadOnlyList<double?> values, IReadOnlyList<double>? weights = null)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Count == 0)
        {
            return Array.Empty<double?>();
        }

        double[] effectiveWeights = weights is null
            ? throw new ArgumentNullException(nameof(weights))
            : weights.ToArray();

        if (effectiveWeights.Length == 0)
        {
            throw new ArgumentException("Weights collection must not be empty.", nameof(weights));
        }

        for (int w = 0; w < effectiveWeights.Length; w++)
        {
            if (!double.IsFinite(effectiveWeights[w]) || effectiveWeights[w] < 0.0)
            {
                throw new ArgumentException("Weights must be finite and non-negative.", nameof(weights));
            }
        }

        int k = effectiveWeights.Length;
        double?[] result = new double?[values.Count];

        for (int i = 0; i < values.Count; i++)
        {
            if (i < k - 1)
            {
                result[i] = null;
                continue;
            }

            double weightedSum = 0.0;
            double weightTotal = 0.0;
            bool missing = false;

            for (int offset = 0; offset < k; offset++)
            {
                double? sample = values[i - k + 1 + offset];
                if (!sample.HasValue)
                {
                    missing = true;
                    break;
                }

                EnsureFinite(sample.Value, i - k + 1 + offset);
                weightedSum += sample.Value * effectiveWeights[offset];
                weightTotal += effectiveWeights[offset];
            }

            result[i] = !missing && weightTotal > 0.0 ? weightedSum / weightTotal : null;
        }

        return result;
    }

    public IReadOnlyList<double?> EvaluateLinearWma(IReadOnlyList<double?> values, int windowSize)
    {
        if (windowSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(windowSize), "Window size must be positive.");
        }

        double[] weights = new double[windowSize];
        for (int i = 0; i < windowSize; i++)
        {
            weights[i] = i + 1;
        }

        return EvaluateWma(values, weights);
    }

    public IReadOnlyList<double?> EvaluateTimeWindow(
        IReadOnlyList<TimedValue> points,
        long windowDurationMs,
        int minSamples = 1)
    {
        ArgumentNullException.ThrowIfNull(points);
        if (windowDurationMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(windowDurationMs), "Window duration must be positive.");
        }

        if (minSamples <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minSamples), "Minimum sample count must be positive.");
        }

        double?[] result = new double?[points.Count];
        int left = 0;
        double sum = 0.0;
        int validCount = 0;

        for (int right = 0; right < points.Count; right++)
        {
            TimedValue current = points[right];
            if (right > 0 && current.TimestampMs < points[right - 1].TimestampMs)
            {
                throw new ArgumentException("Timed values must be sorted by ascending timestamp.", nameof(points));
            }

            if (current.Value.HasValue)
            {
                EnsureFinite(current.Value.Value, right);
                sum += current.Value.Value;
                validCount++;
            }

            long cutoff = current.TimestampMs - windowDurationMs;
            while (left <= right && points[left].TimestampMs < cutoff)
            {
                if (points[left].Value.HasValue)
                {
                    sum -= points[left].Value!.Value;
                    validCount--;
                }

                left++;
            }

            result[right] = validCount >= minSamples ? sum / validCount : null;
        }

        return result;
    }

    public IReadOnlyList<BandPoint> EvaluateBands(
        IReadOnlyList<double?> values,
        int windowSize,
        double multiplier = 2.0,
        int minPeriods = 2)
    {
        ArgumentNullException.ThrowIfNull(values);
        ValidateWindowParameters(windowSize, minPeriods);
        if (!double.IsFinite(multiplier) || multiplier < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(multiplier), "Multiplier must be finite and non-negative.");
        }

        BandPoint[] bands = new BandPoint[values.Count];
        for (int i = 0; i < values.Count; i++)
        {
            int start = Math.Max(0, i - windowSize + 1);
            List<double> window = new(windowSize);
            for (int j = start; j <= i; j++)
            {
                if (values[j].HasValue)
                {
                    EnsureFinite(values[j]!.Value, j);
                    window.Add(values[j]!.Value);
                }
            }

            if (window.Count < minPeriods)
            {
                bands[i] = new BandPoint(null, null, null, null);
                continue;
            }

            double mean = window.Average();
            double variance = window.Sum(v => (v - mean) * (v - mean)) / window.Count;
            double stdDev = Math.Sqrt(variance);
            bands[i] = new BandPoint(mean, stdDev, mean + (multiplier * stdDev), mean - (multiplier * stdDev));
        }

        return bands;
    }

    private static (double Sum, int Count) RecomputeWindow(IReadOnlyList<double?> values, int endIndex, int windowSize)
    {
        int start = Math.Max(0, endIndex - windowSize + 1);
        double sum = 0.0;
        int count = 0;
        for (int j = start; j <= endIndex; j++)
        {
            if (values[j].HasValue)
            {
                sum += values[j]!.Value;
                count++;
            }
        }

        return (sum, count);
    }

    private static void ValidateWindowParameters(int windowSize, int minPeriods)
    {
        if (windowSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(windowSize), "Window size must be positive.");
        }

        if (minPeriods <= 0 || minPeriods > windowSize)
        {
            throw new ArgumentOutOfRangeException(nameof(minPeriods), "Minimum periods must be between 1 and windowSize.");
        }
    }

    private static void EnsureFinite(double value, int index)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentException($"Value at index {index} must be finite.");
        }
    }
}
