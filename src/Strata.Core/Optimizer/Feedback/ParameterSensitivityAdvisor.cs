using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Optimizer.Feedback;

public enum SensitivitySeverity
{
    Low,
    Moderate,
    High,
    Critical
}

public enum SensitivityRecommendation
{
    KeepSinglePlan,
    UseOptimizeForUnknown,
    UseRecompile,
    EnablePlanVariantDispatch,
    PinMedianParameterValue
}

public sealed record ParameterExecutionRecord(
    string QueryFingerprint,
    string ParameterName,
    double Selectivity,
    double ExecutionMs,
    double LogicalReads,
    string PlanHash,
    DateTimeOffset TimestampUtc);

public sealed record ParameterBucketStats(
    string Label,
    int ExecutionCount,
    double MinSelectivity,
    double MaxSelectivity,
    double AvgExecutionMs,
    double AvgLogicalReads,
    string DominantPlanHash);

public sealed record SensitivityReport(
    string QueryFingerprint,
    string ParameterName,
    int SampleCount,
    int DistinctPlans,
    double SelectivitySkewRatio,
    double LatencySkewRatio,
    double ReadsSkewRatio,
    double SelectivityVariance,
    SensitivitySeverity Severity,
    SensitivityRecommendation Recommendation,
    IReadOnlyList<ParameterBucketStats> Buckets,
    string Summary);

public sealed class ParameterSensitivityAdvisor
{
    private const double Epsilon = 1e-6;
    private readonly Dictionary<(string Query, string Param), List<ParameterExecutionRecord>> _samples = new();
    private readonly int _maxSamplesPerParam;
    private readonly int _minSamplesForAdvice;

    public ParameterSensitivityAdvisor(int maxSamplesPerParam = 500, int minSamplesForAdvice = 6)
    {
        if (maxSamplesPerParam < 10)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSamplesPerParam), "Max samples must be >= 10.");
        }

        if (minSamplesForAdvice < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(minSamplesForAdvice), "Min samples must be >= 2.");
        }

        _maxSamplesPerParam = maxSamplesPerParam;
        _minSamplesForAdvice = minSamplesForAdvice;
    }

    public void Record(ParameterExecutionRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (string.IsNullOrWhiteSpace(record.QueryFingerprint) || string.IsNullOrWhiteSpace(record.ParameterName))
        {
            throw new ArgumentException("Query fingerprint and parameter name are required.", nameof(record));
        }

        if (record.Selectivity < 0.0 || record.Selectivity > 1.0 || double.IsNaN(record.Selectivity))
        {
            throw new ArgumentOutOfRangeException(nameof(record), "Selectivity must be within [0, 1].");
        }

        if (record.ExecutionMs < 0.0 || record.LogicalReads < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(record), "Execution metrics must be non-negative.");
        }

        var key = (record.QueryFingerprint, record.ParameterName);
        if (!_samples.TryGetValue(key, out var list))
        {
            list = new List<ParameterExecutionRecord>();
            _samples[key] = list;
        }

        list.Add(record);
        if (list.Count > _maxSamplesPerParam)
        {
            list.RemoveAt(0);
        }
    }

    public SensitivityReport Analyze(string queryFingerprint, string parameterName)
    {
        if (!_samples.TryGetValue((queryFingerprint, parameterName), out var list) || list.Count == 0)
        {
            return new SensitivityReport(
                queryFingerprint,
                parameterName,
                SampleCount: 0,
                DistinctPlans: 0,
                SelectivitySkewRatio: 1.0,
                LatencySkewRatio: 1.0,
                ReadsSkewRatio: 1.0,
                SelectivityVariance: 0.0,
                SensitivitySeverity.Low,
                SensitivityRecommendation.KeepSinglePlan,
                Array.Empty<ParameterBucketStats>(),
                "No samples recorded for parameter.");
        }

        var distinctPlans = list.Select(r => r.PlanHash).Distinct(StringComparer.Ordinal).Count();
        var minSel = Math.Max(list.Min(r => r.Selectivity), Epsilon);
        var maxSel = Math.Max(list.Max(r => r.Selectivity), Epsilon);
        var selSkew = maxSel / minSel;

        var minMs = Math.Max(list.Min(r => r.ExecutionMs), Epsilon);
        var maxMs = Math.Max(list.Max(r => r.ExecutionMs), Epsilon);
        var latencySkew = maxMs / minMs;

        var minReads = Math.Max(list.Min(r => r.LogicalReads), 1.0);
        var maxReads = Math.Max(list.Max(r => r.LogicalReads), 1.0);
        var readsSkew = maxReads / minReads;

        var meanSel = list.Average(r => r.Selectivity);
        var variance = list.Sum(r => Math.Pow(r.Selectivity - meanSel, 2)) / list.Count;

        var buckets = BuildBuckets(list);
        if (list.Count < _minSamplesForAdvice)
        {
            return new SensitivityReport(
                queryFingerprint,
                parameterName,
                list.Count,
                distinctPlans,
                selSkew,
                latencySkew,
                readsSkew,
                variance,
                SensitivitySeverity.Low,
                SensitivityRecommendation.KeepSinglePlan,
                buckets,
                $"Insufficient samples ({list.Count}/{_minSamplesForAdvice}) for parameter sensitivity verdict.");
        }

        var populatedBuckets = buckets.Count(b => b.ExecutionCount >= 2);
        var severity = ClassifySeverity(selSkew, latencySkew, readsSkew, distinctPlans);
        var recommendation = SelectRecommendation(severity, populatedBuckets, variance, distinctPlans, list.Count);
        var summary = $"Severity={severity}, SelSkew={selSkew:F1}x, LatencySkew={latencySkew:F1}x, " +
                      $"ReadsSkew={readsSkew:F1}x, Plans={distinctPlans}, Action={recommendation}.";

        return new SensitivityReport(
            queryFingerprint,
            parameterName,
            list.Count,
            distinctPlans,
            selSkew,
            latencySkew,
            readsSkew,
            variance,
            severity,
            recommendation,
            buckets,
            summary);
    }

    public IReadOnlyList<SensitivityReport> AnalyzeAll()
    {
        return _samples.Keys
            .OrderBy(k => k.Query, StringComparer.Ordinal)
            .ThenBy(k => k.Param, StringComparer.Ordinal)
            .Select(k => Analyze(k.Query, k.Param))
            .ToList();
    }

    public bool Clear(string queryFingerprint)
    {
        var keys = _samples.Keys
            .Where(k => string.Equals(k.Query, queryFingerprint, StringComparison.Ordinal))
            .ToList();

        foreach (var key in keys)
        {
            _samples.Remove(key);
        }

        return keys.Count > 0;
    }

    private static List<ParameterBucketStats> BuildBuckets(List<ParameterExecutionRecord> list)
    {
        var groups = list.GroupBy(r => ClassifyBucket(r.Selectivity))
            .OrderBy(g => BucketOrder(g.Key));

        var result = new List<ParameterBucketStats>();
        foreach (var group in groups)
        {
            var items = group.ToList();
            var dominantPlan = items
                .GroupBy(x => x.PlanHash, StringComparer.Ordinal)
                .OrderByDescending(g => g.Count())
                .First().Key;

            result.Add(new ParameterBucketStats(
                group.Key,
                items.Count,
                items.Min(x => x.Selectivity),
                items.Max(x => x.Selectivity),
                items.Average(x => x.ExecutionMs),
                items.Average(x => x.LogicalReads),
                dominantPlan));
        }

        return result;
    }

    private static string ClassifyBucket(double selectivity)
    {
        if (selectivity < 0.005)
        {
            return "UltraSelective";
        }

        if (selectivity < 0.05)
        {
            return "Selective";
        }

        if (selectivity < 0.25)
        {
            return "Moderate";
        }

        return "Broad";
    }

    private static int BucketOrder(string label)
    {
        return label switch
        {
            "UltraSelective" => 0,
            "Selective" => 1,
            "Moderate" => 2,
            _ => 3
        };
    }

    private static SensitivitySeverity ClassifySeverity(
        double selSkew,
        double latencySkew,
        double readsSkew,
        int distinctPlans)
    {
        if ((selSkew >= 100.0 && (latencySkew >= 10.0 || readsSkew >= 25.0)) || latencySkew >= 50.0)
        {
            return SensitivitySeverity.Critical;
        }

        if (selSkew >= 25.0 && (latencySkew >= 5.0 || readsSkew >= 10.0 || distinctPlans > 1))
        {
            return SensitivitySeverity.High;
        }

        if (selSkew >= 5.0 || latencySkew >= 3.0)
        {
            return SensitivitySeverity.Moderate;
        }

        return SensitivitySeverity.Low;
    }

    private static SensitivityRecommendation SelectRecommendation(
        SensitivitySeverity severity,
        int populatedBuckets,
        double variance,
        int distinctPlans,
        int sampleCount)
    {
        return severity switch
        {
            SensitivitySeverity.Critical or SensitivitySeverity.High when populatedBuckets >= 2 =>
                SensitivityRecommendation.EnablePlanVariantDispatch,
            SensitivitySeverity.Critical or SensitivitySeverity.High when sampleCount < 20 || variance > 0.08 =>
                SensitivityRecommendation.UseRecompile,
            SensitivitySeverity.High when distinctPlans == 1 =>
                SensitivityRecommendation.PinMedianParameterValue,
            SensitivitySeverity.Moderate =>
                SensitivityRecommendation.UseOptimizeForUnknown,
            _ => SensitivityRecommendation.KeepSinglePlan
        };
    }
}
