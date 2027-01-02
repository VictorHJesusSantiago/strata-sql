using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Optimizer.JoinDp;
using Xunit;

namespace Strata.Core.Tests.Optimizer.JoinDp;

public sealed class DpJoinCostTests
{
    [Fact]
    public void DynamicProgrammingJoinOrder_FindsConnectedPlanAndExtractsOrder()
    {
        var optimizer = new DynamicProgrammingJoinOrder();
        var relations = new List<RelationStats>
        {
            new("orders", 10000, 128),
            new("customers", 1000, 64),
            new("lineitem", 50000, 200),
            new("nation", 25, 48)
        };
        var predicates = new List<JoinPredicate>
        {
            new(0, 1, 0.001),
            new(0, 2, 0.0005),
            new(1, 3, 0.04)
        };

        JoinOrderNode plan = optimizer.Optimize(relations, predicates, allowBushy: true);
        IReadOnlyList<int> leafOrder = optimizer.ExtractJoinOrder(plan);
        string formatted = optimizer.FormatPlanTree(plan, relations);

        Assert.Equal(0b1111UL, plan.RelationMask);
        Assert.Equal(4, leafOrder.Count);
        Assert.Equal(new[] { 0, 1, 2, 3 }, leafOrder.OrderBy(x => x).ToArray());
        Assert.True(plan.EstimatedCost > 0.0);
        Assert.Contains("orders", formatted);
    }

    [Fact]
    public void DynamicProgrammingJoinOrder_DisconnectedGraphRequiresCartesianFlag()
    {
        var optimizer = new DynamicProgrammingJoinOrder();
        var relations = new List<RelationStats>
        {
            new("a", 100, 64),
            new("b", 200, 64)
        };

        Assert.Throws<InvalidOperationException>(() =>
            optimizer.Optimize(relations, Array.Empty<JoinPredicate>(), allowCartesian: false));

        JoinOrderNode crossPlan = optimizer.Optimize(relations, Array.Empty<JoinPredicate>(), allowCartesian: true);
        Assert.Equal("CrossJoin", crossPlan.OperatorName);
        Assert.Equal(20000.0, crossPlan.EstimatedRows, precision: 3);
    }

    [Fact]
    public void DynamicProgrammingJoinOrder_ValidatesInputs()
    {
        var optimizer = new DynamicProgrammingJoinOrder();
        Assert.Throws<ArgumentException>(() =>
            optimizer.Optimize(Array.Empty<RelationStats>(), Array.Empty<JoinPredicate>()));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            optimizer.Optimize(
                new[] { new RelationStats("a", 10, 32), new RelationStats("b", 10, 32) },
                new[] { new JoinPredicate(0, 1, 0.0) }));
    }

    [Fact]
    public void BushyJoinTreeEvaluator_DistinguishesBushyVsLeftDeep()
    {
        var evaluator = new BushyJoinTreeEvaluator();
        var scanA = new JoinOrderNode(1UL, 1000, 10, null, null, 0, "Scan");
        var scanB = new JoinOrderNode(2UL, 500, 5, null, null, 1, "Scan");
        var scanC = new JoinOrderNode(4UL, 800, 8, null, null, 2, "Scan");
        var scanD = new JoinOrderNode(8UL, 200, 2, null, null, 3, "Scan");

        var bushy = new JoinOrderNode(
            0b1111UL,
            400,
            0,
            new JoinOrderNode(0b0011UL, 200, 0, scanA, scanB, null, "HashJoin"),
            new JoinOrderNode(0b1100UL, 150, 0, scanC, scanD, null, "MergeJoin"),
            null,
            "HashJoin");

        var leftDeep = new JoinOrderNode(
            0b1111UL,
            400,
            0,
            new JoinOrderNode(
                0b0111UL,
                300,
                0,
                new JoinOrderNode(0b0011UL, 200, 0, scanA, scanB, null, "HashJoin"),
                scanC,
                null,
                "HashJoin"),
            scanD,
            null,
            "HashJoin");

        TreeEvaluationReport bushyReport = evaluator.Evaluate(bushy);
        TreeEvaluationReport leftReport = evaluator.Evaluate(leftDeep);

        Assert.True(bushyReport.IsBushy);
        Assert.False(leftReport.IsBushy);
        Assert.Equal(3, bushyReport.TreeDepth);
        Assert.Equal(4, leftReport.TreeDepth);
        Assert.Equal(1.0, bushyReport.BalanceRatio, precision: 6);
        Assert.Equal(3, evaluator.CollectIntermediateNodes(bushy).Count);
        Assert.Equal(4, evaluator.ComputeLeafCount(bushy));
        Assert.True(evaluator.ComputeSpeedupRatio(leftDeep, bushy) > 0.0);
        Assert.NotNull(evaluator.SelectCheaperTree(bushy, leftDeep));
    }

    [Fact]
    public void CostModelCalibrator_RecoversLinearModelAndFiltersOutliers()
    {
        var calibrator = new CostModelCalibrator(ridgeLambda: 1e-9, minSamples: 4);
        var observations = new List<CostObservation>
        {
            new(100, 10, 1024, 5.0 + 0.02 * 100 + 1.5 * 10 + 0.001 * 1024),
            new(500, 20, 2048, 5.0 + 0.02 * 500 + 1.5 * 20 + 0.001 * 2048),
            new(1000, 50, 4096, 5.0 + 0.02 * 1000 + 1.5 * 50 + 0.001 * 4096),
            new(2000, 30, 8192, 5.0 + 0.02 * 2000 + 1.5 * 30 + 0.001 * 8192),
            new(3000, 80, 16384, 5.0 + 0.02 * 3000 + 1.5 * 80 + 0.001 * 16384),
            new(1500, 40, 2048, 5.0 + 0.02 * 1500 + 1.5 * 40 + 0.001 * 2048)
        };

        CalibratedCostCoefficients model = calibrator.Calibrate(observations);
        Assert.Equal(5.0, model.StartupCostMs, precision: 2);
        Assert.Equal(0.02, model.CpuRowCostMs, precision: 4);
        Assert.Equal(1.5, model.IoPageCostMs, precision: 2);
        Assert.True(model.RSquared > 0.999);
        Assert.True(calibrator.ComputeMeanAbsolutePercentageError(model, observations) < 0.5);

        var withOutlier = new List<CostObservation>(observations)
        {
            new(1000, 20, 1024, 9999.0),
            new(800, 15, 512, 5.0 + 0.02 * 800 + 1.5 * 15 + 0.001 * 512)
        };
        IReadOnlyList<CostObservation> filtered = calibrator.FilterOutliersByResidual(model, withOutlier, maxZScore: 2.0);
        Assert.True(filtered.Count < withOutlier.Count);
    }

    [Fact]
    public void CostModelCalibrator_RejectsInsufficientSamples()
    {
        var calibrator = new CostModelCalibrator();
        var few = new[]
        {
            new CostObservation(10, 1, 100, 2.0),
            new CostObservation(20, 2, 200, 3.0)
        };

        Assert.Throws<ArgumentException>(() => calibrator.Calibrate(few));
    }

    [Fact]
    public void HistogramJoinSelectivity_ComputesEquiRangeAndFilterSelectivity()
    {
        var estimator = new HistogramJoinSelectivity();
        var left = new List<HistogramBucket>
        {
            new(0, 10, 100, 10),
            new(10, 20, 200, 20)
        };
        var right = new List<HistogramBucket>
        {
            new(5, 15, 150, 15),
            new(15, 30, 150, 15)
        };

        double equiSel = estimator.EstimateEquiJoinSelectivity(left, right);
        double rangeSel = estimator.EstimateRangeJoinSelectivity(left, right, leftLessOrEqualRight: true);
        double eqFilter = estimator.EstimateEqualityFilterSelectivity(left, 12.0);

        Assert.InRange(equiSel, 0.01, 0.25);
        Assert.InRange(rangeSel, 0.5, 1.0);
        Assert.Equal((200.0 / 20.0) / 300.0, eqFilter, precision: 6);
    }

    [Fact]
    public void HistogramJoinSelectivity_RejectsOverlappingBuckets()
    {
        var estimator = new HistogramJoinSelectivity();
        var overlapping = new List<HistogramBucket>
        {
            new(0, 10, 50, 5),
            new(8, 20, 50, 5)
        };

        Assert.Throws<ArgumentException>(() => estimator.EstimateEqualityFilterSelectivity(overlapping, 5.0));
    }

    [Fact]
    public void SkewDetectionCostAdjuster_DetectsHeavyHittersAndRecommendsSplitStrategy()
    {
        var adjuster = new SkewDetectionCostAdjuster();
        var skewedLeft = new List<KeyFrequency>
        {
            new("hot", 800),
            new("a", 50),
            new("b", 50),
            new("c", 50),
            new("d", 50)
        };
        var skewedRight = new List<KeyFrequency>
        {
            new("hot", 700),
            new("a", 100),
            new("x", 100),
            new("y", 100)
        };

        SkewProfile leftProfile = adjuster.AnalyzeSkew(skewedLeft);
        SkewProfile rightProfile = adjuster.AnalyzeSkew(skewedRight);
        AdjustedJoinEstimate estimate = adjuster.AdjustJoinCost(100.0, leftProfile, rightProfile);

        Assert.True(leftProfile.IsSkewed);
        Assert.True(leftProfile.GiniCoefficient > 0.5);
        Assert.Equal("hot", leftProfile.HeavyHitters[0].Key);
        Assert.True(estimate.RequiresSkewHandling);
        Assert.True(estimate.AdjustedCost > 100.0);
        Assert.Equal("SplitSkewJoin", estimate.RecommendedStrategy);
    }

    [Fact]
    public void SkewDetectionCostAdjuster_UniformDistributionStaysUnchanged()
    {
        var adjuster = new SkewDetectionCostAdjuster(heavyHitterShareThreshold: 0.25);
        var uniform = Enumerable.Range(0, 10)
            .Select(i => new KeyFrequency($"k{i}", 100.0))
            .ToList();

        SkewProfile profile = adjuster.AnalyzeSkew(uniform);
        AdjustedJoinEstimate estimate = adjuster.AdjustJoinCost(50.0, profile, profile, "MergeJoin");

        Assert.Equal(0.0, profile.GiniCoefficient, precision: 6);
        Assert.False(profile.IsSkewed);
        Assert.False(estimate.RequiresSkewHandling);
        Assert.Equal("MergeJoin", estimate.RecommendedStrategy);
    }
}
