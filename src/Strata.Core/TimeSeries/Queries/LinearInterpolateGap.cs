using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.TimeSeries.Queries;

public sealed class LinearInterpolateGap
{
    public enum BoundaryMode
    {
        LeaveNull,
        Clamp,
        Linear
    }

    public readonly record struct DataPoint(long TimestampMs, double? Value);

    public readonly record struct InterpolatedPoint(
        long TimestampMs,
        double? Value,
        bool IsInterpolated,
        bool IsExtrapolated);

    public sealed record InterpolationOptions(
        long? MaxGapDurationMs = null,
        BoundaryMode LeadingMode = BoundaryMode.LeaveNull,
        BoundaryMode TrailingMode = BoundaryMode.LeaveNull,
        bool SortByTimestamp = false);

    public sealed record InterpolationResult(
        IReadOnlyList<InterpolatedPoint> Points,
        int ObservedCount,
        int InterpolatedCount,
        int ExtrapolatedCount,
        int RemainingNullCount);

    public readonly record struct ErrorMetrics(double MeanAbsoluteError, double RootMeanSquareError, int ComparedCount);

    public InterpolationResult Interpolate(IReadOnlyList<DataPoint> points, InterpolationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(points);
        InterpolationOptions effective = options ?? new InterpolationOptions();
        ValidateOptions(effective);

        if (points.Count == 0)
        {
            return new InterpolationResult(Array.Empty<InterpolatedPoint>(), 0, 0, 0, 0);
        }

        IReadOnlyList<DataPoint> ordered = PreparePoints(points, effective.SortByTimestamp);
        ValidateFiniteValues(ordered);

        List<int> observedIndices = new();
        for (int i = 0; i < ordered.Count; i++)
        {
            if (ordered[i].Value.HasValue)
            {
                observedIndices.Add(i);
            }
        }

        if (observedIndices.Count == 0)
        {
            List<InterpolatedPoint> allNull = ordered
                .Select(p => new InterpolatedPoint(p.TimestampMs, null, false, false))
                .ToList();
            return new InterpolationResult(allNull, 0, 0, 0, allNull.Count);
        }

        InterpolatedPoint[] output = new InterpolatedPoint[ordered.Count];
        int observedCount = 0;
        int interpolatedCount = 0;
        int extrapolatedCount = 0;
        int remainingNullCount = 0;

        int firstObs = observedIndices[0];
        int lastObs = observedIndices[^1];

        for (int i = 0; i < firstObs; i++)
        {
            double? value = ExtrapolateBoundary(ordered, observedIndices, i, isLeading: true, effective.LeadingMode);
            if (value.HasValue)
            {
                output[i] = new InterpolatedPoint(ordered[i].TimestampMs, value.Value, false, true);
                extrapolatedCount++;
            }
            else
            {
                output[i] = new InterpolatedPoint(ordered[i].TimestampMs, null, false, false);
                remainingNullCount++;
            }
        }

        for (int k = 0; k < observedIndices.Count; k++)
        {
            int idx = observedIndices[k];
            output[idx] = new InterpolatedPoint(ordered[idx].TimestampMs, ordered[idx].Value, false, false);
            observedCount++;

            if (k == observedIndices.Count - 1)
            {
                continue;
            }

            int nextIdx = observedIndices[k + 1];
            if (nextIdx == idx + 1)
            {
                continue;
            }

            DataPoint left = ordered[idx];
            DataPoint right = ordered[nextIdx];
            long gapDuration = right.TimestampMs - left.TimestampMs;
            bool exceedsMaxGap = effective.MaxGapDurationMs.HasValue && gapDuration > effective.MaxGapDurationMs.Value;

            for (int j = idx + 1; j < nextIdx; j++)
            {
                if (exceedsMaxGap || gapDuration == 0)
                {
                    output[j] = new InterpolatedPoint(ordered[j].TimestampMs, null, false, false);
                    remainingNullCount++;
                    continue;
                }

                double ratio = (double)(ordered[j].TimestampMs - left.TimestampMs) / gapDuration;
                double value = left.Value!.Value + (ratio * (right.Value!.Value - left.Value.Value));
                output[j] = new InterpolatedPoint(ordered[j].TimestampMs, value, true, false);
                interpolatedCount++;
            }
        }

        for (int i = lastObs + 1; i < ordered.Count; i++)
        {
            double? value = ExtrapolateBoundary(ordered, observedIndices, i, isLeading: false, effective.TrailingMode);
            if (value.HasValue)
            {
                output[i] = new InterpolatedPoint(ordered[i].TimestampMs, value.Value, false, true);
                extrapolatedCount++;
            }
            else
            {
                output[i] = new InterpolatedPoint(ordered[i].TimestampMs, null, false, false);
                remainingNullCount++;
            }
        }

        return new InterpolationResult(output, observedCount, interpolatedCount, extrapolatedCount, remainingNullCount);
    }

    public double? EvaluateAt(
        IReadOnlyList<DataPoint> observedPoints,
        long targetTimestampMs,
        InterpolationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(observedPoints);
        InterpolationOptions effective = options ?? new InterpolationOptions();
        ValidateOptions(effective);

        List<DataPoint> valid = observedPoints.Where(p => p.Value.HasValue).ToList();
        if (valid.Count == 0)
        {
            return null;
        }

        IReadOnlyList<DataPoint> ordered = PreparePoints(valid, effective.SortByTimestamp);
        ValidateFiniteValues(ordered);

        if (targetTimestampMs < ordered[0].TimestampMs)
        {
            return ExtrapolateValue(ordered, targetTimestampMs, isLeading: true, effective.LeadingMode);
        }

        if (targetTimestampMs > ordered[^1].TimestampMs)
        {
            return ExtrapolateValue(ordered, targetTimestampMs, isLeading: false, effective.TrailingMode);
        }

        int low = 0;
        int high = ordered.Count - 1;
        while (low <= high)
        {
            int mid = low + ((high - low) / 2);
            if (ordered[mid].TimestampMs == targetTimestampMs)
            {
                return ordered[mid].Value;
            }

            if (ordered[mid].TimestampMs < targetTimestampMs)
            {
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        DataPoint left = ordered[high];
        DataPoint right = ordered[low];
        long duration = right.TimestampMs - left.TimestampMs;
        if (effective.MaxGapDurationMs.HasValue && duration > effective.MaxGapDurationMs.Value)
        {
            return null;
        }

        double ratio = (double)(targetTimestampMs - left.TimestampMs) / duration;
        return left.Value!.Value + (ratio * (right.Value!.Value - left.Value.Value));
    }

    public IReadOnlyList<InterpolatedPoint> ResampleUniform(
        IReadOnlyList<DataPoint> observedPoints,
        long startMs,
        long endMs,
        long stepMs,
        InterpolationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(observedPoints);
        if (stepMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(stepMs), "Resample step must be positive.");
        }

        if (endMs < startMs)
        {
            throw new ArgumentException("End timestamp must be greater than or equal to start timestamp.", nameof(endMs));
        }

        List<DataPoint> combined = new(observedPoints);
        HashSet<long> targetTimestamps = new();
        for (long ts = startMs; ts <= endMs; ts += stepMs)
        {
            targetTimestamps.Add(ts);
            combined.Add(new DataPoint(ts, null));
            if (ts > endMs - stepMs)
            {
                break;
            }
        }

        InterpolationOptions resampleOptions = (options ?? new InterpolationOptions()) with { SortByTimestamp = true };
        InterpolationResult interpolated = Interpolate(combined, resampleOptions);

        Dictionary<long, InterpolatedPoint> byTimestamp = new();
        foreach (InterpolatedPoint point in interpolated.Points)
        {
            if (targetTimestamps.Contains(point.TimestampMs) &&
                (!byTimestamp.ContainsKey(point.TimestampMs) || point.Value.HasValue))
            {
                byTimestamp[point.TimestampMs] = point;
            }
        }

        List<InterpolatedPoint> resampled = new(targetTimestamps.Count);
        for (long ts = startMs; ts <= endMs; ts += stepMs)
        {
            resampled.Add(byTimestamp[ts]);
            if (ts > endMs - stepMs)
            {
                break;
            }
        }

        return resampled;
    }

    public double ComputeSegmentSlope(DataPoint left, DataPoint right)
    {
        if (!left.Value.HasValue || !right.Value.HasValue)
        {
            throw new ArgumentException("Both endpoints must have non-null values.");
        }

        long deltaTime = right.TimestampMs - left.TimestampMs;
        if (deltaTime == 0)
        {
            throw new ArgumentException("Endpoints must have distinct timestamps.");
        }

        return (right.Value.Value - left.Value.Value) / deltaTime;
    }

    public ErrorMetrics CalculateError(
        IReadOnlyList<DataPoint> groundTruth,
        IReadOnlyList<InterpolatedPoint> estimated)
    {
        ArgumentNullException.ThrowIfNull(groundTruth);
        ArgumentNullException.ThrowIfNull(estimated);
        if (groundTruth.Count != estimated.Count)
        {
            throw new ArgumentException("Ground truth and estimated series must have identical length.");
        }

        double sumAbs = 0.0;
        double sumSq = 0.0;
        int compared = 0;

        for (int i = 0; i < groundTruth.Count; i++)
        {
            if (!groundTruth[i].Value.HasValue || !estimated[i].Value.HasValue)
            {
                continue;
            }

            double diff = estimated[i].Value!.Value - groundTruth[i].Value!.Value;
            sumAbs += Math.Abs(diff);
            sumSq += diff * diff;
            compared++;
        }

        if (compared == 0)
        {
            return new ErrorMetrics(0.0, 0.0, 0);
        }

        return new ErrorMetrics(sumAbs / compared, Math.Sqrt(sumSq / compared), compared);
    }

    private static double? ExtrapolateBoundary(
        IReadOnlyList<DataPoint> ordered,
        IReadOnlyList<int> observedIndices,
        int index,
        bool isLeading,
        BoundaryMode mode)
    {
        if (mode == BoundaryMode.LeaveNull)
        {
            return null;
        }

        if (mode == BoundaryMode.Clamp)
        {
            int anchor = isLeading ? observedIndices[0] : observedIndices[^1];
            return ordered[anchor].Value;
        }

        if (observedIndices.Count < 2)
        {
            return null;
        }

        int i1 = isLeading ? observedIndices[0] : observedIndices[^2];
        int i2 = isLeading ? observedIndices[1] : observedIndices[^1];
        long dt = ordered[i2].TimestampMs - ordered[i1].TimestampMs;
        if (dt == 0)
        {
            return null;
        }

        double slope = (ordered[i2].Value!.Value - ordered[i1].Value!.Value) / dt;
        return ordered[i1].Value!.Value + (slope * (ordered[index].TimestampMs - ordered[i1].TimestampMs));
    }

    private static double? ExtrapolateValue(
        IReadOnlyList<DataPoint> ordered,
        long targetTimestampMs,
        bool isLeading,
        BoundaryMode mode)
    {
        if (mode == BoundaryMode.LeaveNull)
        {
            return null;
        }

        if (mode == BoundaryMode.Clamp)
        {
            return isLeading ? ordered[0].Value : ordered[^1].Value;
        }

        if (ordered.Count < 2)
        {
            return null;
        }

        DataPoint p1 = isLeading ? ordered[0] : ordered[^2];
        DataPoint p2 = isLeading ? ordered[1] : ordered[^1];
        long dt = p2.TimestampMs - p1.TimestampMs;
        if (dt == 0)
        {
            return null;
        }

        double slope = (p2.Value!.Value - p1.Value!.Value) / dt;
        return p1.Value!.Value + (slope * (targetTimestampMs - p1.TimestampMs));
    }

    private static IReadOnlyList<DataPoint> PreparePoints(IReadOnlyList<DataPoint> points, bool sortByTimestamp)
    {
        if (sortByTimestamp)
        {
            return points.OrderBy(p => p.TimestampMs).ToList();
        }

        for (int i = 1; i < points.Count; i++)
        {
            if (points[i].TimestampMs < points[i - 1].TimestampMs)
            {
                throw new ArgumentException("Points must be sorted by ascending timestamp.", nameof(points));
            }
        }

        return points;
    }

    private static void ValidateOptions(InterpolationOptions options)
    {
        if (options.MaxGapDurationMs.HasValue && options.MaxGapDurationMs.Value < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Max gap duration cannot be negative.");
        }
    }

    private static void ValidateFiniteValues(IReadOnlyList<DataPoint> points)
    {
        for (int i = 0; i < points.Count; i++)
        {
            double? value = points[i].Value;
            if (value.HasValue && !double.IsFinite(value.Value))
            {
                throw new ArgumentException($"Point at index {i} contains a non-finite value.", nameof(points));
            }
        }
    }
}
