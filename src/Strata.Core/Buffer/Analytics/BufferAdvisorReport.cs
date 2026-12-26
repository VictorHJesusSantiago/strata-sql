using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Strata.Core.Buffer;
using Strata.Core.Storage;

namespace Strata.Core.Buffer.Analytics;

public enum BufferHealthGrade : byte
{
    Optimal = 0,
    Healthy = 1,
    Degraded = 2,
    Strained = 3,
    Critical = 4
}

public enum AdvisorFindingSeverity : byte
{
    Info = 0,
    Warning = 1,
    Critical = 2
}

public sealed record BufferAdvisorOptions(
    double TargetHitRate = 0.90,
    double MinAcceptableHitRate = 0.75,
    double MaxAcceptableMissLatencyP95Micros = 5000.0,
    double HitRateDropThreshold = 0.12,
    int PageSizeBytes = PageManager.PageSize,
    int MaxWarmupCandidates = 16,
    int[]? CandidateCapacities = null)
{
    public void Validate()
    {
        if (double.IsNaN(TargetHitRate) || double.IsInfinity(TargetHitRate) || TargetHitRate <= 0.0 || TargetHitRate > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(TargetHitRate), "Target hit rate must be within (0, 1].");
        }
        if (double.IsNaN(MinAcceptableHitRate) || double.IsInfinity(MinAcceptableHitRate) || MinAcceptableHitRate < 0.0 || MinAcceptableHitRate > TargetHitRate)
        {
            throw new ArgumentOutOfRangeException(nameof(MinAcceptableHitRate), "Min acceptable hit rate must be within [0, TargetHitRate].");
        }
        if (double.IsNaN(MaxAcceptableMissLatencyP95Micros) || double.IsInfinity(MaxAcceptableMissLatencyP95Micros) || MaxAcceptableMissLatencyP95Micros <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxAcceptableMissLatencyP95Micros), "P95 latency threshold must be > 0.");
        }
        if (double.IsNaN(HitRateDropThreshold) || double.IsInfinity(HitRateDropThreshold) || HitRateDropThreshold <= 0.0 || HitRateDropThreshold > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(HitRateDropThreshold), "Hit-rate drop threshold must be within (0, 1].");
        }
        if (PageSizeBytes < 512)
        {
            throw new ArgumentOutOfRangeException(nameof(PageSizeBytes), "Page size must be >= 512 bytes.");
        }
        if (MaxWarmupCandidates < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxWarmupCandidates), "Max warmup candidates cannot be negative.");
        }
    }
}

public sealed record BufferAdvisorFinding(
    AdvisorFindingSeverity Severity,
    string Category,
    string Title,
    string Detail,
    string Recommendation);

public sealed record BufferAdvisorComparison(
    long BaselineTick,
    long CurrentTick,
    double HitRateDelta,
    int WorkingSetDeltaPages,
    double HealthScoreDelta,
    double ThrashingScoreDelta,
    bool IsImproving);

/// <summary>
/// Synthesizes buffer pool sizing advice, thermal composition, latency percentiles,
/// and thrashing diagnostics into an actionable RDBMS advisor report.
/// </summary>
public sealed class BufferAdvisorReport
{
    private BufferAdvisorReport(
        long generatedAtTick,
        int poolCapacityPages,
        int pageSizeBytes,
        double overallHitRate,
        double recentHitRate,
        double latencyP50MissMicros,
        double latencyP95MissMicros,
        double latencyP99MissMicros,
        WorkingSetEstimate workingSet,
        int recommendedPoolCapacityPages,
        double predictedHitRateAtCurrentCapacity,
        double predictedHitRateAtRecommendedCapacity,
        TemperatureTierSummary tierSummary,
        ThrashingAssessment thrashing,
        HitRateDropAlert hitRateDropAlert,
        IReadOnlyList<MissRatioCurvePoint> missRatioCurve,
        IReadOnlyList<BufferAdvisorFinding> findings,
        IReadOnlyList<PageTemperatureInfo> warmupCandidates,
        double healthScore,
        BufferHealthGrade healthGrade,
        BufferPoolMetricsSnapshot? telemetrySnapshot)
    {
        GeneratedAtTick = generatedAtTick;
        PoolCapacityPages = poolCapacityPages;
        PageSizeBytes = pageSizeBytes;
        OverallHitRate = overallHitRate;
        RecentHitRate = recentHitRate;
        LatencyP50MissMicros = latencyP50MissMicros;
        LatencyP95MissMicros = latencyP95MissMicros;
        LatencyP99MissMicros = latencyP99MissMicros;
        WorkingSet = workingSet;
        RecommendedPoolCapacityPages = recommendedPoolCapacityPages;
        PredictedHitRateAtCurrentCapacity = predictedHitRateAtCurrentCapacity;
        PredictedHitRateAtRecommendedCapacity = predictedHitRateAtRecommendedCapacity;
        TierSummary = tierSummary;
        Thrashing = thrashing;
        HitRateDropAlert = hitRateDropAlert;
        MissRatioCurve = missRatioCurve;
        Findings = findings;
        WarmupCandidates = warmupCandidates;
        HealthScore = healthScore;
        HealthGrade = healthGrade;
        TelemetrySnapshot = telemetrySnapshot;
    }

    public long GeneratedAtTick { get; }
    public int PoolCapacityPages { get; }
    public int PageSizeBytes { get; }
    public double OverallHitRate { get; }
    public double RecentHitRate { get; }
    public double LatencyP50MissMicros { get; }
    public double LatencyP95MissMicros { get; }
    public double LatencyP99MissMicros { get; }
    public WorkingSetEstimate WorkingSet { get; }
    public int RecommendedPoolCapacityPages { get; }
    public double PredictedHitRateAtCurrentCapacity { get; }
    public double PredictedHitRateAtRecommendedCapacity { get; }
    public int CapacityDeltaPages => RecommendedPoolCapacityPages - PoolCapacityPages;
    public long MemoryDeltaBytes => (long)CapacityDeltaPages * PageSizeBytes;
    public TemperatureTierSummary TierSummary { get; }
    public ThrashingAssessment Thrashing { get; }
    public HitRateDropAlert HitRateDropAlert { get; }
    public IReadOnlyList<MissRatioCurvePoint> MissRatioCurve { get; }
    public IReadOnlyList<BufferAdvisorFinding> Findings { get; }
    public IReadOnlyList<PageTemperatureInfo> WarmupCandidates { get; }
    public double HealthScore { get; }
    public BufferHealthGrade HealthGrade { get; }
    public BufferPoolMetricsSnapshot? TelemetrySnapshot { get; }

    public static BufferAdvisorReport Generate(
        int poolCapacityPages,
        long currentTick,
        BufferHitRateHistogram histogram,
        WorkingSetEstimator workingSet,
        PageTemperatureClassifier classifier,
        CacheThrashingDetector thrashingDetector,
        BufferAdvisorOptions? options = null,
        BufferPoolMetricsSnapshot? telemetrySnapshot = null)
    {
        if (poolCapacityPages < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(poolCapacityPages), "Pool capacity must be >= 2 pages.");
        }
        if (currentTick < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTick), "Current tick cannot be negative.");
        }
        ArgumentNullException.ThrowIfNull(histogram);
        ArgumentNullException.ThrowIfNull(workingSet);
        ArgumentNullException.ThrowIfNull(classifier);
        ArgumentNullException.ThrowIfNull(thrashingDetector);

        BufferAdvisorOptions resolvedOptions = options ?? new BufferAdvisorOptions();
        resolvedOptions.Validate();

        WorkingSetEstimate wsEstimate = workingSet.EstimateWorkingSet(resolvedOptions.TargetHitRate);
        int recommendedCapacity = wsEstimate.TotalObservations == 0
            ? poolCapacityPages
            : Math.Max(2, wsEstimate.RecommendedPoolPages);

        IReadOnlyList<int> capacities = BuildCandidateCapacities(poolCapacityPages, recommendedCapacity, wsEstimate, resolvedOptions.CandidateCapacities);
        IReadOnlyList<MissRatioCurvePoint> curve = workingSet.BuildMissRatioCurve(capacities);

        double overallHitRate = histogram.TotalAccesses > 0
            ? histogram.GetOverallHitRate()
            : (telemetrySnapshot is not null && (telemetrySnapshot.Hits + telemetrySnapshot.Misses) > 0
                ? telemetrySnapshot.HitRatioPercent / 100.0
                : 0.0);
        double recentHitRate = histogram.BucketCount > 0 ? histogram.GetRecentHitRate(2) : overallHitRate;

        double p50 = histogram.GetLatencyPercentileMicros(50.0, forMisses: true);
        double p95 = histogram.GetLatencyPercentileMicros(95.0, forMisses: true);
        double p99 = histogram.GetLatencyPercentileMicros(99.0, forMisses: true);

        double predictedCurrent = workingSet.PredictHitRateForCapacity(poolCapacityPages);
        double predictedRecommended = workingSet.PredictHitRateForCapacity(recommendedCapacity);

        TemperatureTierSummary tierSummary = classifier.GetTierSummary(currentTick);
        ThrashingAssessment thrashing = thrashingDetector.Evaluate(currentTick);
        HitRateDropAlert dropAlert = histogram.DetectHitRateDrop(resolvedOptions.HitRateDropThreshold);
        IReadOnlyList<PageTemperatureInfo> warmup = classifier.GetHottestPages(currentTick, resolvedOptions.MaxWarmupCandidates);

        List<BufferAdvisorFinding> findings = EvaluateFindings(
            poolCapacityPages,
            recommendedCapacity,
            overallHitRate,
            p95,
            wsEstimate,
            predictedCurrent,
            predictedRecommended,
            tierSummary,
            thrashing,
            dropAlert,
            resolvedOptions,
            telemetrySnapshot);

        double healthScore = ComputeHealthScore(
            overallHitRate,
            p95,
            thrashing,
            dropAlert,
            resolvedOptions,
            histogram.TotalAccesses > 0 || (telemetrySnapshot is not null && (telemetrySnapshot.Hits + telemetrySnapshot.Misses) > 0));
        BufferHealthGrade grade = MapHealthGrade(healthScore);

        return new BufferAdvisorReport(
            currentTick,
            poolCapacityPages,
            resolvedOptions.PageSizeBytes,
            overallHitRate,
            recentHitRate,
            p50,
            p95,
            p99,
            wsEstimate,
            recommendedCapacity,
            predictedCurrent,
            predictedRecommended,
            tierSummary,
            thrashing,
            dropAlert,
            curve,
            findings,
            warmup,
            healthScore,
            grade,
            telemetrySnapshot);
    }

    public BufferAdvisorComparison CompareWith(BufferAdvisorReport baseline)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        double hitDelta = OverallHitRate - baseline.OverallHitRate;
        int wsDelta = WorkingSet.CurrentWindowDistinctPages - baseline.WorkingSet.CurrentWindowDistinctPages;
        double scoreDelta = HealthScore - baseline.HealthScore;
        double thrashingDelta = Thrashing.ThrashingScore - baseline.Thrashing.ThrashingScore;
        bool improving = scoreDelta > 0.25 || (Math.Abs(scoreDelta) <= 0.25 && hitDelta >= 0.0 && thrashingDelta <= 0.0);

        return new BufferAdvisorComparison(
            baseline.GeneratedAtTick,
            GeneratedAtTick,
            hitDelta,
            wsDelta,
            scoreDelta,
            thrashingDelta,
            improving);
    }

    public string FormatCompactSummary()
    {
        return string.Create(
            CultureInfo.InvariantCulture,
            $"Tick={GeneratedAtTick} Grade={HealthGrade} ({HealthScore:F1}/100) HitRate={OverallHitRate:P1} Pool={PoolCapacityPages}->{RecommendedPoolCapacityPages}pp WSS={WorkingSet.CurrentWindowDistinctPages}pp Thrashing={Thrashing.Severity}/{Thrashing.PrimaryPattern}");
    }

    public string FormatTextReport()
    {
        StringBuilder sb = new();
        sb.AppendLine("=== Strata Buffer Pool Advisor Report ===");
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Tick: {GeneratedAtTick} | Health: {HealthGrade} ({HealthScore:F1}/100)"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Pool Sizing: Current={PoolCapacityPages} pages ({(long)PoolCapacityPages * PageSizeBytes} B), Recommended={RecommendedPoolCapacityPages} pages ({(long)RecommendedPoolCapacityPages * PageSizeBytes} B), Delta={CapacityDeltaPages:+#;-#;0} pages"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Hit Rate: Overall={OverallHitRate:P2}, Recent={RecentHitRate:P2}, PredictedCurrent={PredictedHitRateAtCurrentCapacity:P2}, PredictedRec={PredictedHitRateAtRecommendedCapacity:P2}"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Miss Latency (us): P50={LatencyP50MissMicros:F1}, P95={LatencyP95MissMicros:F1}, P99={LatencyP99MissMicros:F1}"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Working Set: Window={WorkingSet.CurrentWindowDistinctPages} pages, EWMA={WorkingSet.EwmaDistinctPages:F1}, Peak={WorkingSet.PeakWindowDistinctPages} pages"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Thermal Tiers: Hot={TierSummary.HotCount}, Warm={TierSummary.WarmCount}, Cool={TierSummary.CoolCount}, Cold={TierSummary.ColdCount}, ScanOnce={TierSummary.SequentialOnceCount}"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Thrashing: {Thrashing.DiagnosticSummary}"));

        if (Findings.Count > 0)
        {
            sb.AppendLine("Findings:");
            foreach (BufferAdvisorFinding finding in Findings)
            {
                sb.AppendLine($"  [{finding.Severity}] ({finding.Category}) {finding.Title}: {finding.Detail} -> {finding.Recommendation}");
            }
        }
        return sb.ToString().TrimEnd();
    }

    private static IReadOnlyList<int> BuildCandidateCapacities(
        int currentPoolPages,
        int recommendedPages,
        WorkingSetEstimate estimate,
        int[]? customCandidates)
    {
        if (customCandidates is not null && customCandidates.Length > 0)
        {
            return customCandidates;
        }

        HashSet<int> candidates =
        [
            Math.Max(2, currentPoolPages / 2),
            currentPoolPages,
            Math.Max(2, currentPoolPages * 2),
            Math.Max(2, recommendedPages)
        ];
        if (estimate.PeakWindowDistinctPages >= 2)
        {
            candidates.Add(estimate.PeakWindowDistinctPages);
        }
        if (estimate.KneeCapacityPages is int knee && knee >= 2)
        {
            candidates.Add(knee);
        }
        return candidates.OrderBy(c => c).ToArray();
    }

    private static List<BufferAdvisorFinding> EvaluateFindings(
        int currentPoolPages,
        int recommendedPages,
        double overallHitRate,
        double p95LatencyMicros,
        WorkingSetEstimate wsEstimate,
        double predictedCurrent,
        double predictedRecommended,
        TemperatureTierSummary tierSummary,
        ThrashingAssessment thrashing,
        HitRateDropAlert dropAlert,
        BufferAdvisorOptions options,
        BufferPoolMetricsSnapshot? telemetry)
    {
        List<BufferAdvisorFinding> findings = new();

        if (wsEstimate.TotalObservations > 0 && recommendedPages > currentPoolPages)
        {
            AdvisorFindingSeverity sev = overallHitRate < options.MinAcceptableHitRate
                ? AdvisorFindingSeverity.Critical
                : AdvisorFindingSeverity.Warning;
            findings.Add(new BufferAdvisorFinding(
                sev,
                "Sizing",
                "Buffer pool undersized for target hit rate",
                string.Create(CultureInfo.InvariantCulture, $"Current {currentPoolPages} pages predicts {predictedCurrent:P1} hit rate; target {options.TargetHitRate:P1} needs {recommendedPages} pages ({predictedRecommended:P1})."),
                $"Increase buffer pool capacity by {recommendedPages - currentPoolPages} pages."));
        }
        else if (wsEstimate.TotalObservations > 0 && wsEstimate.PeakWindowDistinctPages > 0 && currentPoolPages > wsEstimate.PeakWindowDistinctPages * 2 && overallHitRate >= options.TargetHitRate)
        {
            findings.Add(new BufferAdvisorFinding(
                AdvisorFindingSeverity.Info,
                "Sizing",
                "Buffer pool headroom exceeds observed peak working set",
                string.Create(CultureInfo.InvariantCulture, $"Pool has {currentPoolPages} pages while peak working set is {wsEstimate.PeakWindowDistinctPages} pages."),
                $"Consider reclaiming up to {currentPoolPages - recommendedPages} pages if memory is constrained."));
        }

        if (dropAlert.DropDetected)
        {
            findings.Add(new BufferAdvisorFinding(
                AdvisorFindingSeverity.Warning,
                "HitRate",
                "Recent hit-rate regression detected",
                string.Create(CultureInfo.InvariantCulture, $"Hit rate dropped from {dropAlert.BaselineHitRate:P1} to {dropAlert.RecentHitRate:P1} (-{dropAlert.DropMagnitude:P1})."),
                "Inspect recent query plan changes, table scans, or competing tenants."));
        }

        if (thrashing.Severity != ThrashingSeverity.None)
        {
            AdvisorFindingSeverity sev = thrashing.Severity >= ThrashingSeverity.Severe
                ? AdvisorFindingSeverity.Critical
                : AdvisorFindingSeverity.Warning;
            string rec = thrashing.PrimaryPattern switch
            {
                ThrashingPattern.SequentialScanPollution => "Route large sequential scans through a bounded scan ring buffer to protect hot index pages.",
                ThrashingPattern.PinContention => "Shorten transaction/latch pin scopes or raise pool capacity above pinned working set.",
                ThrashingPattern.CyclicOscillation => "Increase buffer pool size past the working-set knee or adopt scan-resistant Clock/2Q eviction.",
                _ => "Increase buffer pool capacity to stop premature evictions."
            };
            findings.Add(new BufferAdvisorFinding(sev, "Thrashing", $"Cache thrashing ({thrashing.PrimaryPattern})", thrashing.DiagnosticSummary, rec));
        }

        if (p95LatencyMicros > options.MaxAcceptableMissLatencyP95Micros)
        {
            findings.Add(new BufferAdvisorFinding(
                AdvisorFindingSeverity.Warning,
                "Latency",
                "High P95 cache miss latency",
                string.Create(CultureInfo.InvariantCulture, $"P95 miss read latency reached {p95LatencyMicros:F1} us (threshold {options.MaxAcceptableMissLatencyP95Micros:F1} us)."),
                "Enable read-ahead prefetching or move hot tables to lower-latency storage."));
        }

        if (tierSummary.TotalTrackedPages >= 10 && tierSummary.ColdAndScanShareRatio > 0.65)
        {
            findings.Add(new BufferAdvisorFinding(
                AdvisorFindingSeverity.Info,
                "Thermal",
                "High cold and single-use scan page share",
                string.Create(CultureInfo.InvariantCulture, $"{tierSummary.ColdAndScanShareRatio:P1} of tracked pages are Cold or SequentialOnce."),
                "Prioritize SequentialOnce pages for immediate eviction and warm hot pages on startup."));
        }

        if (telemetry is not null && telemetry.Evictions > 0 && (double)telemetry.DirtyFlushes / telemetry.Evictions > 0.50)
        {
            findings.Add(new BufferAdvisorFinding(
                AdvisorFindingSeverity.Warning,
                "FlushWatermark",
                "High dirty-flush ratio during evictions",
                string.Create(CultureInfo.InvariantCulture, $"{telemetry.DirtyFlushes} dirty flushes across {telemetry.Evictions} evictions."),
                "Lower background dirty flush watermarks so foreground evictions find clean victim frames."));
        }

        return findings;
    }

    private static double ComputeHealthScore(
        double overallHitRate,
        double p95LatencyMicros,
        ThrashingAssessment thrashing,
        HitRateDropAlert dropAlert,
        BufferAdvisorOptions options,
        bool hasHitRateSamples)
    {
        double score = 100.0;
        if (hasHitRateSamples && overallHitRate < options.TargetHitRate)
        {
            double gapRatio = (options.TargetHitRate - overallHitRate) / options.TargetHitRate;
            score -= Math.Min(35.0, gapRatio * 55.0);
        }

        score -= Math.Min(35.0, thrashing.ThrashingScore * 35.0);

        if (p95LatencyMicros > options.MaxAcceptableMissLatencyP95Micros)
        {
            double overflow = (p95LatencyMicros - options.MaxAcceptableMissLatencyP95Micros) / options.MaxAcceptableMissLatencyP95Micros;
            score -= Math.Min(15.0, overflow * 10.0);
        }

        if (dropAlert.DropDetected)
        {
            score -= Math.Min(15.0, dropAlert.DropMagnitude * 40.0);
        }

        return Math.Clamp(score, 0.0, 100.0);
    }

    private static BufferHealthGrade MapHealthGrade(double score)
    {
        if (score >= 90.0)
        {
            return BufferHealthGrade.Optimal;
        }
        if (score >= 75.0)
        {
            return BufferHealthGrade.Healthy;
        }
        if (score >= 55.0)
        {
            return BufferHealthGrade.Degraded;
        }
        if (score >= 35.0)
        {
            return BufferHealthGrade.Strained;
        }
        return BufferHealthGrade.Critical;
    }
}
