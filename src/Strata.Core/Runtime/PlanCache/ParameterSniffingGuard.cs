using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Runtime.PlanCache;

public enum SniffingAction
{
    ReusePlan,
    RecompileWithLiteral,
    UseOptimizeForUnknown,
    SplitPlanBucket
}

public enum CardinalityBucket
{
    Zero,
    Point,
    Low,
    Medium,
    High,
    Full
}

public sealed record ParameterProfile(
    string ParameterName,
    double EstimatedSelectivity,
    long EstimatedRowCount,
    bool IsNull,
    bool IsRangeBound = false);

public sealed record SniffingVerdict(
    bool IsSkewed,
    double MaxSkewRatio,
    IReadOnlyList<string> OffendingParameters,
    SniffingAction RecommendedAction,
    string Summary);

public sealed class ParameterBaseline
{
    public ParameterBaseline(ParameterProfile initial)
    {
        ParameterName = initial.ParameterName;
        BaselineSelectivity = initial.EstimatedSelectivity;
        BaselineRowCount = initial.EstimatedRowCount;
        BaselineIsNull = initial.IsNull;
        MinSelectivity = initial.EstimatedSelectivity;
        MaxSelectivity = initial.EstimatedSelectivity;
        SampleCount = 1;
        MeanSelectivity = initial.EstimatedSelectivity;
        M2 = 0.0;
    }

    public string ParameterName { get; }
    public double BaselineSelectivity { get; }
    public long BaselineRowCount { get; }
    public bool BaselineIsNull { get; }
    public double MinSelectivity { get; private set; }
    public double MaxSelectivity { get; private set; }
    public long SampleCount { get; private set; }
    public double MeanSelectivity { get; private set; }
    private double M2 { get; set; }

    public double Variance => SampleCount < 2 ? 0.0 : M2 / (SampleCount - 1);

    public void Observe(double selectivity)
    {
        SampleCount++;
        if (selectivity < MinSelectivity)
        {
            MinSelectivity = selectivity;
        }

        if (selectivity > MaxSelectivity)
        {
            MaxSelectivity = selectivity;
        }

        double delta = selectivity - MeanSelectivity;
        MeanSelectivity += delta / SampleCount;
        double delta2 = selectivity - MeanSelectivity;
        M2 += delta * delta2;
    }
}

public sealed class ParameterSniffingGuard
{
    private const double Epsilon = 1e-6;
    private readonly object _sync = new object();
    private readonly Dictionary<string, Dictionary<string, ParameterBaseline>> _baselines =
        new Dictionary<string, Dictionary<string, ParameterBaseline>>(StringComparer.Ordinal);

    private readonly double _skewRatioThreshold;
    private readonly long _minRowCountDifference;
    private readonly double _nullMismatchPenalty;

    public ParameterSniffingGuard(
        double skewRatioThreshold = 10.0,
        long minRowCountDifference = 1000,
        double nullMismatchPenalty = 12.0)
    {
        if (skewRatioThreshold <= 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(skewRatioThreshold), "Skew ratio threshold must exceed 1.0.");
        }

        if (minRowCountDifference < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minRowCountDifference), "Minimum row difference cannot be negative.");
        }

        if (nullMismatchPenalty <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(nullMismatchPenalty), "Null mismatch penalty must be positive.");
        }

        _skewRatioThreshold = skewRatioThreshold;
        _minRowCountDifference = minRowCountDifference;
        _nullMismatchPenalty = nullMismatchPenalty;
    }

    public void RecordBaseline(string planKey, IReadOnlyList<ParameterProfile> parameters)
    {
        if (string.IsNullOrWhiteSpace(planKey))
        {
            throw new ArgumentException("Plan key must not be null or whitespace.", nameof(planKey));
        }

        if (parameters is null)
        {
            throw new ArgumentNullException(nameof(parameters));
        }

        lock (_sync)
        {
            Dictionary<string, ParameterBaseline> map = new Dictionary<string, ParameterBaseline>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < parameters.Count; i++)
            {
                ParameterProfile p = ValidateProfile(parameters[i]);
                map[p.ParameterName] = new ParameterBaseline(p);
            }

            _baselines[planKey] = map;
        }
    }

    public SniffingVerdict Evaluate(string planKey, IReadOnlyList<ParameterProfile> runtimeParameters)
    {
        if (string.IsNullOrWhiteSpace(planKey))
        {
            throw new ArgumentException("Plan key must not be null or whitespace.", nameof(planKey));
        }

        if (runtimeParameters is null)
        {
            throw new ArgumentNullException(nameof(runtimeParameters));
        }

        lock (_sync)
        {
            if (!_baselines.TryGetValue(planKey, out Dictionary<string, ParameterBaseline>? baselineMap))
            {
                return new SniffingVerdict(false, 1.0, Array.Empty<string>(), SniffingAction.ReusePlan, "No baseline recorded.");
            }

            double maxRatio = 1.0;
            bool highVarianceDetected = false;
            bool hasRangeSkew = false;
            List<string> offending = new List<string>();

            for (int i = 0; i < runtimeParameters.Count; i++)
            {
                ParameterProfile runtime = ValidateProfile(runtimeParameters[i]);
                if (!baselineMap.TryGetValue(runtime.ParameterName, out ParameterBaseline? baseline))
                {
                    continue;
                }

                baseline.Observe(runtime.EstimatedSelectivity);

                double ratio = ComputeSkewRatio(baseline, runtime);
                long rowDiff = Math.Abs(runtime.EstimatedRowCount - baseline.BaselineRowCount);
                bool nullFlipped = runtime.IsNull != baseline.BaselineIsNull;

                if (ratio > maxRatio)
                {
                    maxRatio = ratio;
                }

                if ((ratio >= _skewRatioThreshold && rowDiff >= _minRowCountDifference) || nullFlipped)
                {
                    offending.Add(runtime.ParameterName);
                    if (runtime.IsRangeBound)
                    {
                        hasRangeSkew = true;
                    }

                    if (baseline.SampleCount >= 5 && Math.Sqrt(baseline.Variance) > 0.25)
                    {
                        highVarianceDetected = true;
                    }
                }
            }

            if (offending.Count == 0)
            {
                return new SniffingVerdict(false, maxRatio, offending, SniffingAction.ReusePlan, "Parameters within baseline skew bounds.");
            }

            SniffingAction action = highVarianceDetected
                ? SniffingAction.UseOptimizeForUnknown
                : hasRangeSkew
                    ? SniffingAction.RecompileWithLiteral
                    : SniffingAction.SplitPlanBucket;

            string summary = $"Skew detected on [{string.Join(", ", offending)}] (max ratio {maxRatio:F2}x).";
            return new SniffingVerdict(true, maxRatio, offending, action, summary);
        }
    }

    public static CardinalityBucket ClassifyBucket(ParameterProfile profile)
    {
        if (profile is null)
        {
            throw new ArgumentNullException(nameof(profile));
        }

        if (profile.EstimatedRowCount <= 0 || profile.EstimatedSelectivity <= 0.0)
        {
            return CardinalityBucket.Zero;
        }

        if (profile.EstimatedRowCount <= 1 || profile.EstimatedSelectivity <= 0.001)
        {
            return CardinalityBucket.Point;
        }

        if (profile.EstimatedSelectivity <= 0.02)
        {
            return CardinalityBucket.Low;
        }

        if (profile.EstimatedSelectivity <= 0.15)
        {
            return CardinalityBucket.Medium;
        }

        return profile.EstimatedSelectivity < 0.85
            ? CardinalityBucket.High
            : CardinalityBucket.Full;
    }

    public static string BuildBucketSignature(IReadOnlyList<ParameterProfile> parameters)
    {
        if (parameters is null)
        {
            throw new ArgumentNullException(nameof(parameters));
        }

        return string.Join(
            "|",
            parameters
                .OrderBy(static p => p.ParameterName, StringComparer.OrdinalIgnoreCase)
                .Select(static p => $"{p.ParameterName}:{(p.IsNull ? "Null" : ClassifyBucket(p).ToString())}"));
    }

    public IReadOnlyDictionary<string, ParameterBaseline>? GetBaseline(string planKey)
    {
        lock (_sync)
        {
            return _baselines.TryGetValue(planKey, out Dictionary<string, ParameterBaseline>? map)
                ? new Dictionary<string, ParameterBaseline>(map, StringComparer.OrdinalIgnoreCase)
                : null;
        }
    }

    public bool Reset(string planKey)
    {
        lock (_sync)
        {
            return _baselines.Remove(planKey);
        }
    }

    private double ComputeSkewRatio(ParameterBaseline baseline, ParameterProfile runtime)
    {
        if (runtime.IsNull != baseline.BaselineIsNull)
        {
            return _nullMismatchPenalty;
        }

        double b = Math.Max(baseline.BaselineSelectivity, Epsilon);
        double r = Math.Max(runtime.EstimatedSelectivity, Epsilon);
        return Math.Max(r / b, b / r);
    }

    private static ParameterProfile ValidateProfile(ParameterProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.ParameterName))
        {
            throw new ArgumentException("Parameter name must not be null or whitespace.", nameof(profile));
        }

        if (profile.EstimatedSelectivity < 0.0 || profile.EstimatedSelectivity > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(profile), "Estimated selectivity must be between 0.0 and 1.0.");
        }

        if (profile.EstimatedRowCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(profile), "Estimated row count cannot be negative.");
        }

        return profile;
    }
}
