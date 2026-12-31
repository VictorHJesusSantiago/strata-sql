using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Optimizer.JoinDp;

public sealed record HistogramBucket(
    double LowerBound,
    double UpperBound,
    double RowCount,
    double DistinctCount);

public sealed class HistogramJoinSelectivity
{
    private const double Epsilon = 1e-12;

    public double EstimateEquiJoinSelectivity(
        IReadOnlyList<HistogramBucket> leftBuckets,
        IReadOnlyList<HistogramBucket> rightBuckets)
    {
        ArgumentNullException.ThrowIfNull(leftBuckets);
        ArgumentNullException.ThrowIfNull(rightBuckets);

        List<HistogramBucket> left = ValidateAndSortBuckets(leftBuckets, nameof(leftBuckets));
        List<HistogramBucket> right = ValidateAndSortBuckets(rightBuckets, nameof(rightBuckets));

        double totalLeft = ComputeTotalRowCount(left);
        double totalRight = ComputeTotalRowCount(right);
        if (totalLeft <= 0.0 || totalRight <= 0.0)
        {
            return 0.0;
        }

        double estimatedMatches = 0.0;
        int i = 0;
        int j = 0;

        while (i < left.Count && j < right.Count)
        {
            HistogramBucket l = left[i];
            HistogramBucket r = right[j];

            if (l.UpperBound < r.LowerBound - Epsilon)
            {
                i++;
                continue;
            }

            if (r.UpperBound < l.LowerBound - Epsilon)
            {
                j++;
                continue;
            }

            double leftFraction = ComputeOverlapFraction(l, r);
            double rightFraction = ComputeOverlapFraction(r, l);

            if (leftFraction > 0.0 && rightFraction > 0.0)
            {
                double leftRows = l.RowCount * leftFraction;
                double rightRows = r.RowCount * rightFraction;
                double leftNdv = Math.Max(1.0, l.DistinctCount * leftFraction);
                double rightNdv = Math.Max(1.0, r.DistinctCount * rightFraction);
                double denominator = Math.Max(leftNdv, rightNdv);
                estimatedMatches += (leftRows * rightRows) / denominator;
            }

            if (l.UpperBound <= r.UpperBound)
            {
                i++;
            }
            else
            {
                j++;
            }
        }

        return Math.Clamp(estimatedMatches / (totalLeft * totalRight), 0.0, 1.0);
    }

    public double EstimateRangeJoinSelectivity(
        IReadOnlyList<HistogramBucket> leftBuckets,
        IReadOnlyList<HistogramBucket> rightBuckets,
        bool leftLessOrEqualRight = true)
    {
        ArgumentNullException.ThrowIfNull(leftBuckets);
        ArgumentNullException.ThrowIfNull(rightBuckets);

        List<HistogramBucket> left = ValidateAndSortBuckets(leftBuckets, nameof(leftBuckets));
        List<HistogramBucket> right = ValidateAndSortBuckets(rightBuckets, nameof(rightBuckets));

        double totalLeft = ComputeTotalRowCount(left);
        double totalRight = ComputeTotalRowCount(right);
        if (totalLeft <= 0.0 || totalRight <= 0.0)
        {
            return 0.0;
        }

        double matches = 0.0;
        foreach (HistogramBucket l in left)
        {
            foreach (HistogramBucket r in right)
            {
                double prob = leftLessOrEqualRight
                    ? ComputeLessOrEqualProbability(l, r)
                    : ComputeLessOrEqualProbability(r, l);
                matches += l.RowCount * r.RowCount * prob;
            }
        }

        return Math.Clamp(matches / (totalLeft * totalRight), 0.0, 1.0);
    }

    public double EstimateEqualityFilterSelectivity(
        IReadOnlyList<HistogramBucket> buckets,
        double value)
    {
        ArgumentNullException.ThrowIfNull(buckets);
        List<HistogramBucket> sorted = ValidateAndSortBuckets(buckets, nameof(buckets));
        double totalRows = ComputeTotalRowCount(sorted);
        if (totalRows <= 0.0)
        {
            return 0.0;
        }

        foreach (HistogramBucket bucket in sorted)
        {
            if (value >= bucket.LowerBound - Epsilon && value <= bucket.UpperBound + Epsilon)
            {
                double ndv = Math.Max(1.0, bucket.DistinctCount);
                return Math.Clamp((bucket.RowCount / ndv) / totalRows, 0.0, 1.0);
            }
        }

        return 0.0;
    }

    public double ComputeTotalRowCount(IReadOnlyList<HistogramBucket> buckets)
    {
        ArgumentNullException.ThrowIfNull(buckets);
        double total = 0.0;
        foreach (HistogramBucket bucket in buckets)
        {
            total += bucket.RowCount;
        }

        return total;
    }

    public double ComputeOverlapFraction(HistogramBucket source, HistogramBucket other)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(other);

        double low = Math.Max(source.LowerBound, other.LowerBound);
        double high = Math.Min(source.UpperBound, other.UpperBound);
        if (high < low - Epsilon)
        {
            return 0.0;
        }

        double sourceWidth = source.UpperBound - source.LowerBound;
        if (sourceWidth <= Epsilon)
        {
            return (source.LowerBound >= other.LowerBound - Epsilon &&
                    source.LowerBound <= other.UpperBound + Epsilon) ? 1.0 : 0.0;
        }

        double overlapWidth = Math.Max(0.0, high - low);
        return Math.Clamp(overlapWidth / sourceWidth, 0.0, 1.0);
    }

    private static double ComputeLessOrEqualProbability(HistogramBucket left, HistogramBucket right)
    {
        if (left.UpperBound <= right.LowerBound + Epsilon)
        {
            return 1.0;
        }

        if (left.LowerBound > right.UpperBound + Epsilon)
        {
            return 0.0;
        }

        double lw = left.UpperBound - left.LowerBound;
        double rw = right.UpperBound - right.LowerBound;
        if (lw <= Epsilon && rw <= Epsilon)
        {
            return left.LowerBound <= right.LowerBound + Epsilon ? 1.0 : 0.0;
        }

        if (lw <= Epsilon)
        {
            return Math.Clamp((right.UpperBound - left.LowerBound) / rw, 0.0, 1.0);
        }

        if (rw <= Epsilon)
        {
            return Math.Clamp((right.LowerBound - left.LowerBound) / lw, 0.0, 1.0);
        }

        const int slices = 16;
        double step = lw / slices;
        double probSum = 0.0;
        for (int s = 0; s < slices; s++)
        {
            double x = left.LowerBound + ((s + 0.5) * step);
            double p = Math.Clamp((right.UpperBound - x) / rw, 0.0, 1.0);
            probSum += p;
        }

        return probSum / slices;
    }

    private static List<HistogramBucket> ValidateAndSortBuckets(
        IReadOnlyList<HistogramBucket> buckets,
        string paramName)
    {
        if (buckets.Count == 0)
        {
            throw new ArgumentException("Histogram must contain at least one bucket.", paramName);
        }

        var sorted = buckets.OrderBy(b => b.LowerBound).ThenBy(b => b.UpperBound).ToList();
        for (int i = 0; i < sorted.Count; i++)
        {
            HistogramBucket b = sorted[i];
            if (b is null)
            {
                throw new ArgumentException("Histogram bucket cannot be null.", paramName);
            }

            if (b.UpperBound < b.LowerBound)
            {
                throw new ArgumentOutOfRangeException(paramName, "Bucket UpperBound must be >= LowerBound.");
            }

            if (b.RowCount < 0.0 || b.DistinctCount < 0.0)
            {
                throw new ArgumentOutOfRangeException(paramName, "Bucket counts must be non-negative.");
            }

            if (i > 0 && sorted[i - 1].UpperBound > b.LowerBound + Epsilon)
            {
                throw new ArgumentException("Histogram buckets must not overlap.", paramName);
            }
        }

        return sorted;
    }
}
