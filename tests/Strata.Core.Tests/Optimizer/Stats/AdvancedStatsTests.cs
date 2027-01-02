using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Optimizer.Stats;
using Xunit;

namespace Strata.Core.Tests.Optimizer.Stats;

public sealed class AdvancedStatsTests
{
    [Fact]
    public void MostCommonValuesList_BuildsAndEstimatesSelectivityAccurately()
    {
        string?[] values = ["US", "US", "US", "US", "CA", "CA", "MX", "BR", null, null];
        MostCommonValuesList mcv = MostCommonValuesList.Build("country", values, maxEntries: 2);

        Assert.Equal("country", mcv.ColumnName);
        Assert.Equal(10, mcv.TotalRows);
        Assert.Equal(2, mcv.NullCount);
        Assert.Equal(4, mcv.DistinctCount);
        Assert.Equal(2, mcv.Entries.Count);
        Assert.Equal("US", mcv.Entries[0].Value);
        Assert.Equal(4, mcv.Entries[0].Frequency);
        Assert.Equal(0.4, mcv.EstimateEqualitySelectivity("US"), 6);
        Assert.Equal(0.2, mcv.EstimateEqualitySelectivity("CA"), 6);
        Assert.Equal(0.2, mcv.EstimateEqualitySelectivity(null), 6);
        Assert.Equal(0.1, mcv.EstimateEqualitySelectivity("MX"), 6);
        Assert.Equal(0.6, mcv.EstimateInListSelectivity(["US", "US", "CA"]), 6);
        Assert.Equal(0.4, mcv.EstimateNotEqualSelectivity("US"), 6);
        Assert.True(mcv.ComputeSkewRatio() > 1.5);
    }

    [Fact]
    public void MostCommonValuesList_ThresholdMergeAndValidationErrors()
    {
        Dictionary<string, long> left = new() { ["a"] = 50, ["b"] = 30, ["c"] = 20 };
        Dictionary<string, long> right = new() { ["a"] = 10, ["b"] = 40, ["d"] = 50 };

        MostCommonValuesList m1 = MostCommonValuesList.BuildFromFrequencies("k", left, 0, maxEntries: 5, minFrequencyThreshold: 0.25);
        Assert.Equal(2, m1.Entries.Count);

        MostCommonValuesList m2 = MostCommonValuesList.BuildFromFrequencies("k", right, 5, maxEntries: 5);
        MostCommonValuesList merged = m1.Merge(m2, maxEntries: 3);
        Assert.Equal(70, merged.Entries[0].Frequency);
        Assert.Equal("b", merged.Entries[0].Value);
        Assert.Equal(5, merged.NullCount);

        MostCommonValuesList otherCol = MostCommonValuesList.Build("other", ["x"], maxEntries: 1);
        Assert.Throws<ArgumentException>(() => m1.Merge(otherCol, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => MostCommonValuesList.Build("k", ["x"], -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => MostCommonValuesList.Build("k", ["x"], 1, 1.5));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            MostCommonValuesList.BuildFromFrequencies("k", new Dictionary<string, long> { ["x"] = 0 }, 0, 1));
    }

    [Fact]
    public void EquiDepthHistogramBuilder_BuildsBalancedBucketsAndIsolatesHeavyHitter()
    {
        List<double> values = Enumerable.Range(1, 20).Select(i => (double)i).ToList();
        EquiDepthHistogram histogram = EquiDepthHistogramBuilder.Build("id", values, targetBucketCount: 4);

        Assert.Equal(20, histogram.TotalRows);
        Assert.Equal(1.0, histogram.GlobalMin);
        Assert.Equal(20.0, histogram.GlobalMax);
        Assert.Equal(4, histogram.Buckets.Count);
        Assert.All(histogram.Buckets, b => Assert.Equal(5, b.RowCount));
        Assert.Equal(1.0, histogram.EstimateRangeSelectivity(null, true, null, true), 6);
        Assert.Equal(0.5, histogram.EstimateRangeSelectivity(1.0, true, 10.0, true), 1);
        Assert.Equal(1.0, histogram.EstimatePercentile(0.0));
        Assert.Equal(20.0, histogram.EstimatePercentile(1.0));
        Assert.InRange(histogram.EstimatePercentile(0.5), 9.0, 12.0);
        Assert.Equal(-1, histogram.GetBucketForValue(999.0));

        List<double> skewed = [1, 2, 3, 10, 10, 10, 10, 10, 10, 11];
        EquiDepthHistogram skewHist = EquiDepthHistogramBuilder.Build("skew", skewed, targetBucketCount: 4);
        Assert.Contains(skewHist.Buckets, b => b.IsHighFrequency && b.LowerBound == 10.0 && b.RowCount == 6);
        Assert.Equal(0.6, skewHist.EstimateEqualitySelectivity(10.0), 6);
    }

    [Fact]
    public void EquiDepthHistogramBuilder_NullableLongsAndErrorPaths()
    {
        EquiDepthHistogram fromNullable = EquiDepthHistogramBuilder.BuildFromNullable("price", [null, 10.0, 20.0, null], 2);
        Assert.Equal(4, fromNullable.TotalRows);
        Assert.Equal(2, fromNullable.NullCount);
        Assert.Equal(0.5, fromNullable.NullFraction, 6);

        EquiDepthHistogram fromLongs = EquiDepthHistogramBuilder.BuildFromLongs("qty", [5L, 10L, 15L], 2);
        Assert.Equal(3, fromLongs.TotalRows);

        EquiDepthHistogram empty = EquiDepthHistogramBuilder.Build("empty", Array.Empty<double>(), 4);
        Assert.Equal(0.0, empty.EstimateEqualitySelectivity(5.0));
        Assert.Throws<InvalidOperationException>(() => empty.EstimatePercentile(0.5));
        Assert.Throws<ArgumentException>(() => EquiDepthHistogramBuilder.Build("bad", [1.0, double.NaN], 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => EquiDepthHistogramBuilder.Build("bad", [1.0], 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => fromLongs.EstimatePercentile(1.2));
    }

    [Fact]
    public void MultiColumnDependencyStat_DetectsFunctionalDependencyAndAdjustsSelectivity()
    {
        List<IReadOnlyList<string?>> rows =
        [
            ["94105", "CA", "SF"],
            ["94105", "CA", "SF"],
            ["10001", "NY", "NYC"],
            ["10001", "NY", "NYC"],
            ["60601", "IL", "CHI"],
            ["60601", "IL", "CHI"]
        ];

        MultiColumnDependencyStat stat = MultiColumnDependencyStat.Analyze(
            "addresses",
            ["zip", "state", "city"],
            rows,
            minDependencyDegree: 0.5,
            maxDeterminantSize: 2);

        Assert.True(stat.TryGetDependencyDegree(["zip"], "state", out double degree));
        Assert.Equal(1.0, degree, 6);

        Dictionary<string, double> sels = new() { ["zip"] = 0.33, ["state"] = 0.33 };
        double adjusted = stat.AdjustCombinedSelectivity(sels);
        Assert.Equal(0.33, adjusted, 6);

        Dictionary<string, long> ndvs = new() { ["zip"] = 3, ["state"] = 3 };
        long compositeNdv = stat.EstimateCompositeDistinctCount(["zip", "state"], ndvs);
        Assert.Equal(3, compositeNdv);

        Assert.Throws<ArgumentException>(() => MultiColumnDependencyStat.Analyze("t", ["only_one"], Array.Empty<IReadOnlyList<string?>>()));
        Assert.Throws<ArgumentException>(() => MultiColumnDependencyStat.Analyze("t", ["a", "a"], Array.Empty<IReadOnlyList<string?>>()));
        Assert.Throws<ArgumentException>(() => MultiColumnDependencyStat.Analyze("t", ["a", "b"], [["1"]]));
    }

    [Fact]
    public void CorrelationFactorEstimator_ComputesPhysicalPearsonSpearmanAndCost()
    {
        CorrelationFactorEstimator estimator = new(clusteringThreshold: 0.8);

        double[] sorted = [10, 20, 30, 40, 50];
        CorrelationEstimate asc = estimator.EstimatePhysicalAccess(sorted);
        Assert.Equal(1.0, asc.PhysicalCorrelation, 6);
        Assert.True(asc.IsClustered);
        Assert.False(asc.IsReverseClustered);
        Assert.Equal(0.0, asc.RandomPageFactor, 6);

        double[] reversed = [50, 40, 30, 20, 10];
        CorrelationEstimate desc = estimator.EstimatePhysicalAccess(reversed);
        Assert.Equal(-1.0, desc.PhysicalCorrelation, 6);
        Assert.True(desc.IsReverseClustered);

        ColumnPairCorrelation pair = estimator.EstimatePairCorrelation("x", "y", [1, 2, 2, 4], [10, 20, 20, 40]);
        Assert.Equal(1.0, pair.PearsonR, 6);
        Assert.Equal(1.0, pair.SpearmanRho, 6);

        double clusteredMult = CorrelationFactorEstimator.EstimateIndexScanCostMultiplier(1.0, 0.25);
        double randomMult = CorrelationFactorEstimator.EstimateIndexScanCostMultiplier(0.0, 0.25);
        Assert.Equal(1.0, clusteredMult, 6);
        Assert.True(randomMult > clusteredMult);

        Assert.Throws<ArgumentException>(() => CorrelationFactorEstimator.ComputePearsonCorrelation([1, 2], [1]));
        Assert.Throws<ArgumentOutOfRangeException>(() => CorrelationFactorEstimator.EstimateIndexScanCostMultiplier(1.5, 0.2));
    }

    [Fact]
    public void AutoAnalyzeTriggerPolicy_EvaluatesTriggersCooldownAndBatchPriority()
    {
        DateTimeOffset now = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        AutoAnalyzeTriggerPolicy policy = new(
            baseRowThreshold: 50,
            scaleFactor: 0.10,
            minimumCooldown: TimeSpan.FromMinutes(10),
            maxStalenessAge: TimeSpan.FromDays(7),
            deleteHeavyMultiplier: 2.0,
            neverAnalyzedMinRows: 10);

        TableModificationStats truncated = new("events", 1000, 0, 0, 0, 1, now.AddMinutes(-1), true);
        TableModificationStats neverAnalyzed = new("users", 100, 100, 0, 0, 0, null, false);
        TableModificationStats cooling = new("orders", 1000, 500, 0, 0, 0, now.AddMinutes(-3), true);
        TableModificationStats stale = new("logs", 1000, 5, 0, 0, 0, now.AddDays(-10), true);
        TableModificationStats deleteHeavy = new("sessions", 100, 0, 0, 35, 0, now.AddHours(-1), true);
        TableModificationStats fresh = new("config", 100, 2, 0, 0, 0, now.AddHours(-1), true);

        Assert.True(policy.Evaluate(truncated, now).ShouldAnalyze);
        Assert.True(policy.Evaluate(neverAnalyzed, now).ShouldAnalyze);
        Assert.False(policy.Evaluate(cooling, now).ShouldAnalyze);
        Assert.True(policy.Evaluate(stale, now).ShouldAnalyze);
        Assert.True(policy.Evaluate(deleteHeavy, now).ShouldAnalyze);
        Assert.False(policy.Evaluate(fresh, now).ShouldAnalyze);

        IReadOnlyList<AutoAnalyzeDecision> topTwo = policy.SelectNextCandidates(
            [fresh, stale, truncated, neverAnalyzed, cooling, deleteHeavy],
            now,
            maxConcurrent: 2);
        Assert.Equal(2, topTwo.Count);
        Assert.Equal("events", topTwo[0].TableName);
        Assert.Equal("users", topTwo[1].TableName);

        Assert.Throws<ArgumentOutOfRangeException>(() => new AutoAnalyzeTriggerPolicy(scaleFactor: -0.1));
        Assert.Throws<ArgumentOutOfRangeException>(() => policy.Evaluate(fresh with { RowCount = -1 }, now));
    }
}
