using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Verification.OptimizerSuite;

public sealed record CostObservation(
    string QueryId,
    double PredictedCost,
    double ActualCost,
    long PredictedRows,
    long ActualRows);

public sealed record CostAccuracyMetrics(
    int SampleCount,
    double MedianQError,
    double P95QError,
    double MaxQError,
    double SpearmanRankCorrelation,
    double MeanAbsolutePercentageError,
    double MeanLogBias);

public sealed record CostValidationVerdict(
    bool IsAcceptable,
    CostAccuracyMetrics Metrics,
    IReadOnlyList<string> Outliers,
    IReadOnlyList<string> Warnings);

public sealed class CostAccuracyValidator
{
    public double ComputeQError(double predicted, double actual)
    {
        if (predicted < 0.0 || actual < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(predicted), "Costs must be non-negative.");
        }

        double p = Math.Max(predicted, 1e-6);
        double a = Math.Max(actual, 1e-6);
        return Math.Max(p / a, a / p);
    }

    public double ComputePercentile(IReadOnlyList<double> sortedValues, double percentile)
    {
        ArgumentNullException.ThrowIfNull(sortedValues);
        if (sortedValues.Count == 0)
        {
            throw new ArgumentException("Values cannot be empty.", nameof(sortedValues));
        }

        if (percentile < 0.0 || percentile > 100.0)
        {
            throw new ArgumentOutOfRangeException(nameof(percentile), "Percentile must be in [0, 100].");
        }

        if (sortedValues.Count == 1)
        {
            return sortedValues[0];
        }

        double rank = percentile / 100.0 * (sortedValues.Count - 1);
        int low = (int)Math.Floor(rank);
        int high = (int)Math.Ceiling(rank);
        double weight = rank - low;
        return sortedValues[low] * (1.0 - weight) + sortedValues[high] * weight;
    }

    public double ComputeSpearmanCorrelation(IReadOnlyList<double> predicted, IReadOnlyList<double> actual)
    {
        ArgumentNullException.ThrowIfNull(predicted);
        ArgumentNullException.ThrowIfNull(actual);
        if (predicted.Count != actual.Count)
        {
            throw new ArgumentException("Predicted and actual series must have the same length.");
        }

        if (predicted.Count < 2)
        {
            return 1.0;
        }

        double[] rankPred = ComputeRanks(predicted);
        double[] rankAct = ComputeRanks(actual);
        double meanPred = rankPred.Average();
        double meanAct = rankAct.Average();

        double cov = 0.0;
        double varPred = 0.0;
        double varAct = 0.0;
        for (int i = 0; i < rankPred.Length; i++)
        {
            double dp = rankPred[i] - meanPred;
            double da = rankAct[i] - meanAct;
            cov += dp * da;
            varPred += dp * dp;
            varAct += da * da;
        }

        double denom = Math.Sqrt(varPred * varAct);
        return denom <= 1e-12 ? 0.0 : cov / denom;
    }

    public CostAccuracyMetrics Analyze(IReadOnlyList<CostObservation> observations)
    {
        ArgumentNullException.ThrowIfNull(observations);
        if (observations.Count == 0)
        {
            throw new ArgumentException("At least one observation is required.", nameof(observations));
        }

        var qErrors = new List<double>(observations.Count);
        var predicted = new List<double>(observations.Count);
        var actual = new List<double>(observations.Count);
        double mapeSum = 0.0;
        double logBiasSum = 0.0;

        foreach (var obs in observations)
        {
            qErrors.Add(ComputeQError(obs.PredictedCost, obs.ActualCost));
            predicted.Add(obs.PredictedCost);
            actual.Add(obs.ActualCost);
            double safeActual = Math.Max(obs.ActualCost, 1e-6);
            double safePred = Math.Max(obs.PredictedCost, 1e-6);
            mapeSum += Math.Abs(safePred - safeActual) / safeActual;
            logBiasSum += Math.Log(safePred / safeActual);
        }

        qErrors.Sort();
        double median = ComputePercentile(qErrors, 50.0);
        double p95 = ComputePercentile(qErrors, 95.0);
        double max = qErrors[^1];
        double spearman = ComputeSpearmanCorrelation(predicted, actual);

        return new CostAccuracyMetrics(
            observations.Count,
            median,
            p95,
            max,
            spearman,
            mapeSum / observations.Count,
            logBiasSum / observations.Count);
    }

    public CostValidationVerdict Validate(
        IReadOnlyList<CostObservation> observations,
        double maxMedianQError = 2.0,
        double maxP95QError = 10.0,
        double minRankCorrelation = 0.7)
    {
        var metrics = Analyze(observations);
        var warnings = new List<string>();
        var outliers = new List<string>();

        foreach (var obs in observations)
        {
            if (ComputeQError(obs.PredictedCost, obs.ActualCost) > maxP95QError)
            {
                outliers.Add(obs.QueryId);
            }
        }

        if (metrics.MedianQError > maxMedianQError)
        {
            warnings.Add($"Median Q-error {metrics.MedianQError:F2} exceeds threshold {maxMedianQError:F2}.");
        }

        if (metrics.P95QError > maxP95QError)
        {
            warnings.Add($"P95 Q-error {metrics.P95QError:F2} exceeds threshold {maxP95QError:F2}.");
        }

        if (metrics.SpearmanRankCorrelation < minRankCorrelation)
        {
            warnings.Add($"Spearman rank correlation {metrics.SpearmanRankCorrelation:F2} below {minRankCorrelation:F2}.");
        }

        return new CostValidationVerdict(warnings.Count == 0, metrics, outliers, warnings);
    }

    private static double[] ComputeRanks(IReadOnlyList<double> values)
    {
        var indexed = values
            .Select((v, i) => (Value: v, Index: i))
            .OrderBy(item => item.Value)
            .ToArray();

        double[] ranks = new double[values.Count];
        int i = 0;
        while (i < indexed.Length)
        {
            int j = i;
            while (j + 1 < indexed.Length && Math.Abs(indexed[j + 1].Value - indexed[i].Value) < 1e-12)
            {
                j++;
            }

            double avgRank = (i + j) / 2.0 + 1.0;
            for (int k = i; k <= j; k++)
            {
                ranks[indexed[k].Index] = avgRank;
            }

            i = j + 1;
        }

        return ranks;
    }
}
