using System;
using System.Collections.Generic;
using Strata.Core.Storage.Quota;
using Xunit;

namespace Strata.Core.Tests.Storage.Quota;

public sealed class DiskQuotaAndStatsTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void TablespaceQuotaTracker_EnforcesSoftAndHardLimitsAndReservations()
    {
        var tracker = new TablespaceQuotaTracker();
        tracker.RegisterTablespace("main", softLimitBytes: 100, hardLimitBytes: 150, initialUsedBytes: 20);

        Assert.True(tracker.TryAllocate("main", 60, out QuotaDecision d1));
        Assert.Equal(QuotaDecision.Allowed, d1);

        QuotaDecision d2 = tracker.Allocate("main", 30);
        Assert.Equal(QuotaDecision.AllowedSoftLimitExceeded, d2);
        Assert.Single(tracker.GetTablespacesExceedingSoftLimit());

        QuotaReservation reservation = tracker.Reserve("main", 30, TimeSpan.FromMinutes(5), BaseTime);
        Assert.False(tracker.TryAllocate("main", 20, out QuotaDecision denied));
        Assert.Equal(QuotaDecision.DeniedHardLimitExceeded, denied);

        tracker.CommitReservation(reservation.Id);
        TablespaceQuotaSnapshot snap = tracker.GetSnapshot("main");
        Assert.Equal(140, snap.UsedBytes);
        Assert.Equal(0, snap.ReservedBytes);

        tracker.Release("main", 40);
        Assert.Equal(100, tracker.GetSnapshot("main").UsedBytes);
        Assert.Equal(100, tracker.TotalUsedBytes);
        Assert.Equal(150, tracker.TotalHardLimitBytes);
    }

    [Fact]
    public void TablespaceQuotaTracker_PrunesExpiredReservationsAndValidatesErrors()
    {
        var tracker = new TablespaceQuotaTracker();
        tracker.RegisterTablespace("temp", 50, 100);
        QuotaReservation r1 = tracker.Reserve("temp", 40, TimeSpan.FromSeconds(30), BaseTime);
        QuotaReservation r2 = tracker.Reserve("temp", 20, TimeSpan.FromMinutes(10), BaseTime);

        int pruned = tracker.PruneExpiredReservations(BaseTime.AddSeconds(60));
        Assert.Equal(1, pruned);
        Assert.Equal(20, tracker.GetSnapshot("temp").ReservedBytes);
        Assert.False(tracker.CancelReservation(r1.Id));
        Assert.True(tracker.CancelReservation(r2.Id));

        Assert.Throws<InvalidOperationException>(() => tracker.RegisterTablespace("temp", 50, 100));
        Assert.Throws<ArgumentOutOfRangeException>(() => tracker.RegisterTablespace("bad", 200, 100));
        Assert.Throws<KeyNotFoundException>(() => tracker.GetSnapshot("missing"));
        Assert.Throws<InvalidOperationException>(() => tracker.Release("temp", 1));
    }

    [Fact]
    public void PageAllocationHeatmap_TracksDensityHeatAndContiguousFreeExtents()
    {
        var heatmap = new PageAllocationHeatmap(totalPages: 20, pagesPerBucket: 5);
        Assert.Equal(4, heatmap.BucketCount);

        Assert.Equal(5, heatmap.RecordRangeAllocation(0, 5));
        Assert.Equal(0, heatmap.RecordRangeAllocation(0, 5));
        Assert.Equal(4, heatmap.RecordRangeAllocation(5, 4));
        Assert.True(heatmap.RecordAllocation(15));
        Assert.False(heatmap.RecordAllocation(15));

        heatmap.RecordWriteHit(1, 50);
        heatmap.RecordReadHit(6, 20);
        heatmap.DecayHits(0.5);

        Assert.Equal(PageHeatLevel.Critical, heatmap.GetBucket(0).HeatLevel);
        Assert.Equal(PageHeatLevel.Hot, heatmap.GetBucket(1).HeatLevel);
        Assert.Equal(PageHeatLevel.Cold, heatmap.GetBucket(2).HeatLevel);
        Assert.Equal(25, heatmap.GetBucket(0).WriteHits);

        IReadOnlyList<HeatmapBucket> top = heatmap.GetTopHotBuckets(2);
        Assert.Equal(0, top[0].BucketIndex);
        Assert.Equal(1, top[1].BucketIndex);

        Assert.Equal(9, heatmap.FindContiguousFreeExtent(5));
        Assert.Equal(9, heatmap.FindContiguousFreeExtent(6));
        Assert.Equal(-1, heatmap.FindContiguousFreeExtent(7));
        Assert.True(heatmap.GetFragmentationRatio() > 0.0);
        Assert.Equal(4, heatmap.RenderAsciiHistogram().Length);
        Assert.Throws<ArgumentOutOfRangeException>(() => heatmap.RecordAllocation(20));
    }

    [Fact]
    public void WriteAmplificationMeter_ComputesWindowedAndCumulativeMetrics()
    {
        var meter = new WriteAmplificationMeter(TimeSpan.FromMinutes(10), maxSamples: 6);
        meter.RecordLogicalAndPhysical(100, 200, BaseTime, WriteCategory.WalAppend);
        meter.RecordWrite(WriteCategory.Compaction, 100, BaseTime.AddMinutes(1));

        WriteAmplificationReport report = meter.ComputeReport(BaseTime.AddMinutes(2));
        Assert.Equal(100, report.LogicalBytes);
        Assert.Equal(300, report.PhysicalBytes);
        Assert.Equal(3.0, report.AmplificationFactor, precision: 6);
        Assert.Equal(2.0 / 3.0, meter.GetCategoryShare(WriteCategory.WalAppend, BaseTime.AddMinutes(2)), precision: 6);
        Assert.True(meter.IsThresholdExceeded(2.5, BaseTime.AddMinutes(2)));

        WriteAmplificationReport expired = meter.ComputeReport(BaseTime.AddMinutes(20));
        Assert.Equal(0, expired.LogicalBytes);
        Assert.Equal(0, expired.PhysicalBytes);
        Assert.Equal(0.0, expired.AmplificationFactor);

        WriteAmplificationReport cumulative = meter.ComputeCumulativeReport();
        Assert.Equal(100, cumulative.LogicalBytes);
        Assert.Equal(300, cumulative.PhysicalBytes);

        Assert.Throws<ArgumentException>(() =>
            meter.RecordLogicalAndPhysical(10, 10, BaseTime, WriteCategory.LogicalPayload));
    }

    [Fact]
    public void GrowthProjectionEstimator_ProjectsLinearAcceleratingAndEdgeTrends()
    {
        var estimator = new GrowthProjectionEstimator(maxHistoryPoints: 100);
        Assert.Equal(GrowthTrend.Unknown, estimator.Estimate(1000, TimeSpan.FromHours(1), BaseTime).Trend);

        for (int i = 0; i < 6; i++)
        {
            estimator.AddObservation(BaseTime.AddSeconds(i * 10), 100 + (i * 20));
        }

        GrowthProjection proj = estimator.Estimate(500, TimeSpan.FromSeconds(50), BaseTime.AddSeconds(50));
        Assert.Equal(2.0, proj.BytesPerSecond, precision: 6);
        Assert.Equal(1.0, proj.RSquared, precision: 6);
        Assert.Equal(GrowthTrend.Linear, proj.Trend);
        Assert.Equal(300, proj.ProjectedBytesAtHorizon);
        Assert.Equal(TimeSpan.FromSeconds(150), proj.TimeToExhaustion);
        Assert.Equal(BaseTime.AddSeconds(200), proj.EstimatedExhaustionUtc);

        estimator.Clear();
        estimator.AddObservation(BaseTime, 100);
        estimator.AddObservation(BaseTime.AddSeconds(10), 110);
        estimator.AddObservation(BaseTime.AddSeconds(20), 120);
        estimator.AddObservation(BaseTime.AddSeconds(30), 200);
        estimator.AddObservation(BaseTime.AddSeconds(40), 300);
        Assert.Equal(GrowthTrend.Accelerating, estimator.Estimate(1000, TimeSpan.FromSeconds(10), BaseTime.AddSeconds(40)).Trend);

        Assert.Throws<ArgumentOutOfRangeException>(() => estimator.AddObservation(BaseTime.AddSeconds(5), 50));
    }

    [Fact]
    public void StorageWatermarkNotifier_AppliesHysteresisCooldownAndAcknowledge()
    {
        var received = new List<WatermarkNotification>();
        var thresholds = new WatermarkThresholds(WarningRatio: 0.70, HighRatio: 0.85, CriticalRatio: 0.95, HysteresisMargin: 0.05);
        var notifier = new StorageWatermarkNotifier(thresholds, TimeSpan.FromMinutes(5), received.Add);

        Assert.Null(notifier.Evaluate("db1", 60, 100, BaseTime));
        WatermarkNotification? warn = notifier.Evaluate("db1", 72, 100, BaseTime.AddMinutes(1));
        Assert.NotNull(warn);
        Assert.Equal(WatermarkLevel.Warning, warn.NewLevel);

        Assert.Null(notifier.Evaluate("db1", 67, 100, BaseTime.AddMinutes(2)));
        Assert.True(notifier.Acknowledge("db1", BaseTime.AddMinutes(2)));
        Assert.True(notifier.IsAcknowledged("db1"));

        WatermarkNotification? crit = notifier.Evaluate("db1", 96, 100, BaseTime.AddMinutes(3));
        Assert.NotNull(crit);
        Assert.Equal(WatermarkLevel.Critical, crit.NewLevel);
        Assert.False(notifier.IsAcknowledged("db1"));

        Assert.Null(notifier.Evaluate("db1", 50, 100, BaseTime.AddMinutes(4)));
        WatermarkNotification? rec = notifier.Evaluate("db1", 50, 100, BaseTime.AddMinutes(10));
        Assert.NotNull(rec);
        Assert.True(rec.IsRecovery);
        Assert.Equal(WatermarkLevel.Normal, rec.NewLevel);
        Assert.Equal(3, received.Count);
        Assert.Throws<ArgumentOutOfRangeException>(() => new StorageWatermarkNotifier(
            new WatermarkThresholds(0.9, 0.8, 0.95), TimeSpan.Zero));
    }
}
