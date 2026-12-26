using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Buffer;
using Strata.Core.Buffer.Analytics;
using Strata.Core.Storage;
using Xunit;

namespace Strata.Core.Tests.Buffer.Analytics;

public sealed class BufferAnalyticsTests
{
    [Fact]
    public void BufferHitRateHistogram_ShouldTrackEpochsDecilesPercentilesAndDrops()
    {
        BufferHitRateHistogram histogram = new(bucketSpanTicks: 1000, maxBuckets: 16);
        Assert.Equal(0L, histogram.TotalAccesses);
        Assert.Equal(0.0, histogram.OverallHitRate);
        Assert.Equal(0.0, histogram.GetLatencyPercentileMicros(95.0, forMisses: true));
        Assert.False(histogram.DetectHitRateDrop().DropDetected);

        List<BufferAccessSample> samples = new();
        for (int epoch = 0; epoch < 4; epoch++)
        {
            long baseTick = epoch * 1000L + 10;
            for (int i = 0; i < 9; i++)
            {
                samples.Add(new BufferAccessSample(true, 4, baseTick + i));
            }
            samples.Add(new BufferAccessSample(false, 950, baseTick + 9));
        }
        histogram.RecordBatch(samples);

        Assert.Equal(4, histogram.BucketCount);
        Assert.Equal(40L, histogram.TotalAccesses);
        Assert.Equal(0.9, histogram.GetOverallHitRate(), 6);
        Assert.False(histogram.DetectHitRateDrop(0.15, baselineBuckets: 2, recentBuckets: 2).DropDetected);

        for (int epoch = 4; epoch < 6; epoch++)
        {
            long baseTick = epoch * 1000L + 10;
            for (int i = 0; i < 2; i++)
            {
                histogram.RecordAccess(true, 5, baseTick + i, isDirty: false, isSequential: false);
            }
            for (int i = 2; i < 10; i++)
            {
                histogram.RecordAccess(false, 2200, baseTick + i, isDirty: true, isSequential: true);
            }
        }

        Assert.Equal(6, histogram.BucketCount);
        Assert.Equal(0.2, histogram.GetRecentHitRate(2), 6);
        Assert.Equal(16L, histogram.TotalDirtyAccesses);
        Assert.Equal(16L, histogram.TotalSequentialAccesses);

        HitRateDropAlert alert = histogram.DetectHitRateDrop(0.20, baselineBuckets: 4, recentBuckets: 2);
        Assert.True(alert.DropDetected);
        Assert.Equal(0.9, alert.BaselineHitRate, 6);
        Assert.Equal(0.2, alert.RecentHitRate, 6);
        Assert.Equal(0.7, alert.DropMagnitude, 6);

        IReadOnlyList<HitRateDecileBin> deciles = histogram.GetHitRateDecileDistribution();
        Assert.Equal(10, deciles.Count);
        Assert.Equal(2L, deciles[2].BucketCount);
        Assert.Equal(4L, deciles[9].BucketCount);
        Assert.True(deciles[9].IsUpperInclusive);

        double hitP50 = histogram.GetLatencyPercentileMicros(50.0, forMisses: false);
        double missP50 = histogram.GetLatencyPercentileMicros(50.0, forMisses: true);
        double missP95 = histogram.GetLatencyPercentileMicros(95.0, forMisses: true);
        Assert.True(missP50 > hitP50);
        Assert.True(missP95 >= missP50);
        Assert.True(histogram.MissToHitLatencyRatio > 10.0);

        BufferHitRateHistogram other = new(bucketSpanTicks: 1000, maxBuckets: 8);
        other.RecordAccess(true, 3, 6100);
        histogram.MergeFrom(other);
        Assert.Equal(61L, histogram.TotalAccesses);
        Assert.Equal(7, histogram.BucketCount);

        BufferHitRateHistogram incompatible = new(bucketSpanTicks: 500, maxBuckets: 8);
        Assert.Throws<ArgumentException>(() => histogram.MergeFrom(incompatible));

        histogram.Reset();
        Assert.Equal(0L, histogram.TotalAccesses);
        Assert.Equal(0, histogram.BucketCount);

        Assert.Throws<ArgumentOutOfRangeException>(() => new BufferHitRateHistogram(0, 8));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BufferHitRateHistogram(100, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => histogram.RecordAccess(true, -1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => histogram.RecordAccess(true, 1, -5));
        Assert.Throws<ArgumentOutOfRangeException>(() => histogram.GetLatencyPercentileMicros(101.0));
        Assert.Throws<ArgumentOutOfRangeException>(() => histogram.GetLatencyPercentileMicros(double.NaN));
        Assert.Throws<ArgumentNullException>(() => histogram.RecordBatch(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => histogram.GetRecentHitRate(0));
    }

    [Fact]
    public void WorkingSetEstimator_ShouldComputeMattsonMrcDenningWindowAndKnee()
    {
        WorkingSetEstimator exactEstimator = new(windowSize: 4, maxTrackedStackDepth: 32, ewmaAlpha: 0.5);
        int[] cyclicSeq = [1, 2, 3, 1, 2, 3, 1, 2, 3];
        List<int> distances = cyclicSeq.Select(p => exactEstimator.ObserveAccess(new PageId(p))).ToList();

        Assert.Equal(-1, distances[0]);
        Assert.Equal(-1, distances[1]);
        Assert.Equal(-1, distances[2]);
        Assert.All(distances.Skip(3), d => Assert.Equal(2, d));
        Assert.Equal(0.0, exactEstimator.PredictHitRateForCapacity(1), 6);
        Assert.Equal(0.0, exactEstimator.PredictHitRateForCapacity(2), 6);
        Assert.Equal(6.0 / 9.0, exactEstimator.PredictHitRateForCapacity(3), 6);

        Assert.Equal(0, exactEstimator.ObserveAccess(new PageId(3)));
        Assert.True(exactEstimator.PredictHitRateForCapacity(1) > 0.0);

        WorkingSetEstimator windowTester = new(windowSize: 4, maxTrackedStackDepth: 64);
        windowTester.ObserveBatch([new PageId(1), new PageId(2), new PageId(3), new PageId(4)]);
        Assert.Equal(4, windowTester.CurrentWindowDistinctPages);
        Assert.Equal(4, windowTester.PeakWindowDistinctPages);

        windowTester.ObserveBatch([new PageId(5), new PageId(5), new PageId(5), new PageId(5)]);
        Assert.Equal(1, windowTester.CurrentWindowDistinctPages);
        Assert.Equal(4, windowTester.PeakWindowDistinctPages);

        WorkingSetEstimator workload = new(windowSize: 32, maxTrackedStackDepth: 128);
        for (int round = 0; round < 30; round++)
        {
            for (int hot = 1; hot <= 4; hot++)
            {
                workload.ObserveAccess(new PageId(hot));
            }
            if (round % 5 == 0)
            {
                workload.ObserveAccess(new PageId(100 + round));
            }
        }

        IReadOnlyList<MissRatioCurvePoint> mrc = workload.BuildMissRatioCurve([2, 4, 8, 16]);
        Assert.Equal(4, mrc.Count);
        for (int i = 1; i < mrc.Count; i++)
        {
            Assert.True(mrc[i].PredictedHitRate >= mrc[i - 1].PredictedHitRate);
            Assert.Equal((long)mrc[i].CapacityPages * workload.PageSizeBytes, mrc[i].CapacityBytes);
        }

        int recommended = workload.RecommendPoolCapacity(0.85, out bool achievable);
        Assert.True(achievable);
        Assert.InRange(recommended, 4, 8);

        int capped = workload.RecommendPoolCapacity(1.0, out bool impossible);
        Assert.False(impossible);
        Assert.Equal(workload.MaxTrackedStackDepth, capped);

        WorkingSetEstimate estimate = workload.EstimateWorkingSet(0.85);
        Assert.NotNull(estimate.KneeCapacityPages);
        Assert.True(estimate.TargetAchievableWithinTrackedDepth);

        workload.Reset();
        Assert.Equal(0L, workload.TotalObservations);
        Assert.Equal(0, workload.RecommendPoolCapacity(0.90, out bool emptyAchievable));
        Assert.False(emptyAchievable);

        Assert.Throws<ArgumentOutOfRangeException>(() => workload.ObserveAccess(PageId.Invalid));
        Assert.Throws<ArgumentOutOfRangeException>(() => new WorkingSetEstimator(windowSize: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new WorkingSetEstimator(maxTrackedStackDepth: 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new WorkingSetEstimator(ewmaAlpha: 0.0));
        Assert.Throws<ArgumentOutOfRangeException>(() => workload.PredictHitRateForCapacity(0));
        Assert.Throws<ArgumentException>(() => workload.BuildMissRatioCurve(Array.Empty<int>()));
        Assert.Throws<ArgumentOutOfRangeException>(() => workload.RecommendPoolCapacity(1.1, out _));
    }

    [Fact]
    public void PageTemperatureClassifier_ShouldScoreDecayGuardScansAndRankCandidates()
    {
        PageTemperatureClassifier classifier = new(
            halfLifeTicks: 500.0,
            readWeight: 1.0,
            writeWeight: 1.5,
            coolThreshold: 1.25,
            warmThreshold: 3.5,
            hotThreshold: 8.0,
            pinHeatBonus: 2.0,
            maxTrackedPages: 64);

        PageId hotPage = new(1);
        PageId warmPage = new(2);
        PageId coldPage = new(3);
        PageId scanPage = new(4);
        PageId pinnedPage = new(5);

        for (int i = 0; i < 8; i++)
        {
            classifier.RecordPageAccess(hotPage, tick: i * 10L, isWrite: true);
        }
        for (int i = 0; i < 4; i++)
        {
            classifier.RecordPageAccess(warmPage, tick: 20 + i * 10L, isWrite: false);
        }
        classifier.RecordPageAccess(coldPage, tick: 30L, isWrite: false, isSequentialScan: false);
        classifier.RecordPageAccess(scanPage, tick: 40L, isWrite: false, isSequentialScan: true);
        classifier.RecordPageAccess(pinnedPage, tick: 50L, isWrite: false, isPinned: true);

        Assert.Equal(PageTemperatureTier.Hot, classifier.ClassifyPage(hotPage, 80L).Tier);
        Assert.Equal(PageTemperatureTier.Warm, classifier.ClassifyPage(warmPage, 80L).Tier);
        Assert.Equal(PageTemperatureTier.Cold, classifier.ClassifyPage(coldPage, 80L).Tier);
        Assert.Equal(PageTemperatureTier.SequentialOnce, classifier.ClassifyPage(scanPage, 80L).Tier);

        IReadOnlyList<PageTemperatureInfo> evictionOrder = classifier.GetEvictionCandidates(80L, 10);
        Assert.Equal(4, evictionOrder.Count);
        Assert.Equal(scanPage, evictionOrder[0].PageId);
        Assert.DoesNotContain(evictionOrder, p => p.PageId == pinnedPage);

        PageTemperatureInfo promotedScan = classifier.RecordPageAccess(scanPage, tick: 85L, isWrite: false, isSequentialScan: true);
        Assert.NotEqual(PageTemperatureTier.SequentialOnce, promotedScan.Tier);

        TemperatureTierSummary summary = classifier.GetTierSummary(85L);
        Assert.Equal(5, summary.TotalTrackedPages);
        Assert.Equal(1, summary.HotCount);

        IReadOnlyList<PageTemperatureInfo> hottest = classifier.GetHottestPages(85L, 2);
        Assert.Equal(hotPage, hottest[0].PageId);

        PageTemperatureInfo decayedHot = classifier.ClassifyPage(hotPage, currentTick: 5080L);
        Assert.Equal(PageTemperatureTier.Cold, decayedHot.Tier);
        int pruned = classifier.PruneBelowHeat(5080L, minHeatThreshold: 0.5);
        Assert.Equal(4, pruned);
        Assert.Equal(1, classifier.TrackedPageCount);
        Assert.True(classifier.TryClassifyPage(pinnedPage, 5080L, out _));
        Assert.False(classifier.TryClassifyPage(hotPage, 5080L, out _));
        Assert.True(classifier.TrySetPinned(pinnedPage, false));
        Assert.True(classifier.RemovePage(pinnedPage));

        Assert.Throws<KeyNotFoundException>(() => classifier.ClassifyPage(hotPage, 5080L));
        Assert.Throws<ArgumentOutOfRangeException>(() => classifier.RecordPageAccess(PageId.Invalid, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => classifier.ClassifyPage(pinnedPage, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => classifier.PruneBelowHeat(0, -0.1));
        Assert.Throws<ArgumentException>(() => new PageTemperatureClassifier(coolThreshold: 5.0, warmThreshold: 3.0, hotThreshold: 8.0));
    }

    [Fact]
    public void CacheThrashingDetector_ShouldDetectOscillationScanPollutionAndPinContention()
    {
        CacheThrashingDetector healthy = new(poolCapacityPages: 16, windowSizeFetches: 32);
        for (int i = 0; i < 32; i++)
        {
            Assert.False(healthy.RecordFetch(new PageId((i % 8) + 1), isHit: i >= 8, tick: i * 10L));
        }
        ThrashingAssessment healthyEval = healthy.Evaluate(320L);
        Assert.Equal(ThrashingSeverity.None, healthyEval.Severity);
        Assert.Equal(ThrashingPattern.Healthy, healthyEval.PrimaryPattern);

        CacheThrashingDetector oscillating = new(
            poolCapacityPages: 8,
            windowSizeFetches: 32,
            maxGhostEntries: 64,
            prematureWindowTicks: 200);
        long tick = 0;
        for (int cycle = 0; cycle < 4; cycle++)
        {
            for (int p = 1; p <= 8; p++)
            {
                tick += 5;
                oscillating.RecordEviction(new PageId(p), tick, wasDirty: p % 2 == 0);
            }
            for (int p = 1; p <= 8; p++)
            {
                tick += 5;
                bool premature = oscillating.RecordFetch(new PageId(p), isHit: false, tick: tick);
                Assert.True(premature);
            }
        }

        ThrashingAssessment oscEval = oscillating.Evaluate(tick + 1);
        Assert.True(oscEval.Severity >= ThrashingSeverity.Moderate);
        Assert.Equal(ThrashingPattern.CyclicOscillation, oscEval.PrimaryPattern);
        Assert.True(oscEval.GhostHitRate > 0.8);
        IReadOnlyList<PrematureEvictionRecord> culprits = oscillating.GetPrematurelyEvictedPages(5);
        Assert.NotEmpty(culprits);
        Assert.All(culprits, c => Assert.True(c.ReFaultCount >= 4));

        CacheThrashingDetector scanner = new(poolCapacityPages: 8, windowSizeFetches: 32);
        for (int i = 1; i <= 24; i++)
        {
            scanner.RecordEviction(new PageId(i), i * 10L, wasDirty: false);
            scanner.RecordFetch(new PageId(1000 + i), isHit: false, tick: i * 10L + 5, isSequentialScan: true);
        }
        ThrashingAssessment scanEval = scanner.Evaluate(300L);
        Assert.NotEqual(ThrashingSeverity.None, scanEval.Severity);
        Assert.Equal(ThrashingPattern.SequentialScanPollution, scanEval.PrimaryPattern);

        scanner.Reset();
        scanner.UpdatePinnedFrameCount(8);
        ThrashingAssessment pinEval = scanner.Evaluate(310L);
        Assert.Equal(ThrashingPattern.PinContention, pinEval.PrimaryPattern);
        Assert.True(pinEval.Severity >= ThrashingSeverity.Severe);

        Assert.Throws<ArgumentOutOfRangeException>(() => new CacheThrashingDetector(1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CacheThrashingDetector(8, windowSizeFetches: 4));
        Assert.Throws<ArgumentOutOfRangeException>(() => scanner.UpdatePinnedFrameCount(9));
        Assert.Throws<ArgumentOutOfRangeException>(() => scanner.UpdatePinnedFrameCount(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => scanner.RecordFetch(PageId.Invalid, true, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => scanner.RecordEviction(PageId.Invalid, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => scanner.Evaluate(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => scanner.GetPrematurelyEvictedPages(-1));
    }

    [Fact]
    public void BufferAdvisorReport_ShouldSynthesizeFindingsComparisonAndFormatting()
    {
        BufferHitRateHistogram strainedHist = new(bucketSpanTicks: 100, maxBuckets: 16);
        WorkingSetEstimator strainedWs = new(windowSize: 64, maxTrackedStackDepth: 256);
        PageTemperatureClassifier strainedCls = new();
        CacheThrashingDetector strainedThrash = new(poolCapacityPages: 8, windowSizeFetches: 64, prematureWindowTicks: 500);

        long tick = 0;
        for (int round = 0; round < 12; round++)
        {
            for (int p = 1; p <= 20; p++)
            {
                tick += 5;
                strainedWs.ObserveAccess(new PageId(p));
                strainedCls.RecordPageAccess(new PageId(p), tick, isSequentialScan: p > 12);
                if (round > 0 && p <= 8)
                {
                    strainedThrash.RecordEviction(new PageId(p), tick - 2, wasDirty: true);
                }
                bool isHit = p <= 4;
                strainedHist.RecordAccess(isHit, isHit ? 4 : 8500, tick, isDirty: true, isSequential: p > 12);
                strainedThrash.RecordFetch(new PageId(p), isHit, tick, isSequentialScan: p > 12);
            }
        }

        BufferPoolMetricsSnapshot dirtyTelemetry = new(8, 48, 192, 8, 10, 20.0, 8500.0, 12000.0);
        BufferAdvisorReport strainedReport = BufferAdvisorReport.Generate(
            poolCapacityPages: 8,
            currentTick: tick,
            strainedHist,
            strainedWs,
            strainedCls,
            strainedThrash,
            telemetrySnapshot: dirtyTelemetry);

        Assert.Equal(20, strainedReport.RecommendedPoolCapacityPages);
        Assert.True(strainedReport.CapacityDeltaPages > 0);
        Assert.True(strainedReport.MemoryDeltaBytes > 0);
        Assert.True(strainedReport.HealthScore < 75.0);
        Assert.True(strainedReport.HealthGrade >= BufferHealthGrade.Degraded);
        Assert.Contains(strainedReport.Findings, f => f.Category == "Sizing");
        Assert.Contains(strainedReport.Findings, f => f.Category == "Latency");
        Assert.Contains(strainedReport.Findings, f => f.Category == "FlushWatermark");
        Assert.Contains("Strata Buffer Pool Advisor Report", strainedReport.FormatTextReport());
        Assert.Contains("Grade=", strainedReport.FormatCompactSummary());

        BufferHitRateHistogram healthyHist = new(bucketSpanTicks: 100, maxBuckets: 16);
        WorkingSetEstimator healthyWs = new(windowSize: 64, maxTrackedStackDepth: 256);
        PageTemperatureClassifier healthyCls = new();
        CacheThrashingDetector healthyThrash = new(poolCapacityPages: 64, windowSizeFetches: 64);

        for (int i = 0; i < 80; i++)
        {
            PageId page = new((i % 4) + 1);
            healthyWs.ObserveAccess(page);
            healthyCls.RecordPageAccess(page, i * 10L);
            bool hit = i >= 4;
            healthyHist.RecordAccess(hit, hit ? 3 : 400, i * 10L);
            healthyThrash.RecordFetch(page, hit, i * 10L);
        }

        BufferAdvisorReport healthyReport = BufferAdvisorReport.Generate(
            poolCapacityPages: 64,
            currentTick: 800L,
            healthyHist,
            healthyWs,
            healthyCls,
            healthyThrash);

        Assert.True(healthyReport.HealthGrade <= BufferHealthGrade.Healthy);
        Assert.Contains(healthyReport.Findings, f => f.Category == "Sizing" && f.Severity == AdvisorFindingSeverity.Info);

        BufferAdvisorComparison comparison = healthyReport.CompareWith(strainedReport);
        Assert.True(comparison.IsImproving);
        Assert.True(comparison.HealthScoreDelta > 0.0);
        Assert.True(comparison.HitRateDelta > 0.0);

        Assert.Throws<ArgumentOutOfRangeException>(() => BufferAdvisorReport.Generate(1, 0, healthyHist, healthyWs, healthyCls, healthyThrash));
        Assert.Throws<ArgumentNullException>(() => BufferAdvisorReport.Generate(8, 0, null!, healthyWs, healthyCls, healthyThrash));
        Assert.Throws<ArgumentNullException>(() => healthyReport.CompareWith(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BufferAdvisorOptions(TargetHitRate: 1.5).Validate());
    }
}
