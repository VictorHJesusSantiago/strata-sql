using System;
using System.Collections.Generic;

namespace Strata.Core.TimeSeries.Compression;

/// <summary>
/// Represents an ordered point used by piecewise linear reduction algorithms.
/// </summary>
public readonly record struct LinearPoint(long Timestamp, double Value);

/// <summary>
/// Reduces time-series polylines using iterative Ramer-Douglas-Peucker and area-based simplification.
/// </summary>
public sealed class PiecewiseLinearReducer
{
    /// <summary>
    /// Simplifies a polyline so all omitted points lie within the given vertical epsilon of the result.
    /// </summary>
    public LinearPoint[] ReduceByEpsilon(IReadOnlyList<LinearPoint> points, double epsilon)
    {
        ValidateSeries(points);
        if (!double.IsFinite(epsilon) || epsilon < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(epsilon), "Epsilon must be a finite non-negative number.");
        }

        int n = points.Count;
        if (n <= 2)
        {
            return CopyPoints(points);
        }

        bool[] keep = new bool[n];
        keep[0] = true;
        keep[n - 1] = true;

        var stack = new Stack<(int Start, int End)>();
        stack.Push((0, n - 1));

        while (stack.Count > 0)
        {
            (int start, int end) = stack.Pop();
            if (end - start <= 1)
            {
                continue;
            }

            double maxDistance = -1.0;
            int splitIndex = -1;

            LinearPoint a = points[start];
            LinearPoint b = points[end];

            for (int i = start + 1; i < end; i++)
            {
                double distance = VerticalDistance(points[i], a, b);
                if (distance > maxDistance)
                {
                    maxDistance = distance;
                    splitIndex = i;
                }
            }

            if (splitIndex > start && maxDistance > epsilon)
            {
                keep[splitIndex] = true;
                stack.Push((start, splitIndex));
                stack.Push((splitIndex, end));
            }
        }

        var result = new List<LinearPoint>();
        for (int i = 0; i < n; i++)
        {
            if (keep[i])
            {
                result.Add(points[i]);
            }
        }

        return result.ToArray();
    }

    /// <summary>
    /// Simplifies a polyline down to at most <paramref name="maxPoints"/> points using minimum triangle area removal.
    /// </summary>
    public LinearPoint[] ReduceToMaxPoints(IReadOnlyList<LinearPoint> points, int maxPoints)
    {
        ValidateSeries(points);
        if (maxPoints < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(maxPoints), "maxPoints must be at least 2.");
        }

        if (points.Count <= maxPoints)
        {
            return CopyPoints(points);
        }

        var active = new List<LinearPoint>(points.Count);
        for (int i = 0; i < points.Count; i++)
        {
            active.Add(points[i]);
        }

        while (active.Count > maxPoints)
        {
            int removeIndex = 1;
            double smallestArea = double.PositiveInfinity;

            for (int i = 1; i < active.Count - 1; i++)
            {
                double area = TriangleArea(active[i - 1], active[i], active[i + 1]);
                if (area < smallestArea)
                {
                    smallestArea = area;
                    removeIndex = i;
                }
            }

            active.RemoveAt(removeIndex);
        }

        return active.ToArray();
    }

    /// <summary>
    /// Computes the slope (value change per timestamp tick) for each adjacent segment.
    /// </summary>
    public double[] ComputeSegmentSlopes(IReadOnlyList<LinearPoint> points)
    {
        ValidateSeries(points);
        if (points.Count <= 1)
        {
            return Array.Empty<double>();
        }

        double[] slopes = new double[points.Count - 1];
        for (int i = 0; i < points.Count - 1; i++)
        {
            double dt = points[i + 1].Timestamp - points[i].Timestamp;
            slopes[i] = dt == 0.0 ? 0.0 : (points[i + 1].Value - points[i].Value) / dt;
        }

        return slopes;
    }

    /// <summary>
    /// Evaluates a piecewise linear series at the specified timestamp using binary search and interpolation.
    /// </summary>
    public double EvaluateAt(IReadOnlyList<LinearPoint> reduced, long timestamp)
    {
        ValidateSeries(reduced);
        if (reduced.Count == 0)
        {
            throw new ArgumentException("Reduced series cannot be empty.", nameof(reduced));
        }

        if (timestamp <= reduced[0].Timestamp)
        {
            return reduced[0].Value;
        }

        int last = reduced.Count - 1;
        if (timestamp >= reduced[last].Timestamp)
        {
            return reduced[last].Value;
        }

        int low = 0;
        int high = last;

        while (low + 1 < high)
        {
            int mid = low + ((high - low) / 2);
            if (reduced[mid].Timestamp <= timestamp)
            {
                low = mid;
            }
            else
            {
                high = mid;
            }
        }

        LinearPoint left = reduced[low];
        LinearPoint right = reduced[high];
        double dt = right.Timestamp - left.Timestamp;
        if (dt <= 0.0)
        {
            return right.Value;
        }

        double fraction = (timestamp - left.Timestamp) / dt;
        return left.Value + fraction * (right.Value - left.Value);
    }

    /// <summary>
    /// Computes the maximum absolute vertical error between original points and the simplified representation.
    /// </summary>
    public double ComputeMaxVerticalError(IReadOnlyList<LinearPoint> original, IReadOnlyList<LinearPoint> reduced)
    {
        ValidateSeries(original);
        ValidateSeries(reduced);

        if (original.Count == 0)
        {
            return 0.0;
        }

        if (reduced.Count == 0)
        {
            throw new ArgumentException("Reduced series cannot be empty when original series has points.", nameof(reduced));
        }

        double maxError = 0.0;
        for (int i = 0; i < original.Count; i++)
        {
            double interpolated = EvaluateAt(reduced, original[i].Timestamp);
            double error = Math.Abs(original[i].Value - interpolated);
            if (error > maxError)
            {
                maxError = error;
            }
        }

        return maxError;
    }

    private static double VerticalDistance(LinearPoint point, LinearPoint start, LinearPoint end)
    {
        double dt = end.Timestamp - start.Timestamp;
        if (dt == 0.0)
        {
            return Math.Abs(point.Value - start.Value);
        }

        double fraction = (point.Timestamp - start.Timestamp) / dt;
        double projected = start.Value + fraction * (end.Value - start.Value);
        return Math.Abs(point.Value - projected);
    }

    private static double TriangleArea(LinearPoint a, LinearPoint b, LinearPoint c)
    {
        double area =
            a.Timestamp * (b.Value - c.Value) +
            b.Timestamp * (c.Value - a.Value) +
            c.Timestamp * (a.Value - b.Value);
        return 0.5 * Math.Abs(area);
    }

    private static void ValidateSeries(IReadOnlyList<LinearPoint> points)
    {
        ArgumentNullException.ThrowIfNull(points);

        for (int i = 0; i < points.Count; i++)
        {
            if (!double.IsFinite(points[i].Value))
            {
                throw new ArgumentException($"Point value at index {i} must be finite.", nameof(points));
            }

            if (i > 0 && points[i].Timestamp < points[i - 1].Timestamp)
            {
                throw new ArgumentException(
                    $"Point timestamps must be non-decreasing at index {i}.",
                    nameof(points));
            }
        }
    }

    private static LinearPoint[] CopyPoints(IReadOnlyList<LinearPoint> points)
    {
        LinearPoint[] copy = new LinearPoint[points.Count];
        for (int i = 0; i < points.Count; i++)
        {
            copy[i] = points[i];
        }

        return copy;
    }
}
