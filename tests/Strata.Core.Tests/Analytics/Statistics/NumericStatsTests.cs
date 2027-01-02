using System;
using System.Collections.Generic;
using Strata.Core.Analytics.Statistics;
using Xunit;

namespace Strata.Core.Tests.Analytics.Statistics;

public sealed class NumericStatsTests
{
    [Fact]
    public void RunningVarianceStdDev_ComputesKnownStatistics()
    {
        double[] values = [2.0, 4.0, 4.0, 4.0, 5.0, 5.0, 7.0, 9.0];
        RunningStatsSnapshot snap = RunningVarianceStdDev.Compute(values);

        Assert.Equal(8, snap.Count);
        Assert.Equal(5.0, snap.Mean, 10);
        Assert.Equal(2.0, snap.Min, 10);
        Assert.Equal(9.0, snap.Max, 10);
        Assert.Equal(40.0, snap.Sum, 10);
        Assert.Equal(4.0, snap.PopulationVariance, 10);
        Assert.Equal(2.0, snap.PopulationStdDev, 10);
        Assert.Equal(32.0 / 7.0, snap.SampleVariance, 10);
        Assert.Equal(Math.Sqrt(32.0 / 7.0), snap.SampleStdDev, 10);
    }

    [Fact]
    public void RunningVarianceStdDev_MergeMatchesSinglePass()
    {
        double[] partA = [1000000.1, 1000000.5, 1000001.2, 999999.8];
        double[] partB = [1000002.0, 999998.9, 1000000.4, 1000001.7, 1000000.0];

        var single = new RunningVarianceStdDev();
        single.AddRange(partA);
        single.AddRange(partB);

        var a = new RunningVarianceStdDev();
        a.AddRange(partA);
        var b = new RunningVarianceStdDev();
        b.AddRange(partB);
        a.Merge(b);

        Assert.Equal(single.Count, a.Count);
        Assert.Equal(single.Mean, a.Mean, 8);
        Assert.Equal(single.SampleVariance, a.SampleVariance, 8);
        Assert.Equal(single.Skewness, a.Skewness, 6);
        Assert.Equal(single.ExcessKurtosis, a.ExcessKurtosis, 6);
        Assert.Equal(single.Min, a.Min, 10);
        Assert.Equal(single.Max, a.Max, 10);
    }

    [Fact]
    public void RunningVarianceStdDev_HandlesConfidenceIntervalAndErrors()
    {
        var calc = new RunningVarianceStdDev();
        Assert.Throws<InvalidOperationException>(() => calc.Mean);
        Assert.Throws<InvalidOperationException>(() => calc.SampleVariance);
        Assert.Throws<ArgumentOutOfRangeException>(() => calc.Add(double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => calc.Add(double.PositiveInfinity));

        calc.AddRange([10.0, 10.0, 10.0]);
        Assert.Equal(0.0, calc.GetZScore(15.0), 10);

        (double lower, double upper) = calc.GetConfidenceInterval();
        Assert.Equal(10.0, lower, 10);
        Assert.Equal(10.0, upper, 10);
    }

    [Fact]
    public void PearsonCorrelationCalc_PerfectPositiveAndNegative()
    {
        var pos = PearsonCorrelationCalc.ComputeBatch([1, 2, 3, 4, 5], [2, 4, 6, 8, 10]);
        Assert.Equal(1.0, pos.Correlation, 10);
        Assert.Equal(1.0, pos.RSquared, 10);
        Assert.Equal(CorrelationStrength.VeryStrong, pos.Strength);
        Assert.True(double.IsPositiveInfinity(pos.TStatistic));

        var neg = PearsonCorrelationCalc.ComputeBatch([1, 2, 3, 4, 5], [10, 8, 6, 4, 2]);
        Assert.Equal(-1.0, neg.Correlation, 10);
        Assert.Equal(CorrelationStrength.VeryStrong, neg.Strength);
        Assert.True(double.IsNegativeInfinity(neg.TStatistic));
    }

    [Fact]
    public void PearsonCorrelationCalc_MergeAndFisherInterval()
    {
        double[] xs = [1, 2, 3, 4, 5, 6, 7, 8];
        double[] ys = [2.1, 3.8, 6.2, 7.9, 10.5, 11.7, 14.3, 16.0];

        var single = new PearsonCorrelationCalc();
        single.AddRange(xs, ys);

        var left = new PearsonCorrelationCalc();
        left.AddRange(xs[..4], ys[..4]);
        var right = new PearsonCorrelationCalc();
        right.AddRange(xs[4..], ys[4..]);
        left.Merge(right);

        Assert.Equal(single.Correlation, left.Correlation, 10);
        Assert.Equal(single.SampleCovariance, left.SampleCovariance, 10);

        (double low, double high) = single.GetFisherZInterval();
        Assert.True(low < single.Correlation && single.Correlation < high);
    }

    [Fact]
    public void PearsonCorrelationCalc_ZeroVarianceAndValidationErrors()
    {
        var calc = new PearsonCorrelationCalc();
        Assert.Throws<InvalidOperationException>(() => calc.Correlation);
        Assert.Throws<ArgumentException>(() => calc.AddRange([1.0, 2.0], [1.0]));

        calc.AddRange([5.0, 5.0, 5.0], [1.0, 2.0, 3.0]);
        Assert.True(calc.HasZeroVariance);
        Assert.Equal(0.0, calc.Correlation, 10);
        Assert.Equal(CorrelationStrength.None, calc.ClassifyStrength());
        Assert.Throws<InvalidOperationException>(() => calc.GetFisherZInterval());
    }

    [Fact]
    public void LinearRegressionSlope_FitsLineAndPredicts()
    {
        double[] xs = [0, 1, 2, 3, 4];
        double[] ys = [3, 5, 7, 9, 11];

        var reg = new LinearRegressionSlope();
        reg.AddRange(xs, ys);

        Assert.Equal(2.0, reg.Slope, 10);
        Assert.Equal(3.0, reg.Intercept, 10);
        Assert.Equal(1.0, reg.RSquared, 10);
        Assert.Equal(0.0, reg.ResidualSumOfSquares, 10);
        Assert.Equal(15.0, reg.Predict(6.0), 10);
        Assert.Equal(0.0, reg.ComputeResidual(6.0, 15.0), 10);
        Assert.Equal([3.0, 7.0, 13.0], reg.PredictMany([0.0, 2.0, 5.0]));
    }

    [Fact]
    public void LinearRegressionSlope_MergeAndIntervalsWithNoise()
    {
        double[] xs = [1, 2, 3, 4, 5, 6];
        double[] ys = [2.2, 4.1, 5.8, 8.3, 9.7, 12.1];

        var single = new LinearRegressionSlope();
        single.AddRange(xs, ys);

        var a = new LinearRegressionSlope();
        a.AddRange(xs[..3], ys[..3]);
        var b = new LinearRegressionSlope();
        b.AddRange(xs[3..], ys[3..]);
        a.Merge(b);

        Assert.Equal(single.Slope, a.Slope, 10);
        Assert.Equal(single.Intercept, a.Intercept, 10);
        Assert.Equal(single.StandardErrorOfEstimate, a.StandardErrorOfEstimate, 10);

        (double sLow, double sHigh) = a.GetSlopeConfidenceInterval(2.776);
        Assert.True(sLow < a.Slope && a.Slope < sHigh);

        (double pLow, double pHigh) = a.GetPredictionInterval(7.0, 2.776);
        double predicted = a.Predict(7.0);
        Assert.True(pLow < predicted && predicted < pHigh);
    }

    [Fact]
    public void LinearRegressionSlope_RejectsVerticalLineAndInvalidInputs()
    {
        var reg = new LinearRegressionSlope();
        Assert.Throws<InvalidOperationException>(() => reg.Slope);
        Assert.Throws<ArgumentOutOfRangeException>(() => reg.Add(double.NaN, 1.0));

        reg.AddRange([2.0, 2.0, 2.0], [1.0, 2.0, 3.0]);
        Assert.Throws<InvalidOperationException>(() => reg.Slope);
    }

    [Fact]
    public void CovarianceMatrixBuilder_BuildsSymmetricPsdMatrix()
    {
        var builder = new CovarianceMatrixBuilder(3, ["x", "y", "z"]);
        double[][] rows =
        [
            [1.0, 2.0, 10.0],
            [2.0, 4.0, 9.0],
            [3.0, 6.0, 8.0],
            [4.0, 8.0, 6.0]
        ];
        builder.AddObservations(rows);

        double[,] cov = builder.BuildCovarianceMatrix();
        double[,] corr = builder.BuildCorrelationMatrix();

        Assert.Equal(3, builder.Dimension);
        Assert.Equal(1, builder.GetColumnIndex("y"));
        Assert.Equal(cov[0, 1], cov[1, 0], 10);
        Assert.Equal(cov[0, 2], cov[2, 0], 10);
        Assert.Equal(1.0, corr[0, 1], 10);
        Assert.True(corr[0, 2] < -0.95);
        Assert.True(builder.IsPositiveSemiDefinite());
        Assert.True(builder.Trace() > 0.0);

        IReadOnlyList<CorrelatedPair> top = builder.GetTopCorrelatedPairs(2);
        Assert.Equal(2, top.Count);
        Assert.Equal(1.0, top[0].Correlation, 10);
    }

    [Fact]
    public void CovarianceMatrixBuilder_MergeMatchesBatch()
    {
        double[][] rows =
        [
            [1.0, 5.0],
            [2.0, 3.0],
            [3.0, 8.0],
            [4.0, 6.0],
            [5.0, 9.0]
        ];

        double[,] batchCov = CovarianceMatrixBuilder.FromRows(rows);

        var left = new CovarianceMatrixBuilder(2);
        left.AddObservations(rows[..2]);
        var right = new CovarianceMatrixBuilder(2);
        right.AddObservations(rows[2..]);
        left.Merge(right);

        double[,] mergedCov = left.BuildCovarianceMatrix();
        Assert.Equal(batchCov[0, 0], mergedCov[0, 0], 10);
        Assert.Equal(batchCov[0, 1], mergedCov[0, 1], 10);
        Assert.Equal(batchCov[1, 1], mergedCov[1, 1], 10);
    }

    [Fact]
    public void OutlierIqrDetector_DetectsMildAndExtremeOutliersAndWinsorizes()
    {
        double[] values = [10, 11, 12, 12, 13, 13, 14, 15, 21, 100];
        var detector = new OutlierIqrDetector();

        OutlierDetectionReport report = detector.Analyze(values);
        Assert.Equal(10, report.TotalCount);
        Assert.Equal(1, report.MildCount);
        Assert.Equal(1, report.ExtremeCount);
        Assert.Equal(2, report.Outliers.Count);
        Assert.Equal(OutlierSeverity.Mild, report.Outliers[0].Severity);
        Assert.Equal(OutlierSeverity.Extreme, report.Outliers[1].Severity);

        double[] inliers = detector.FilterInliers(values);
        Assert.Equal(8, inliers.Length);

        double[] winsorized = detector.Winsorize(values);
        Assert.Equal(report.Thresholds.UpperMildFence, winsorized[8], 10);
        Assert.Equal(report.Thresholds.UpperMildFence, winsorized[9], 10);
    }

    [Fact]
    public void OutlierIqrDetector_SupportsQuantileMethodsAndModifiedZScores()
    {
        double[] sorted = [10, 20, 30, 40];
        Assert.Equal(17.5, OutlierIqrDetector.ComputeQuantile(sorted, 0.25, QuantileMethod.Linear), 10);
        Assert.Equal(10.0, OutlierIqrDetector.ComputeQuantile(sorted, 0.25, QuantileMethod.Lower), 10);
        Assert.Equal(20.0, OutlierIqrDetector.ComputeQuantile(sorted, 0.25, QuantileMethod.Higher), 10);
        Assert.Equal(15.0, OutlierIqrDetector.ComputeQuantile(sorted, 0.25, QuantileMethod.Midpoint), 10);
        Assert.Equal(20.0, OutlierIqrDetector.ComputeQuantile(sorted, 0.25, QuantileMethod.Nearest), 10);

        var detector = new OutlierIqrDetector();
        double[] zScores = detector.ComputeModifiedZScores([10, 11, 12, 12, 13, 14, 50]);
        Assert.True(zScores[^1] > 3.5);
        Assert.Throws<ArgumentException>(() => detector.Analyze([]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new OutlierIqrDetector(2.0, 1.0));
    }
}
