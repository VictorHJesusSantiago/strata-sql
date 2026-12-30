using System;
using System.Collections.Generic;

namespace Strata.Core.Analytics.Statistics;

public enum OutlierSeverity
{
    Normal,
    Mild,
    Extreme
}

public enum QuantileMethod
{
    Linear,
    Lower,
    Higher,
    Midpoint,
    Nearest
}

public sealed record IqrThresholds(
    double Q1,
    double Median,
    double Q3,
    double Iqr,
    double LowerMildFence,
    double UpperMildFence,
    double LowerExtremeFence,
    double UpperExtremeFence);

public sealed record OutlierEntry(int Index, double Value, OutlierSeverity Severity, double DistanceFromFence);

public sealed record OutlierDetectionReport(
    int TotalCount,
    IqrThresholds Thresholds,
    IReadOnlyList<OutlierEntry> Outliers,
    int MildCount,
    int ExtremeCount);

public sealed class OutlierIqrDetector
{
    public double MildMultiplier { get; }

    public double ExtremeMultiplier { get; }

    public QuantileMethod Method { get; }

    public OutlierIqrDetector(
        double mildMultiplier = 1.5,
        double extremeMultiplier = 3.0,
        QuantileMethod method = QuantileMethod.Linear)
    {
        if (!double.IsFinite(mildMultiplier) || mildMultiplier < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(mildMultiplier), mildMultiplier, "Mild multiplier must be finite and non-negative.");
        }

        if (!double.IsFinite(extremeMultiplier) || extremeMultiplier < mildMultiplier)
        {
            throw new ArgumentOutOfRangeException(
                nameof(extremeMultiplier),
                extremeMultiplier,
                "Extreme multiplier must be finite and greater than or equal to the mild multiplier.");
        }

        MildMultiplier = mildMultiplier;
        ExtremeMultiplier = extremeMultiplier;
        Method = method;
    }

    public IqrThresholds ComputeThresholds(IReadOnlyList<double> values)
    {
        double[] sorted = CopyAndSort(values);
        double q1 = ComputeQuantile(sorted, 0.25, Method);
        double median = ComputeQuantile(sorted, 0.50, Method);
        double q3 = ComputeQuantile(sorted, 0.75, Method);
        double iqr = Math.Max(0.0, q3 - q1);

        return new IqrThresholds(
            Q1: q1,
            Median: median,
            Q3: q3,
            Iqr: iqr,
            LowerMildFence: q1 - MildMultiplier * iqr,
            UpperMildFence: q3 + MildMultiplier * iqr,
            LowerExtremeFence: q1 - ExtremeMultiplier * iqr,
            UpperExtremeFence: q3 + ExtremeMultiplier * iqr);
    }

    public OutlierSeverity ClassifyValue(double value, IqrThresholds thresholds)
    {
        ArgumentNullException.ThrowIfNull(thresholds);
        if (!double.IsFinite(value))
        {
            throw new ArgumentOutOfRangeException(nameof(value), value, "Value must be finite.");
        }

        if (value < thresholds.LowerExtremeFence || value > thresholds.UpperExtremeFence)
        {
            return OutlierSeverity.Extreme;
        }

        if (value < thresholds.LowerMildFence || value > thresholds.UpperMildFence)
        {
            return OutlierSeverity.Mild;
        }

        return OutlierSeverity.Normal;
    }

    public OutlierDetectionReport Analyze(IReadOnlyList<double> values)
    {
        IqrThresholds thresholds = ComputeThresholds(values);
        var outliers = new List<OutlierEntry>();
        int mildCount = 0;
        int extremeCount = 0;

        for (int i = 0; i < values.Count; i++)
        {
            double value = values[i];
            OutlierSeverity severity = ClassifyValue(value, thresholds);
            if (severity == OutlierSeverity.Normal)
            {
                continue;
            }

            if (severity == OutlierSeverity.Mild)
            {
                mildCount++;
            }
            else
            {
                extremeCount++;
            }

            double distance = value < thresholds.LowerMildFence
                ? thresholds.LowerMildFence - value
                : value - thresholds.UpperMildFence;

            outliers.Add(new OutlierEntry(i, value, severity, distance));
        }

        return new OutlierDetectionReport(
            TotalCount: values.Count,
            Thresholds: thresholds,
            Outliers: outliers,
            MildCount: mildCount,
            ExtremeCount: extremeCount);
    }

    public double[] FilterInliers(IReadOnlyList<double> values)
    {
        IqrThresholds thresholds = ComputeThresholds(values);
        var inliers = new List<double>(values.Count);
        for (int i = 0; i < values.Count; i++)
        {
            double value = values[i];
            if (value >= thresholds.LowerMildFence && value <= thresholds.UpperMildFence)
            {
                inliers.Add(value);
            }
        }

        return inliers.ToArray();
    }

    public IReadOnlyList<OutlierEntry> GetOutliers(IReadOnlyList<double> values)
    {
        return Analyze(values).Outliers;
    }

    public double[] Winsorize(IReadOnlyList<double> values)
    {
        IqrThresholds thresholds = ComputeThresholds(values);
        double[] result = new double[values.Count];
        for (int i = 0; i < values.Count; i++)
        {
            result[i] = Math.Clamp(values[i], thresholds.LowerMildFence, thresholds.UpperMildFence);
        }

        return result;
    }

    public double[] ComputeModifiedZScores(IReadOnlyList<double> values)
    {
        double[] sorted = CopyAndSort(values);
        double median = ComputeQuantile(sorted, 0.50, Method);
        double[] deviations = new double[sorted.Length];
        for (int i = 0; i < sorted.Length; i++)
        {
            deviations[i] = Math.Abs(sorted[i] - median);
        }

        Array.Sort(deviations);
        double mad = ComputeQuantile(deviations, 0.50, Method);
        double[] scores = new double[values.Count];
        if (mad <= 0.0)
        {
            return scores;
        }

        const double ConsistencyConstant = 0.6744897501960817;
        for (int i = 0; i < values.Count; i++)
        {
            scores[i] = ConsistencyConstant * (values[i] - median) / mad;
        }

        return scores;
    }

    public static double ComputeQuantile(double[] sorted, double p, QuantileMethod method)
    {
        ArgumentNullException.ThrowIfNull(sorted);
        if (sorted.Length == 0)
        {
            throw new ArgumentException("Input array must not be empty.", nameof(sorted));
        }

        if (!double.IsFinite(p) || p < 0.0 || p > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(p), p, "Quantile probability must be in [0, 1].");
        }

        if (sorted.Length == 1)
        {
            return sorted[0];
        }

        double index = p * (sorted.Length - 1);
        int lower = (int)Math.Floor(index);
        int upper = (int)Math.Ceiling(index);
        if (lower == upper)
        {
            return sorted[lower];
        }

        double fraction = index - lower;
        return method switch
        {
            QuantileMethod.Linear => sorted[lower] + fraction * (sorted[upper] - sorted[lower]),
            QuantileMethod.Lower => sorted[lower],
            QuantileMethod.Higher => sorted[upper],
            QuantileMethod.Midpoint => 0.5 * (sorted[lower] + sorted[upper]),
            QuantileMethod.Nearest => fraction < 0.5 ? sorted[lower] : sorted[upper],
            _ => throw new ArgumentOutOfRangeException(nameof(method), method, "Unsupported quantile method.")
        };
    }

    private static double[] CopyAndSort(IReadOnlyList<double> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Count == 0)
        {
            throw new ArgumentException("Input series must not be empty.", nameof(values));
        }

        double[] copy = new double[values.Count];
        for (int i = 0; i < values.Count; i++)
        {
            double value = values[i];
            if (!double.IsFinite(value))
            {
                throw new ArgumentOutOfRangeException(nameof(values), value, $"Value at index {i} must be finite.");
            }

            copy[i] = value;
        }

        Array.Sort(copy);
        return copy;
    }
}
