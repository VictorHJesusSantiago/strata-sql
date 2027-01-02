using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Verification.OptimizerSuite;
using Xunit;

namespace Strata.Core.Tests.Verification.OptimizerSuite;

public sealed class OptimizerIntegrationSuiteTests
{
    [Fact]
    public void HistogramSkewScenario_GeneratesNormalizedDistributionAndEvaluatesSkew()
    {
        var scenario = new HistogramSkewScenario();
        var config = new SkewScenarioConfig("ZipfHot", 10_000, 50, 1.5, 10);

        var dist = scenario.GenerateDistribution(config);
        Assert.Equal(10_000, dist.Sum(kv => kv.Value));
        Assert.True(dist[0].Value > dist[^1].Value);

        var eval = scenario.EvaluateEqualityProbe(config, 1.0);
        Assert.Equal("ZipfHot", eval.ScenarioName);
        Assert.True(eval.ActualSelectivity > 0.25);
        Assert.True(eval.QError >= 1.0);
        Assert.NotEmpty(eval.Buckets);

        var rangeSel = scenario.EstimateRangeSelectivity(eval.Buckets, 1.0, 50.0, config.TotalRows);
        Assert.InRange(rangeSel, 0.5, 1.0);

        var outOfRangeSel = scenario.EstimateEqualitySelectivity(eval.Buckets, 999.0, config.TotalRows);
        Assert.Equal(0.0, outOfRangeSel);

        var hot = scenario.EvaluateHotKeyCoverage(config, 3);
        Assert.True(hot.MassFraction > 0.5);
        Assert.Equal(3, hot.TopK);
    }

    [Fact]
    public void HistogramSkewScenario_RejectsInvalidArguments()
    {
        var scenario = new HistogramSkewScenario();
        Assert.Throws<ArgumentException>(() =>
            scenario.GenerateDistribution(new SkewScenarioConfig("", 100, 5, 1.0, 2)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            scenario.GenerateDistribution(new SkewScenarioConfig("Bad", 0, 5, 1.0, 2)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            scenario.BuildEquiDepthHistogram(Array.Empty<KeyValuePair<double, long>>(), 0));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            scenario.EvaluateHotKeyCoverage(new SkewScenarioConfig("Ok", 100, 5, 0.0, 2), 0));
    }

    [Fact]
    public void JoinOrderPermutationChecker_EnumeratesAndVerifiesAssociativity()
    {
        var checker = new JoinOrderPermutationChecker();
        var relations = new[]
        {
            new RelationStat("Orders", 100_000, 64),
            new RelationStat("Customers", 5_000, 128),
            new RelationStat("Region", 10, 32)
        };
        var edges = new[]
        {
            new JoinEdge("Orders", "Customers", 0.0002),
            new JoinEdge("Customers", "Region", 0.1)
        };

        var report = checker.EvaluateAllOrders(relations, edges);
        Assert.Equal(6, report.PermutationsEvaluated);
        Assert.True(report.CostSpreadRatio >= 1.0);
        Assert.False(report.HasCartesianRisk);
        Assert.True(report.OptimalPlan.EstimatedCost <= report.WorstPlan.EstimatedCost);

        var assoc = checker.VerifyAssociativity(relations[0], relations[1], relations[2], 0.0002, 0.1);
        Assert.True(assoc.IsEquivalent);
        Assert.True(assoc.RelativeDifference <= 0.01);

        Assert.True(checker.HasConnectingEdge(new HashSet<string> { "Orders" }, "Customers", edges));
        Assert.False(checker.HasConnectingEdge(new HashSet<string> { "Orders" }, "Region", edges));
    }

    [Fact]
    public void JoinOrderPermutationChecker_DetectsCartesianRiskAndErrors()
    {
        var checker = new JoinOrderPermutationChecker();
        var relations = new[]
        {
            new RelationStat("A", 100, 16),
            new RelationStat("B", 200, 16),
            new RelationStat("C", 300, 16)
        };
        var report = checker.EvaluateAllOrders(relations, new[] { new JoinEdge("A", "B", 0.1) });
        Assert.True(report.HasCartesianRisk);

        Assert.Throws<ArgumentException>(() =>
            checker.EnumeratePermutations(Array.Empty<RelationStat>(), Array.Empty<JoinEdge>()));
        Assert.Throws<ArgumentException>(() =>
            checker.EnumeratePermutations(
                new[] { new RelationStat("Dup", 10, 8), new RelationStat("Dup", 20, 8) },
                Array.Empty<JoinEdge>()));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            checker.VerifyAssociativity(relations[0], relations[1], relations[2], 0.1, 0.1, -0.5));
    }

    [Fact]
    public void ConstantFoldEquivalenceProbe_FoldsAndVerifiesSamples()
    {
        var probe = new ConstantFoldEquivalenceProbe();
        ExprNode expr = new BinaryExpr(
            "+",
            new BinaryExpr("*", new VariableExpr("x"), new LiteralExpr(1.0)),
            new BinaryExpr("+", new LiteralExpr(2.0), new LiteralExpr(3.0)));

        var samples = new List<IReadOnlyDictionary<string, double>>
        {
            new Dictionary<string, double> { ["x"] = 0.0 },
            new Dictionary<string, double> { ["x"] = -4.5 },
            new Dictionary<string, double> { ["x"] = 12.25 }
        };

        var report = probe.ProbeEquivalence(expr, samples);
        Assert.True(report.AllEquivalent);
        Assert.Null(report.CounterExample);
        Assert.True(report.NodesRemoved >= 4);
        Assert.Equal("((x * 1) + (2 + 3))", report.ExpressionText);

        ExprNode doubleNeg = new UnaryExpr("-", new UnaryExpr("-", new VariableExpr("x")));
        Assert.IsType<VariableExpr>(probe.Fold(doubleNeg));

        ExprNode divZero = new BinaryExpr("/", new LiteralExpr(10.0), new LiteralExpr(0.0));
        var divReport = probe.ProbeEquivalence(divZero, samples);
        Assert.True(divReport.AllEquivalent);
        Assert.IsType<BinaryExpr>(divReport.Folded);
    }

    [Fact]
    public void ConstantFoldEquivalenceProbe_HandlesMissingVariableAndBadTolerance()
    {
        var probe = new ConstantFoldEquivalenceProbe();
        var expr = new VariableExpr("missing");
        Assert.Throws<KeyNotFoundException>(() =>
            probe.Evaluate(expr, new Dictionary<string, double>()));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            probe.ProbeEquivalence(expr, Array.Empty<IReadOnlyDictionary<string, double>>(), -1.0));
    }

    [Fact]
    public void PlanDiffRegressionChecker_DetectsOperatorCostAndFullScanRegressions()
    {
        var checker = new PlanDiffRegressionChecker();
        var baseline = new PlanNode(
            "Filter",
            "id > 10",
            100.0,
            50,
            new[]
            {
                new PlanNode("IndexScan", "orders_pkey", 80.0, 50, Array.Empty<PlanNode>())
            });
        var candidate = new PlanNode(
            "Filter",
            "id > 10",
            250.0,
            500,
            new[]
            {
                new PlanNode("SeqScan", "orders", 230.0, 500, Array.Empty<PlanNode>())
            });

        var report = checker.ComparePlans(baseline, candidate, new RegressionThresholds(1.25, 2.0, true));
        Assert.True(report.HasRegressions);
        Assert.Equal(2.5, report.TotalCostRatio, 3);
        Assert.Contains(report.Violations, v => v.Contains("SeqScan", StringComparison.Ordinal));
        Assert.Contains(report.Diffs, d => d.Kind == "OperatorChanged");

        string fp = checker.ComputePlanFingerprint(baseline);
        Assert.Equal("Filter(id > 10)[IndexScan(orders_pkey)]", fp);

        string formatted = checker.FormatDiffReport(report);
        Assert.Contains("REGRESSION", formatted, StringComparison.Ordinal);

        var batch = checker.EvaluateBatch(
            new Dictionary<string, (PlanNode, PlanNode)> { ["q1"] = (baseline, baseline) });
        Assert.False(batch["q1"].HasRegressions);
    }

    [Fact]
    public void CostAccuracyValidator_ComputesMetricsAndVerdicts()
    {
        var validator = new CostAccuracyValidator();
        var accurate = new[]
        {
            new CostObservation("q1", 10.0, 12.0, 100, 110),
            new CostObservation("q2", 50.0, 45.0, 500, 480),
            new CostObservation("q3", 200.0, 210.0, 2000, 2050),
            new CostObservation("q4", 1000.0, 950.0, 9000, 8800)
        };

        var goodVerdict = validator.Validate(accurate);
        Assert.True(goodVerdict.IsAcceptable);
        Assert.Empty(goodVerdict.Outliers);
        Assert.True(goodVerdict.Metrics.SpearmanRankCorrelation > 0.99);
        Assert.True(goodVerdict.Metrics.MedianQError < 1.3);

        var skewed = new[]
        {
            new CostObservation("s1", 100.0, 1.0, 100, 10),
            new CostObservation("s2", 1.0, 100.0, 10, 100),
            new CostObservation("s3", 50.0, 50.0, 50, 50)
        };
        var badVerdict = validator.Validate(skewed, maxMedianQError: 2.0, maxP95QError: 10.0, minRankCorrelation: 0.7);
        Assert.False(badVerdict.IsAcceptable);
        Assert.Equal(2, badVerdict.Outliers.Count);
        Assert.NotEmpty(badVerdict.Warnings);

        Assert.Throws<ArgumentException>(() => validator.Analyze(Array.Empty<CostObservation>()));
        Assert.Throws<ArgumentOutOfRangeException>(() => validator.ComputeQError(-1.0, 5.0));
        Assert.Throws<ArgumentOutOfRangeException>(() => validator.ComputePercentile(new[] { 1.0, 2.0 }, 150.0));
    }
}
