using System;
using System.Collections.Generic;

namespace Strata.Core.Optimizer.Stats;

public sealed record CorrelationEstimate(
    double PhysicalCorrelation,
    double AbsoluteCorrelation,
    bool IsClustered,
    bool IsReverseClustered,
    double RandomPageFactor,
    long SampleSize);

public sealed record ColumnPairCorrelation(
    string LeftColumn,
    string RightColumn,
    double PearsonR,
    double SpearmanRho,
    long SampleSize);

public sealed class CorrelationFactorEstimator
{
    public double ClusteringThreshold { get; }
    public int MinimumSampleSize { get; }

    public CorrelationFactorEstimator(double clusteringThreshold = 0.75, int minimumSampleSize = 2)
    {
        if (double.IsNaN(clusteringThreshold) || clusteringThreshold <= 0.0 || clusteringThreshold > 1.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(clusteringThreshold),
                "Clustering threshold must be in (0.0, 1.0].");
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(minimumSampleSize, 2);
        ClusteringThreshold = clusteringThreshold;
        MinimumSampleSize = minimumSampleSize;
    }

    public CorrelationEstimate EstimatePhysicalAccess(IReadOnlyList<double> physicalOrderValues)
    {
        ArgumentNullException.ThrowIfNull(physicalOrderValues);
        double correlation = ComputePhysicalCorrelation(physicalOrderValues);
        double absCorr = Math.Abs(correlation);
        bool isClustered = correlation >= ClusteringThreshold;
        bool isReverseClustered = correlation <= -ClusteringThreshold;
        double randomFactor = Math.Clamp(1.0 - (correlation * correlation), 0.0, 1.0);

        return new CorrelationEstimate(
            correlation,
            absCorr,
            isClustered,
            isReverseClustered,
            randomFactor,
            physicalOrderValues.Count);
    }

    public ColumnPairCorrelation EstimatePairCorrelation(
        string leftColumn,
        string rightColumn,
        IReadOnlyList<double> leftValues,
        IReadOnlyList<double> rightValues)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(leftColumn);
        ArgumentException.ThrowIfNullOrWhiteSpace(rightColumn);
        ArgumentNullException.ThrowIfNull(leftValues);
        ArgumentNullException.ThrowIfNull(rightValues);

        if (leftValues.Count != rightValues.Count)
        {
            throw new ArgumentException("Input value sequences must have the same length.", nameof(rightValues));
        }

        double pearson = leftValues.Count < MinimumSampleSize ? 0.0 : ComputePearsonCorrelation(leftValues, rightValues);
        double spearman = leftValues.Count < MinimumSampleSize ? 0.0 : ComputeSpearmanCorrelation(leftValues, rightValues);
        return new ColumnPairCorrelation(leftColumn, rightColumn, pearson, spearman, leftValues.Count);
    }

    public static double ComputePhysicalCorrelation(IReadOnlyList<double> physicalOrderValues)
    {
        ArgumentNullException.ThrowIfNull(physicalOrderValues);
        int n = physicalOrderValues.Count;
        if (n == 0)
        {
            return 0.0;
        }

        if (n == 1)
        {
            ValidateFinite(physicalOrderValues[0], nameof(physicalOrderValues));
            return 1.0;
        }

        double[] positions = new double[n];
        double[] values = new double[n];
        bool allEqual = true;
        double first = physicalOrderValues[0];

        for (int i = 0; i < n; i++)
        {
            double v = physicalOrderValues[i];
            ValidateFinite(v, nameof(physicalOrderValues));
            positions[i] = i;
            values[i] = v;
            if (v != first)
            {
                allEqual = false;
            }
        }

        if (allEqual)
        {
            return 1.0;
        }

        return ComputeSpearmanCorrelation(positions, values);
    }

    public static double ComputePearsonCorrelation(IReadOnlyList<double> x, IReadOnlyList<double> y)
    {
        ArgumentNullException.ThrowIfNull(x);
        ArgumentNullException.ThrowIfNull(y);

        if (x.Count != y.Count)
        {
            throw new ArgumentException("Input value sequences must have the same length.", nameof(y));
        }

        int n = x.Count;
        if (n < 2)
        {
            return 0.0;
        }

        double sumX = 0.0;
        double sumY = 0.0;
        for (int i = 0; i < n; i++)
        {
            ValidateFinite(x[i], nameof(x));
            ValidateFinite(y[i], nameof(y));
            sumX += x[i];
            sumY += y[i];
        }

        double meanX = sumX / n;
        double meanY = sumY / n;
        double covariance = 0.0;
        double varX = 0.0;
        double varY = 0.0;

        for (int i = 0; i < n; i++)
        {
            double dx = x[i] - meanX;
            double dy = y[i] - meanY;
            covariance += dx * dy;
            varX += dx * dx;
            varY += dy * dy;
        }

        double denom = Math.Sqrt(varX * varY);
        if (denom == 0.0)
        {
            return 0.0;
        }

        return Math.Clamp(covariance / denom, -1.0, 1.0);
    }

    public static double ComputeSpearmanCorrelation(IReadOnlyList<double> x, IReadOnlyList<double> y)
    {
        ArgumentNullException.ThrowIfNull(x);
        ArgumentNullException.ThrowIfNull(y);

        if (x.Count != y.Count)
        {
            throw new ArgumentException("Input value sequences must have the same length.", nameof(y));
        }

        if (x.Count < 2)
        {
            return 0.0;
        }

        double[] rankX = ComputeAverageRanks(x, nameof(x));
        double[] rankY = ComputeAverageRanks(y, nameof(y));
        return ComputePearsonCorrelation(rankX, rankY);
    }

    public static double EstimateIndexScanCostMultiplier(double physicalCorrelation, double selectivity)
    {
        if (double.IsNaN(physicalCorrelation) || physicalCorrelation < -1.0 || physicalCorrelation > 1.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(physicalCorrelation),
                "Physical correlation must be between -1.0 and 1.0.");
        }

        if (double.IsNaN(selectivity) || selectivity < 0.0 || selectivity > 1.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(selectivity),
                "Selectivity must be between 0.0 and 1.0.");
        }

        double corrSquared = physicalCorrelation * physicalCorrelation;
        double randomPenalty = 1.0 - corrSquared;
        double selectivityAmplifier = Math.Sqrt(selectivity);
        return 1.0 + (randomPenalty * selectivityAmplifier * 3.0);
    }

    private static double[] ComputeAverageRanks(IReadOnlyList<double> values, string paramName)
    {
        int n = values.Count;
        (double Value, int Index)[] indexed = new (double, int)[n];
        for (int i = 0; i < n; i++)
        {
            double v = values[i];
            ValidateFinite(v, paramName);
            indexed[i] = (v, i);
        }

        Array.Sort(indexed, static (a, b) => a.Value.CompareTo(b.Value));
        double[] ranks = new double[n];
        int start = 0;

        while (start < n)
        {
            int end = start + 1;
            while (end < n && indexed[end].Value == indexed[start].Value)
            {
                end++;
            }

            double avgRank = (start + 1 + end) / 2.0;
            for (int i = start; i < end; i++)
            {
                ranks[indexed[i].Index] = avgRank;
            }

            start = end;
        }

        return ranks;
    }

    private static void ValidateFinite(double value, string paramName)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            throw new ArgumentException("Correlation input values must all be finite numbers.", paramName);
        }
    }
}
