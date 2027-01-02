using System;
using System.Collections.Generic;
using Strata.Core.Observability.SlowLog;
using Xunit;

namespace Strata.Core.Tests.Observability.SlowLog;

public sealed class SlowQueriesTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void RingBuffer_RecordsRespectsThresholdAndOverwritesOldest()
    {
        var buffer = new SlowQueryRingBuffer(capacity: 3, minDurationThresholdMs: 50.0);
        var tags = new Dictionary<string, string> { ["env"] = "prod" };

        bool rejected = buffer.TryRecord("q0", "fp0", "SELECT 1", "p1", 10.0, 1, 16, BaseTime);
        Assert.False(rejected);
        Assert.Equal(1, buffer.TotalRejectedBelowThreshold);
        Assert.Equal(0, buffer.Count);

        Assert.True(buffer.TryRecord("q1", "fp1", "SELECT * FROM a", "p1", 60.0, 10, 1024, BaseTime.AddSeconds(1), "s1", tags));
        tags["env"] = "mutated";
        Assert.True(buffer.TryRecord("q2", "fp2", "SELECT * FROM b", "p2", 120.0, 20, 2048, BaseTime.AddSeconds(2)));
        Assert.True(buffer.TryRecord("q3", "fp1", "SELECT * FROM a", "p1", 240.0, 30, 4096, BaseTime.AddSeconds(3)));
        Assert.True(buffer.TryRecord("q4", "fp3", "SELECT * FROM c", "p3", 90.0, 5, 512, BaseTime.AddSeconds(4)));

        Assert.Equal(3, buffer.Count);
        Assert.Equal(4, buffer.TotalRecorded);
        Assert.Equal(1, buffer.TotalOverwritten);

        IReadOnlyList<SlowQueryEntry> latest = buffer.GetLatest(5);
        Assert.Equal(3, latest.Count);
        Assert.Equal("q4", latest[0].QueryId);
        Assert.Equal("q3", latest[1].QueryId);
        Assert.Equal("q2", latest[2].QueryId);

        Assert.Single(buffer.GetByFingerprint("fp1"));
        Assert.Equal(2, buffer.GetSince(BaseTime.AddSeconds(3)).Count);
        Assert.Equal("q3", buffer.GetByMinDuration(100.0)[0].QueryId);
        Assert.Equal(120.0, buffer.ComputePercentileDuration(50.0), precision: 3);

        SlowQueryBufferSnapshot snapshot = buffer.CreateSnapshot();
        Assert.Equal(3, snapshot.Entries.Count);
        buffer.Clear();
        Assert.Equal(0, buffer.Count);
        Assert.Equal(3, snapshot.Entries.Count);
    }

    [Fact]
    public void RingBuffer_ValidatesArguments()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new SlowQueryRingBuffer(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SlowQueryRingBuffer(10, -1.0));

        var buffer = new SlowQueryRingBuffer(4);
        Assert.Throws<ArgumentOutOfRangeException>(() => buffer.TryRecord("q1", "fp1", "SELECT 1", "p1", -5.0, 1, 1, BaseTime));
        Assert.Throws<ArgumentOutOfRangeException>(() => buffer.TryRecord("q1", "fp1", "SELECT 1", "p1", double.NaN, 1, 1, BaseTime));
        Assert.Throws<ArgumentOutOfRangeException>(() => buffer.ComputePercentileDuration(105.0));
        Assert.Throws<ArgumentOutOfRangeException>(() => buffer.GetLatest(-1));
    }

    [Fact]
    public void RegressionDetector_DetectsWarningAndCriticalWithoutPoisoningBaseline()
    {
        var options = new RegressionDetectorOptions(
            EwmaAlpha: 0.25,
            MinBaselineSamples: 4,
            WarningRatioThreshold: 1.8,
            CriticalRatioThreshold: 3.0,
            MinAbsoluteDeltaMs: 10.0);

        var detector = new ExecutionRegressionDetector(options);

        for (int i = 0; i < 5; i++)
        {
            RegressionReport warmup = detector.Observe("fp_orders", 20.0, BaseTime.AddSeconds(i));
            Assert.Equal(RegressionSeverity.None, warmup.Severity);
        }

        RegressionReport warning = detector.Observe("fp_orders", 42.0, BaseTime.AddSeconds(10));
        Assert.Equal(RegressionSeverity.Warning, warning.Severity);

        Assert.True(detector.TryGetBaseline("fp_orders", out double beforeCritical, out _, out int countBefore));
        RegressionReport critical = detector.Observe("fp_orders", 150.0, BaseTime.AddSeconds(11));
        Assert.Equal(RegressionSeverity.Critical, critical.Severity);
        Assert.True(detector.TryGetBaseline("fp_orders", out double afterCritical, out _, out int countAfter));
        Assert.Equal(beforeCritical, afterCritical, precision: 6);
        Assert.Equal(countBefore + 1, countAfter);

        Assert.Equal(2, detector.GetRecentRegressions().Count);

        detector.ResetFingerprint("fp_orders");
        Assert.False(detector.TryGetBaseline("fp_orders", out _, out _, out _));

        detector.ResetAll();
        Assert.Empty(detector.GetRecentRegressions());
    }

    [Fact]
    public void RegressionDetector_ValidatesOptionsAndInputs()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ExecutionRegressionDetector(new RegressionDetectorOptions(EwmaAlpha: 1.0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ExecutionRegressionDetector(new RegressionDetectorOptions(CriticalRatioThreshold: 1.2, WarningRatioThreshold: 2.0)));

        var detector = new ExecutionRegressionDetector();
        Assert.Throws<ArgumentOutOfRangeException>(() => detector.Observe("fp", -1.0, BaseTime));
        Assert.Throws<ArgumentException>(() => detector.Observe("   ", 10.0, BaseTime));
    }

    [Fact]
    public void PlanFlipAlertMonitor_TracksFlipsOscillationsAndStats()
    {
        var monitor = new PlanFlipAlertMonitor(
            oscillationWindow: TimeSpan.FromMinutes(5),
            oscillationThreshold: 3,
            regressionRatioThreshold: 1.5);

        Assert.Null(monitor.RecordExecution("fp_join", "plan_a", 10.0, BaseTime));
        Assert.Null(monitor.RecordExecution("fp_join", "plan_a", 12.0, BaseTime.AddSeconds(10)));

        PlanFlipAlert? flip1 = monitor.RecordExecution("fp_join", "plan_b", 25.0, BaseTime.AddSeconds(20));
        Assert.NotNull(flip1);
        Assert.Equal(PlanFlipSeverity.Warning, flip1.Severity);
        Assert.False(flip1.IsOscillating);

        PlanFlipAlert? flip2 = monitor.RecordExecution("fp_join", "plan_a", 11.0, BaseTime.AddSeconds(30));
        Assert.NotNull(flip2);
        Assert.Equal(2, flip2.FlipsInWindow);

        PlanFlipAlert? flip3 = monitor.RecordExecution("fp_join", "plan_b", 50.0, BaseTime.AddSeconds(40));
        Assert.NotNull(flip3);
        Assert.True(flip3.IsOscillating);
        Assert.Equal(PlanFlipSeverity.Critical, flip3.Severity);

        Assert.Equal(3, monitor.GetActiveFlipCount("fp_join", BaseTime.AddMinutes(1)));
        Assert.Equal(0, monitor.GetActiveFlipCount("fp_join", BaseTime.AddMinutes(10)));

        IReadOnlyList<PlanPerformanceStats> stats = monitor.GetPlanStats("fp_join");
        Assert.Equal(2, stats.Count);
        Assert.Equal("plan_a", stats[0].PlanHash);
        Assert.Equal(3, stats[0].ExecutionCount);

        Assert.Equal(3, monitor.GetAlerts("fp_join").Count);
        monitor.Clear();
        Assert.Empty(monitor.GetAlerts());
    }

    [Fact]
    public void TopNQueryAggregator_RanksMetricsAndComputesPercentiles()
    {
        var aggregator = new TopNQueryAggregator(maxSamplesPerFingerprint: 10);

        for (int i = 1; i <= 10; i++)
        {
            aggregator.Record("fp_fast", "SELECT id FROM users", i <= 7 ? "plan_idx" : "plan_scan", i * 2.0, 5, 100, BaseTime.AddSeconds(i));
        }

        aggregator.Record("fp_heavy", "SELECT * FROM events", "plan_scan", 500.0, 1000, 50_000, BaseTime.AddSeconds(20));

        Assert.Equal(2, aggregator.FingerprintCount);
        Assert.Equal(610.0, aggregator.TotalTimeAcrossAllQueriesMs, precision: 3);

        IReadOnlyList<QueryAggregateSummary> byTotal = aggregator.GetTopN(2, TopNMetric.TotalDuration);
        Assert.Equal("fp_heavy", byTotal[0].Fingerprint);

        IReadOnlyList<QueryAggregateSummary> byCount = aggregator.GetTopN(2, TopNMetric.ExecutionCount);
        Assert.Equal("fp_fast", byCount[0].Fingerprint);
        Assert.Equal("plan_idx", byCount[0].DominantPlanHash);
        Assert.True(byCount[0].P95DurationMs >= 18.0);
        Assert.Equal(11.0, byCount[0].AverageDurationMs, precision: 3);

        QueryAggregateSummary? summary = aggregator.GetSummary("fp_heavy");
        Assert.NotNull(summary);
        Assert.Equal(50_000, summary.TotalBytesScanned);

        aggregator.Clear();
        Assert.Equal(0, aggregator.FingerprintCount);
    }

    [Fact]
    public void SlowLogMarkdownExporter_ExportsCompleteAndEscapedReport()
    {
        var buffer = new SlowQueryRingBuffer(capacity: 10);
        var aggregator = new TopNQueryAggregator();
        var detector = new ExecutionRegressionDetector(new RegressionDetectorOptions(MinBaselineSamples: 2, MinAbsoluteDeltaMs: 1.0));
        var flipMonitor = new PlanFlipAlertMonitor(oscillationThreshold: 2);

        string sql = "SELECT a | b\nFROM big_table WHERE payload = '" + new string('x', 200) + "'";
        buffer.TryRecord("q1", "fp_pipe", sql, "plan_1", 1200.0, 50, 2 * 1024 * 1024, BaseTime);
        buffer.TryRecord("q2", "fp_pipe", sql, "plan_1", 1250.0, 60, 4096, BaseTime.AddSeconds(1));
        buffer.TryRecord("q3", "fp_pipe", sql, "plan_2", 4500.0, 90, 8192, BaseTime.AddSeconds(2));

        foreach (SlowQueryEntry entry in buffer.GetLatest(10))
        {
            aggregator.Record(entry);
        }

        IReadOnlyList<SlowQueryEntry> chronological = buffer.GetSince(BaseTime);
        foreach (SlowQueryEntry entry in chronological)
        {
            detector.Observe(entry);
            flipMonitor.RecordExecution(entry);
        }

        var exporter = new SlowLogMarkdownExporter(new MarkdownExportOptions(Title: "Test Report", MaxSqlLength: 40));
        string markdown = exporter.ExportFromComponents(buffer, aggregator, detector, flipMonitor, BaseTime.AddMinutes(1));

        Assert.Contains("# Test Report", markdown, StringComparison.Ordinal);
        Assert.Contains("## Summary", markdown, StringComparison.Ordinal);
        Assert.Contains("## Recent Slow Queries", markdown, StringComparison.Ordinal);
        Assert.Contains("## Top Queries", markdown, StringComparison.Ordinal);
        Assert.Contains("## Execution Regressions", markdown, StringComparison.Ordinal);
        Assert.Contains("## Plan Flip Alerts", markdown, StringComparison.Ordinal);
        Assert.Contains("\\|", markdown, StringComparison.Ordinal);
        Assert.Contains("...", markdown, StringComparison.Ordinal);
        Assert.Contains("2.00 MiB", markdown, StringComparison.Ordinal);
        Assert.Contains("4.50 s", markdown, StringComparison.Ordinal);
    }
}
