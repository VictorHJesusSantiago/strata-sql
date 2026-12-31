using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Optimizer.JoinDp;

public sealed record KeyFrequency(string Key, double Count);

public sealed record SkewProfile(
    double TotalCount,
    int DistinctKeys,
    double TopKeyShare,
    double GiniCoefficient,
    double ConcentrationRatio,
    double SkewPenaltyFactor,
    bool IsSkewed,
    IReadOnlyList<KeyFrequency> HeavyHitters);

public sealed record AdjustedJoinEstimate(
    double BaseCost,
    double AdjustedCost,
    double SkewMultiplier,
    string RecommendedStrategy,
    bool RequiresSkewHandling);

public sealed class SkewDetectionCostAdjuster
{
    private readonly double _heavyHitterShareThreshold;
    private readonly double _giniSkewThreshold;
    private readonly double _maxSkewMultiplier;

    public SkewDetectionCostAdjuster(
        double heavyHitterShareThreshold = 0.05,
        double giniSkewThreshold = 0.45,
        double maxSkewMultiplier = 8.0)
    {
        if (heavyHitterShareThreshold is <= 0.0 or > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(heavyHitterShareThreshold), "Threshold must be in (0, 1].");
        }

        if (giniSkewThreshold is <= 0.0 or >= 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(giniSkewThreshold), "Gini threshold must be in (0, 1).");
        }

        if (maxSkewMultiplier < 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSkewMultiplier), "Max skew multiplier must be >= 1.0.");
        }

        _heavyHitterShareThreshold = heavyHitterShareThreshold;
        _giniSkewThreshold = giniSkewThreshold;
        _maxSkewMultiplier = maxSkewMultiplier;
    }

    public SkewProfile AnalyzeSkew(IReadOnlyList<KeyFrequency> frequencies)
    {
        ArgumentNullException.ThrowIfNull(frequencies);
        if (frequencies.Count == 0)
        {
            throw new ArgumentException("At least one key frequency is required.", nameof(frequencies));
        }

        var aggregated = new Dictionary<string, double>(StringComparer.Ordinal);
        double total = 0.0;

        foreach (KeyFrequency item in frequencies)
        {
            if (item is null || item.Key is null)
            {
                throw new ArgumentException("Key frequency entries must be non-null.", nameof(frequencies));
            }

            if (item.Count < 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(frequencies), "Key frequency counts must be non-negative.");
            }

            if (aggregated.TryGetValue(item.Key, out double existing))
            {
                aggregated[item.Key] = existing + item.Count;
            }
            else
            {
                aggregated[item.Key] = item.Count;
            }

            total += item.Count;
        }

        if (total <= 0.0)
        {
            throw new ArgumentException("Total key frequency count must be positive.", nameof(frequencies));
        }

        var descending = aggregated
            .Select(kv => new KeyFrequency(kv.Key, kv.Value))
            .OrderByDescending(k => k.Count)
            .ThenBy(k => k.Key, StringComparer.Ordinal)
            .ToList();

        double[] ascendingCounts = descending.Select(k => k.Count).Reverse().ToArray();
        double gini = ComputeGiniCoefficient(ascendingCounts);
        double topKeyShare = descending[0].Count / total;

        int topBucketCount = Math.Max(1, (int)Math.Ceiling(descending.Count * 0.1));
        double concentration = descending.Take(topBucketCount).Sum(k => k.Count) / total;

        var heavyHitters = descending
            .Where(k => (k.Count / total) >= _heavyHitterShareThreshold)
            .ToList();

        double rawPenalty = 1.0 + (gini * 1.5) + (topKeyShare * 4.0) + (heavyHitters.Count * 0.15);
        double penaltyFactor = Math.Clamp(rawPenalty, 1.0, _maxSkewMultiplier);
        bool isSkewed = gini >= _giniSkewThreshold ||
                        topKeyShare >= (_heavyHitterShareThreshold * 2.0) ||
                        (descending.Count > 1 && heavyHitters.Count > 0 && concentration > 0.5);

        return new SkewProfile(
            TotalCount: total,
            DistinctKeys: descending.Count,
            TopKeyShare: topKeyShare,
            GiniCoefficient: gini,
            ConcentrationRatio: concentration,
            SkewPenaltyFactor: penaltyFactor,
            IsSkewed: isSkewed,
            HeavyHitters: heavyHitters);
    }

    public AdjustedJoinEstimate AdjustJoinCost(
        double baseCost,
        SkewProfile leftProfile,
        SkewProfile rightProfile,
        string originalOperator = "HashJoin")
    {
        ArgumentNullException.ThrowIfNull(leftProfile);
        ArgumentNullException.ThrowIfNull(rightProfile);
        if (baseCost < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(baseCost), "Base cost must be non-negative.");
        }

        if (string.IsNullOrWhiteSpace(originalOperator))
        {
            throw new ArgumentException("Operator name must be non-empty.", nameof(originalOperator));
        }

        double maxPenalty = Math.Max(leftProfile.SkewPenaltyFactor, rightProfile.SkewPenaltyFactor);
        double sharedAmplification = EstimateHeavyHitterAmplification(leftProfile, rightProfile);
        double multiplier = Math.Clamp(maxPenalty * sharedAmplification, 1.0, _maxSkewMultiplier);
        double adjustedCost = baseCost * multiplier;
        bool requiresHandling = leftProfile.IsSkewed || rightProfile.IsSkewed || sharedAmplification > 1.05;

        string strategy;
        if (!requiresHandling)
        {
            strategy = originalOperator;
        }
        else if (sharedAmplification >= 1.5)
        {
            strategy = "SplitSkewJoin";
        }
        else if (multiplier >= 2.5)
        {
            strategy = "SaltedHashJoin";
        }
        else
        {
            strategy = "BroadcastHeavyHitter";
        }

        return new AdjustedJoinEstimate(
            BaseCost: baseCost,
            AdjustedCost: adjustedCost,
            SkewMultiplier: multiplier,
            RecommendedStrategy: strategy,
            RequiresSkewHandling: requiresHandling);
    }

    public double EstimateHeavyHitterAmplification(SkewProfile leftProfile, SkewProfile rightProfile)
    {
        ArgumentNullException.ThrowIfNull(leftProfile);
        ArgumentNullException.ThrowIfNull(rightProfile);

        if (leftProfile.HeavyHitters.Count == 0 || rightProfile.HeavyHitters.Count == 0 ||
            leftProfile.TotalCount <= 0.0 || rightProfile.TotalCount <= 0.0)
        {
            return 1.0;
        }

        var rightMap = rightProfile.HeavyHitters.ToDictionary(
            k => k.Key,
            k => k.Count / rightProfile.TotalCount,
            StringComparer.Ordinal);

        double overlapProduct = 0.0;
        foreach (KeyFrequency leftKey in leftProfile.HeavyHitters)
        {
            if (rightMap.TryGetValue(leftKey.Key, out double rightShare))
            {
                double leftShare = leftKey.Count / leftProfile.TotalCount;
                overlapProduct += leftShare * rightShare;
            }
        }

        return 1.0 + Math.Min(3.0, overlapProduct * 12.0);
    }

    public double ComputeGiniCoefficient(IReadOnlyList<double> sortedAscendingCounts)
    {
        ArgumentNullException.ThrowIfNull(sortedAscendingCounts);
        int n = sortedAscendingCounts.Count;
        if (n <= 1)
        {
            return 0.0;
        }

        double total = 0.0;
        double weightedSum = 0.0;
        for (int i = 0; i < n; i++)
        {
            double value = sortedAscendingCounts[i];
            if (value < 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(sortedAscendingCounts), "Counts must be non-negative.");
            }

            total += value;
            weightedSum += (2.0 * (i + 1) - n - 1.0) * value;
        }

        if (total <= 0.0)
        {
            return 0.0;
        }

        return Math.Clamp(weightedSum / (n * total), 0.0, 1.0);
    }
}
