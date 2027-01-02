using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.TimeSeries.Rollups;
using Xunit;

namespace Strata.Core.Tests.TimeSeries.Rollups;

public sealed class TsRollupsTests
{
    private static ContinuousAggDefinition CreateDefinition(
        string name = "cpu_1m",
        TimeSpan? interval = null,
        TimeSpan? lag = null,
        TimeSpan? retention = null)
    {
        return new ContinuousAggDefinition(
            name: name,
            sourceTable: "metrics_raw",
            targetTable: "metrics_1m",
            timestampColumn: "ts",
            bucketInterval: interval ?? TimeSpan.FromMinutes(1),
            groupByColumns: new[] { "host", "region", "HOST" },
            aggregates: new[]
            {
                new RollupAggregateSpec("cnt", RollupAggFunction.Count, "cpu"),
                new RollupAggregateSpec("avg_cpu", RollupAggFunction.Avg, "cpu"),
                new RollupAggregateSpec("max_cpu", RollupAggFunction.Max, "cpu"),
                new RollupAggregateSpec("min_cpu", RollupAggFunction.Min, "cpu"),
                new RollupAggregateSpec("sum_cpu", RollupAggFunction.Sum, "cpu"),
                new RollupAggregateSpec("first_cpu", RollupAggFunction.First, "cpu"),
                new RollupAggregateSpec("last_cpu", RollupAggFunction.Last, "cpu"),
                new RollupAggregateSpec("std_cpu", RollupAggFunction.StdDev, "cpu")
            },
            refreshLag: lag ?? TimeSpan.FromMinutes(1),
            retentionWindow: retention);
    }

    [Fact]
    public void ContinuousAggDefinition_AlignsBucketsDeduplicatesGroupsAndGeneratesDdl()
    {
        ContinuousAggDefinition def = CreateDefinition();
        DateTimeOffset ts = new DateTimeOffset(2026, 12, 26, 10, 5, 37, TimeSpan.Zero);

        Assert.Equal(2, def.GroupByColumns.Count);
        Assert.Equal(new DateTimeOffset(2026, 12, 26, 10, 5, 0, TimeSpan.Zero), def.AlignBucketStart(ts));
        Assert.Equal(new DateTimeOffset(2026, 12, 26, 10, 6, 0, TimeSpan.Zero), def.AlignBucketEnd(ts));
        Assert.Equal(new DateTimeOffset(2026, 12, 26, 10, 4, 0, TimeSpan.Zero), def.ComputeSafeCutoff(ts));
        Assert.Equal(6, def.EstimateBucketCount(ts, ts.AddMinutes(4).AddSeconds(30)));

        string ddl = def.ToCreateStatement();
        Assert.Contains("CREATE CONTINUOUS AGGREGATE cpu_1m INTO metrics_1m", ddl);
        Assert.Contains("AVG(cpu) AS avg_cpu", ddl);
        Assert.Contains("GROUP BY bucket_start, host, region;", ddl);

        def.Disable();
        Assert.False(def.IsEnabled);
        def.Enable();
        Assert.True(def.IsEnabled);
    }

    [Fact]
    public void ContinuousAggDefinition_ValidatesArgumentsAndRetention()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => CreateDefinition(interval: TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => CreateDefinition(lag: TimeSpan.FromSeconds(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            CreateDefinition(interval: TimeSpan.FromMinutes(5), retention: TimeSpan.FromMinutes(1)));
        Assert.Throws<ArgumentException>(() => new ContinuousAggDefinition(
            "bad", "same", "SAME", "ts", TimeSpan.FromMinutes(1), null,
            new[] { new RollupAggregateSpec("c", RollupAggFunction.Count, "v") }));
        Assert.Throws<ArgumentException>(() => new ContinuousAggDefinition(
            "bad", "src", "dst", "ts", TimeSpan.FromMinutes(1), null,
            new[]
            {
                new RollupAggregateSpec("dup", RollupAggFunction.Sum, "v"),
                new RollupAggregateSpec("DUP", RollupAggFunction.Avg, "v")
            }));
    }

    [Fact]
    public void IncrementalWatermarkTracker_CoalescesDirtyRangesAndEnforcesMonotonicity()
    {
        DateTimeOffset baseTs = new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        IncrementalWatermarkTracker tracker = new IncrementalWatermarkTracker("cpu_1m", TimeSpan.FromMinutes(1));

        tracker.AdvanceWatermark(baseTs.AddMinutes(10), baseTs.AddMinutes(11), 10);
        Assert.Throws<InvalidOperationException>(() =>
            tracker.AdvanceWatermark(baseTs.AddMinutes(5), baseTs.AddMinutes(12), 1));

        Assert.True(tracker.RecordLateData(baseTs.AddMinutes(3).AddSeconds(15)));
        Assert.True(tracker.RecordLateData(baseTs.AddMinutes(4).AddSeconds(10)));
        Assert.False(tracker.RecordLateData(baseTs.AddMinutes(12)));
        Assert.Single(tracker.DirtyRanges);
        Assert.Equal(baseTs.AddMinutes(3), tracker.DirtyRanges[0].Start);
        Assert.Equal(baseTs.AddMinutes(5), tracker.DirtyRanges[0].End);

        DirtyTimeRange partial = new DirtyTimeRange(baseTs.AddMinutes(3), baseTs.AddMinutes(4));
        Assert.True(tracker.MarkDirtyRangeResolved(partial));
        Assert.Equal(baseTs.AddMinutes(4), tracker.PeekNextDirtyRange()!.Value.Start);

        WatermarkSnapshot snap = tracker.CreateSnapshot();
        Assert.Contains("cpu_1m\t", tracker.SerializeState());

        IncrementalWatermarkTracker restored = new IncrementalWatermarkTracker("cpu_1m", TimeSpan.FromMinutes(1));
        restored.RestoreSnapshot(snap);
        Assert.Equal(tracker.HighWatermark, restored.HighWatermark);
        Assert.Single(restored.DirtyRanges);
    }

    [Fact]
    public void RollupMaterializerJob_ComputesAggregatesHandlesBackfillAndRetention()
    {
        DateTimeOffset t0 = new DateTimeOffset(2026, 12, 26, 14, 0, 0, TimeSpan.Zero);
        ContinuousAggDefinition def = CreateDefinition(retention: TimeSpan.FromMinutes(30));
        IncrementalWatermarkTracker tracker = new IncrementalWatermarkTracker(def.Name, def.BucketInterval);
        RollupMaterializerJob job = new RollupMaterializerJob(def, tracker);

        List<TimeSeriesPoint> initial = new List<TimeSeriesPoint>
        {
            new TimeSeriesPoint(t0.AddSeconds(5), "host-a", 10.0),
            new TimeSeriesPoint(t0.AddSeconds(20), "host-a", 20.0),
            new TimeSeriesPoint(t0.AddSeconds(50), "host-a", 30.0)
        };

        MaterializationResult first = job.RunOnce(initial, t0.AddMinutes(3));
        Assert.Equal(MaterializationStatus.Succeeded, first.Status);
        Assert.Equal(1, first.BucketsMaterialized);

        RollupBucketRow row = job.QueryRange(t0, t0.AddMinutes(1), "host-a").Single();
        Assert.Equal(3, row.SampleCount);
        Assert.Equal(20.0, row.Values["avg_cpu"], 6);
        Assert.Equal(60.0, row.Values["sum_cpu"], 6);
        Assert.Equal(10.0, row.Values["first_cpu"], 6);
        Assert.Equal(30.0, row.Values["last_cpu"], 6);
        Assert.Equal(10.0, row.Values["std_cpu"], 6);

        initial.Add(new TimeSeriesPoint(t0.AddSeconds(35), "host-a", 100.0));
        MaterializationResult backfill = job.RunOnce(initial, t0.AddMinutes(3));
        Assert.Equal(4, backfill.LateRowsDetected);
        Assert.Equal(1, backfill.DirtyRangesResolved);
        Assert.Equal(4, job.QueryRange(t0, t0.AddMinutes(1), "host-a").Single().SampleCount);

        MaterializationResult pruned = job.RunOnce(initial, t0.AddMinutes(60), maxBucketsPerRun: 5);
        Assert.Equal(MaterializationStatus.Succeeded, pruned.Status);
        Assert.Equal(0, job.StoredBucketCount);

        def.Disable();
        Assert.Equal(MaterializationStatus.SkippedDisabled, job.RunOnce(initial, t0.AddMinutes(61)).Status);
    }

    [Fact]
    public void AnomalyZScoreDetector_DetectsSpikesRespectsCooldownAndModifiedZScore()
    {
        DateTimeOffset t0 = new DateTimeOffset(2026, 12, 26, 15, 0, 0, TimeSpan.Zero);
        AnomalyZScoreDetector detector = new AnomalyZScoreDetector(
            windowSize: 12, warmupSamples: 6, watchThreshold: 2.0, warningThreshold: 3.0, criticalThreshold: 4.0, cooldownSteps: 2);

        for (int i = 0; i < 10; i++)
        {
            double val = 10.0 + (i % 2 == 0 ? 0.5 : -0.5);
            Assert.False(detector.Evaluate(t0.AddMinutes(i), val).IsAnomaly);
        }

        AnomalyScoreResult spike = detector.Evaluate(t0.AddMinutes(10), 50.0);
        Assert.True(spike.IsAnomaly);
        Assert.Equal(AnomalySeverity.Critical, spike.Severity);

        AnomalyScoreResult cooled = detector.Evaluate(t0.AddMinutes(11), 50.0);
        Assert.False(cooled.IsAnomaly);
        Assert.True(cooled.SuppressedByCooldown);

        AnomalyZScoreDetector madDetector = new AnomalyZScoreDetector(
            windowSize: 10, warmupSamples: 5, useModifiedZScore: true);
        for (int i = 0; i < 6; i++)
        {
            madDetector.Evaluate(t0.AddMinutes(i), 20.0 + (i % 3));
        }
        Assert.True(madDetector.Evaluate(t0.AddMinutes(7), 80.0).IsAnomaly);
        Assert.Throws<ArgumentException>(() => madDetector.Evaluate(t0.AddMinutes(8), double.NaN));
    }

    [Fact]
    public void SeasonalHoltWintersLite_ForecastsAdditiveAndMultiplicativeSeries()
    {
        SeasonalHoltWintersLite hw = new SeasonalHoltWintersLite(seasonLength: 4, alpha: 0.4, beta: 0.1, gamma: 0.2);
        Assert.Throws<InvalidOperationException>(() => hw.Forecast(2));

        double[] pattern = { 10, 20, 15, 5, 12, 22, 17, 7, 14, 24, 19, 9 };
        hw.Initialize(pattern);
        Assert.True(hw.IsInitialized);
        Assert.Equal(pattern.Length, hw.ObservationsProcessed);

        IReadOnlyList<ForecastPoint> forecast = hw.Forecast(4);
        Assert.Equal(4, forecast.Count);
        Assert.True(forecast[1].Predicted > forecast[3].Predicted);
        Assert.True(forecast[3].UpperBound - forecast[3].LowerBound >= forecast[0].UpperBound - forecast[0].LowerBound);

        ForecastErrorMetrics metrics = hw.GetErrorMetrics();
        Assert.Equal(pattern.Length, metrics.SampleCount);
        Assert.True(metrics.Rmse >= metrics.Mae);

        SeasonalHoltWintersLite mult = new SeasonalHoltWintersLite(
            seasonLength: 4, alpha: 0.3, beta: 0.1, gamma: 0.2, mode: SeasonalityMode.Multiplicative);
        mult.Initialize(new double[] { 10, 20, 15, 8, 11, 22, 16, 9 });
        Assert.True(mult.Forecast(2)[0].Predicted > 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => mult.Update(-1.0));
    }
}
