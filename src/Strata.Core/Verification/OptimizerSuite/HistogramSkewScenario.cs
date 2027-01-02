using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Verification.OptimizerSuite;

public sealed record HistogramBucket(
    double LowerBound,
    double UpperBound,
    long RowCount,
    long DistinctCount);

public sealed record SkewScenarioConfig(
    string Name,
    int TotalRows,
    int DistinctKeys,
    double SkewExponent,
    int BucketCount);

public sealed record SkewEvaluationResult(
    string ScenarioName,
    double EstimatedSelectivity,
    double ActualSelectivity,
    double QError,
    double MaxBucketSkewRatio,
    IReadOnlyList<HistogramBucket> Buckets);

public sealed record HotKeyCoverageReport(
    string ScenarioName,
    int TopK,
    long TopKRows,
    double MassFraction,
    int IsolatedHeavyBuckets);

public sealed class HistogramSkewScenario
{
    public IReadOnlyList<KeyValuePair<double, long>> GenerateDistribution(SkewScenarioConfig config)
    {
        ValidateConfig(config);
        double[] weights = new double[config.DistinctKeys];
        double totalWeight = 0.0;
        for (int i = 0; i < config.DistinctKeys; i++)
        {
            double weight = config.SkewExponent <= 0.0
                ? 1.0
                : 1.0 / Math.Pow(i + 1.0, config.SkewExponent);
            weights[i] = weight;
            totalWeight += weight;
        }

        long[] counts = new long[config.DistinctKeys];
        long assigned = 0;
        for (int i = 0; i < config.DistinctKeys; i++)
        {
            long count = (long)Math.Floor(weights[i] / totalWeight * config.TotalRows);
            counts[i] = count;
            assigned += count;
        }

        long remainder = config.TotalRows - assigned;
        for (int i = 0; i < config.DistinctKeys && remainder > 0; i++)
        {
            counts[i]++;
            remainder--;
        }

        var result = new List<KeyValuePair<double, long>>(config.DistinctKeys);
        for (int i = 0; i < config.DistinctKeys; i++)
        {
            if (counts[i] > 0)
            {
                result.Add(new KeyValuePair<double, long>(i + 1.0, counts[i]));
            }
        }

        return result;
    }

    public IReadOnlyList<HistogramBucket> BuildEquiDepthHistogram(
        IReadOnlyList<KeyValuePair<double, long>> distribution,
        int bucketCount)
    {
        ArgumentNullException.ThrowIfNull(distribution);
        if (bucketCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bucketCount), "Bucket count must be positive.");
        }

        if (distribution.Count == 0)
        {
            return Array.Empty<HistogramBucket>();
        }

        var sorted = distribution.OrderBy(kv => kv.Key).ToList();
        long totalRows = sorted.Sum(kv => kv.Value);
        if (totalRows <= 0)
        {
            throw new ArgumentException("Distribution must have positive total row count.", nameof(distribution));
        }

        int effectiveBuckets = Math.Min(bucketCount, sorted.Count);
        double targetRowsPerBucket = (double)totalRows / effectiveBuckets;
        var buckets = new List<HistogramBucket>(effectiveBuckets);

        int idx = 0;
        while (idx < sorted.Count && buckets.Count < effectiveBuckets)
        {
            double lower = sorted[idx].Key;
            double upper = lower;
            long bucketRows = 0;
            long distinct = 0;
            int remainingBuckets = effectiveBuckets - buckets.Count;

            while (idx < sorted.Count)
            {
                int remainingKeys = sorted.Count - idx;
                bucketRows += sorted[idx].Value;
                upper = sorted[idx].Key;
                distinct++;
                idx++;

                if (remainingBuckets > 1 &&
                    bucketRows >= targetRowsPerBucket &&
                    remainingKeys - 1 >= remainingBuckets - 1)
                {
                    break;
                }
            }

            buckets.Add(new HistogramBucket(lower, upper, bucketRows, distinct));
        }

        return buckets;
    }

    public double EstimateEqualitySelectivity(
        IReadOnlyList<HistogramBucket> buckets,
        double targetKey,
        long totalRows)
    {
        ArgumentNullException.ThrowIfNull(buckets);
        if (totalRows <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(totalRows), "Total rows must be positive.");
        }

        foreach (var bucket in buckets)
        {
            if (targetKey >= bucket.LowerBound && targetKey <= bucket.UpperBound)
            {
                long distinct = Math.Max(1L, bucket.DistinctCount);
                return (double)bucket.RowCount / distinct / totalRows;
            }
        }

        return 0.0;
    }

    public double EstimateRangeSelectivity(
        IReadOnlyList<HistogramBucket> buckets,
        double lower,
        double upper,
        long totalRows)
    {
        ArgumentNullException.ThrowIfNull(buckets);
        if (totalRows <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(totalRows), "Total rows must be positive.");
        }

        if (upper < lower)
        {
            return 0.0;
        }

        double estimatedRows = 0.0;
        foreach (var bucket in buckets)
        {
            if (bucket.UpperBound < lower || bucket.LowerBound > upper)
            {
                continue;
            }

            double overlapLow = Math.Max(bucket.LowerBound, lower);
            double overlapHigh = Math.Min(bucket.UpperBound, upper);
            double span = bucket.UpperBound - bucket.LowerBound;
            if (span <= 0.0)
            {
                estimatedRows += bucket.RowCount;
            }
            else
            {
                double fraction = Math.Clamp((overlapHigh - overlapLow) / span, 0.0, 1.0);
                estimatedRows += bucket.RowCount * fraction;
            }
        }

        return Math.Clamp(estimatedRows / totalRows, 0.0, 1.0);
    }

    public SkewEvaluationResult EvaluateEqualityProbe(SkewScenarioConfig config, double targetKey)
    {
        var distribution = GenerateDistribution(config);
        var buckets = BuildEquiDepthHistogram(distribution, config.BucketCount);
        long actualRows = distribution.Where(kv => Math.Abs(kv.Key - targetKey) < 1e-9).Sum(kv => kv.Value);
        double actualSelectivity = (double)actualRows / config.TotalRows;
        double estimatedSelectivity = EstimateEqualitySelectivity(buckets, targetKey, config.TotalRows);
        double qError = ComputeSafeQError(estimatedSelectivity, actualSelectivity);
        double avgBucket = buckets.Count == 0 ? 1.0 : buckets.Average(b => (double)b.RowCount);
        double maxBucketSkewRatio = buckets.Count == 0
            ? 0.0
            : buckets.Max(b => b.RowCount) / Math.Max(1.0, avgBucket);

        return new SkewEvaluationResult(
            config.Name,
            estimatedSelectivity,
            actualSelectivity,
            qError,
            maxBucketSkewRatio,
            buckets);
    }

    public HotKeyCoverageReport EvaluateHotKeyCoverage(SkewScenarioConfig config, int topK)
    {
        ValidateConfig(config);
        if (topK <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(topK), "topK must be positive.");
        }

        var distribution = GenerateDistribution(config);
        var buckets = BuildEquiDepthHistogram(distribution, config.BucketCount);
        long topKRows = distribution.OrderByDescending(kv => kv.Value).Take(topK).Sum(kv => kv.Value);
        double massFraction = (double)topKRows / config.TotalRows;
        int isolatedHeavy = buckets.Count(b => b.DistinctCount == 1);

        return new HotKeyCoverageReport(config.Name, topK, topKRows, massFraction, isolatedHeavy);
    }

    private static double ComputeSafeQError(double estimated, double actual)
    {
        if (estimated <= 0.0 && actual <= 0.0)
        {
            return 1.0;
        }

        if (estimated <= 0.0 || actual <= 0.0)
        {
            return double.PositiveInfinity;
        }

        return Math.Max(estimated / actual, actual / estimated);
    }

    private static void ValidateConfig(SkewScenarioConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (string.IsNullOrWhiteSpace(config.Name))
        {
            throw new ArgumentException("Scenario name is required.", nameof(config));
        }

        if (config.TotalRows <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(config), "TotalRows must be positive.");
        }

        if (config.DistinctKeys <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(config), "DistinctKeys must be positive.");
        }

        if (config.SkewExponent < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(config), "SkewExponent cannot be negative.");
        }

        if (config.BucketCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(config), "BucketCount must be positive.");
        }
    }
}
