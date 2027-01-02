using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Strata.Core.Observability.Metrics;
using Xunit;

namespace Strata.Core.Tests.Observability.Metrics;

public sealed class MetricsSinkTests
{
    [Fact]
    public void Registry_TracksCountersGaugesAndCanonicalLabels()
    {
        DateTimeOffset now = new(2026, 12, 30, 10, 0, 0, TimeSpan.Zero);
        CounterGaugeHistogramRegistry registry = new(() => now);

        Dictionary<string, string> labelsA = new() { ["method"] = "SELECT", ["status"] = "ok" };
        Dictionary<string, string> labelsB = new() { ["status"] = "ok", ["method"] = "SELECT" };

        registry.IncrementCounter("strata_queries_total", 2, labelsA, "Total queries");
        registry.IncrementCounter("strata_queries_total", 3, labelsB);
        registry.SetGauge("strata_active_connections", 10);
        registry.AddGauge("strata_active_connections", -4);

        Assert.True(registry.TryGetSeries("strata_queries_total", labelsA, out MetricSeriesSnapshot? counter));
        Assert.NotNull(counter);
        Assert.Equal(5.0, counter.Value);
        Assert.Equal(MetricKind.Counter, counter.Kind);

        Assert.True(registry.TryGetSeries("strata_active_connections", null, out MetricSeriesSnapshot? gauge));
        Assert.NotNull(gauge);
        Assert.Equal(6.0, gauge.Value);

        Assert.Throws<ArgumentOutOfRangeException>(() => registry.IncrementCounter("strata_queries_total", -1));
        Assert.Throws<InvalidOperationException>(() => registry.SetGauge("strata_queries_total", 1));
        Assert.Throws<ArgumentException>(() => registry.IncrementCounter("123_bad"));
        Assert.Throws<ArgumentException>(() => registry.IncrementCounter("good_name", 1, new Dictionary<string, string> { ["__reserved"] = "x" }));
    }

    [Fact]
    public void Registry_RecordsHistogramBucketsAndDetectsConflicts()
    {
        CounterGaugeHistogramRegistry registry = new();
        double[] bounds = { 1.0, 5.0, 10.0 };

        registry.ObserveHistogram("strata_query_ms", 0.5, bounds, help: "Latency in ms");
        registry.ObserveHistogram("strata_query_ms", 3.0, bounds);
        registry.ObserveHistogram("strata_query_ms", 12.0, bounds);

        Assert.True(registry.TryGetSeries("strata_query_ms", null, out MetricSeriesSnapshot? snapshot));
        Assert.NotNull(snapshot?.Histogram);
        Assert.Equal(3, snapshot.Histogram.Count);
        Assert.Equal(15.5, snapshot.Histogram.Sum, 6);
        Assert.Equal(0.5, snapshot.Histogram.Min, 6);
        Assert.Equal(12.0, snapshot.Histogram.Max, 6);
        Assert.Equal(new long[] { 1, 2, 2 }, snapshot.Histogram.CumulativeCounts);

        Assert.Throws<ArgumentException>(() => registry.ObserveHistogram("bad_hist", 1.0, new[] { 5.0, 5.0 }));
        Assert.Throws<InvalidOperationException>(() => registry.ObserveHistogram("strata_query_ms", 1.0, new[] { 1.0, 2.0 }));
    }

    [Fact]
    public void PrometheusExporter_FormatsAndEscapesAllMetricKinds()
    {
        DateTimeOffset fixedTime = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        CounterGaugeHistogramRegistry registry = new(() => fixedTime);
        registry.IncrementCounter(
            "strata_errors_total",
            7,
            new Dictionary<string, string> { ["reason"] = "bad \"sql\"\nline\\2" },
            "Count of errors\nline 2 \\ slash");
        registry.ObserveHistogram(
            "strata_exec_seconds",
            0.2,
            new[] { 0.1, 0.5, 1.0 },
            new Dictionary<string, string> { ["node"] = "n1" },
            "Execution duration");
        registry.IncrementCounter("other_metric", 1);

        PrometheusTextExporter exporter = new(
            globalLabels: new Dictionary<string, string> { ["cluster"] = "prod" },
            namePrefix: "strata_",
            includeTimestamps: true);

        using StringWriter writer = new();
        exporter.WriteTo(registry, writer);
        string text = writer.ToString();

        Assert.Contains(@"# HELP strata_errors_total Count of errors\nline 2 \\ slash", text);
        Assert.Contains("# TYPE strata_errors_total counter", text);
        Assert.Contains("cluster=\"prod\"", text);
        Assert.Contains("reason=\"bad \\\"sql\\\"\\nline\\\\2\"", text);
        Assert.Contains(fixedTime.ToUnixTimeMilliseconds().ToString(), text);
        Assert.Contains("strata_exec_seconds_bucket{cluster=\"prod\",le=\"0.5\",node=\"n1\"} 1", text);
        Assert.Contains("strata_exec_seconds_bucket{cluster=\"prod\",le=\"+Inf\",node=\"n1\"} 1", text);
        Assert.Contains("strata_exec_seconds_count{cluster=\"prod\",node=\"n1\"} 1", text);
        Assert.DoesNotContain("other_metric", text);
    }

    [Fact]
    public void HealthProbe_AppliesFilteringCachingHysteresisAndExceptionIsolation()
    {
        DateTimeOffset clock = new(2026, 12, 30, 10, 0, 0, TimeSpan.Zero);
        int invocations = 0;
        bool walFailing = true;

        HealthReadinessProbe probe = new(
            cacheTtl: TimeSpan.FromSeconds(10),
            failureThreshold: 2,
            recoveryThreshold: 2,
            clock: () => clock);

        probe.RegisterCheck("wal", ProbeKind.Readiness, () =>
        {
            invocations++;
            return walFailing
                ? HealthReadinessProbe.Unhealthy("wal", ProbeKind.Readiness, "disk full")
                : HealthReadinessProbe.Ok("wal", ProbeKind.Readiness, "ok");
        });
        probe.RegisterCheck("crash", ProbeKind.Liveness, () => throw new InvalidOperationException("boom"), critical: false);

        ProbeReport first = probe.EvaluateReadiness();
        Assert.Equal(HealthStatus.Degraded, first.OverallStatus);
        Assert.Equal(1, invocations);

        ProbeReport cached = probe.EvaluateReadiness();
        Assert.Equal(1, invocations);
        Assert.Equal(HealthStatus.Degraded, cached.OverallStatus);

        clock = clock.AddSeconds(15);
        ProbeReport second = probe.EvaluateReadiness();
        Assert.Equal(HealthStatus.Unhealthy, second.OverallStatus);
        Assert.False(second.IsReady);

        walFailing = false;
        clock = clock.AddSeconds(15);
        Assert.Equal(HealthStatus.Degraded, probe.EvaluateReadiness().OverallStatus);

        clock = clock.AddSeconds(15);
        Assert.Equal(HealthStatus.Healthy, probe.EvaluateReadiness().OverallStatus);

        ProbeReport live = probe.EvaluateLiveness();
        Assert.Equal(HealthStatus.Degraded, live.OverallStatus);
        Assert.Contains("boom", live.Results.Single().Message);
    }

    [Fact]
    public void DiagnosticManifest_ValidatesPathsRedactsMetadataAndRoundTripsJson()
    {
        DateTimeOffset created = new(2026, 12, 30, 9, 30, 0, TimeSpan.Zero);
        DiagnosticBundleManifest manifest = new("bundle-001", "1.0.0", "node-a", created);
        manifest.SetMetadata("db_password", "super-secret");
        manifest.SetMetadata("region", "us-east1");

        Assert.Equal("[REDACTED]", manifest.Metadata["db_password"]);
        Assert.Equal("us-east1", manifest.Metadata["region"]);

        byte[] payload = Encoding.UTF8.GetBytes("metric_a 1\nmetric_b 2\n");
        DiagnosticBundleEntry entry = manifest.AddEntryFromBytes("metrics\\prom.txt", "Metrics", payload);
        Assert.Equal("metrics/prom.txt", entry.RelativePath);
        Assert.Equal("metrics", entry.Category);
        Assert.True(manifest.VerifyEntry("metrics/prom.txt", payload));
        Assert.False(manifest.VerifyEntry("metrics/prom.txt", Encoding.UTF8.GetBytes("tampered")));

        Assert.Throws<ArgumentException>(() => manifest.AddEntryFromBytes("../evil.txt", "logs", payload));
        Assert.Throws<ArgumentException>(() => manifest.AddEntryFromBytes("/abs/path.txt", "logs", payload));
        Assert.Throws<InvalidOperationException>(() => manifest.AddEntryFromBytes("metrics/prom.txt", "logs", payload));

        string json = manifest.ToJson();
        DiagnosticBundleManifest restored = DiagnosticBundleManifest.FromJson(json);
        Assert.Equal(manifest.ComputeManifestDigest(), restored.ComputeManifestDigest());
        Assert.Equal(manifest.TotalSizeBytes, restored.TotalSizeBytes);
        Assert.Equal(1, restored.EntryCount);
    }

    [Fact]
    public void AlertEvaluator_TransitionsLifecycleWithForDurationCooldownAndQuantile()
    {
        DateTimeOffset start = new(2026, 12, 30, 10, 0, 0, TimeSpan.Zero);
        CounterGaugeHistogramRegistry registry = new(() => start);
        AlertThresholdEvaluator evaluator = new();

        evaluator.AddRule(new AlertRule(
            Name: "high_cpu",
            MetricName: "strata_cpu_pct",
            Operator: AlertOperator.GreaterThanOrEqual,
            Threshold: 80.0,
            Severity: AlertSeverity.Critical,
            ForDuration: TimeSpan.FromSeconds(30),
            CooldownDuration: TimeSpan.FromSeconds(60),
            RequiredLabels: new Dictionary<string, string> { ["role"] = "leader" }));

        evaluator.AddRule(new AlertRule(
            Name: "slow_p95",
            MetricName: "strata_latency_s",
            Operator: AlertOperator.GreaterThan,
            Threshold: 0.4,
            Severity: AlertSeverity.Warning,
            ForDuration: TimeSpan.Zero,
            CooldownDuration: TimeSpan.Zero,
            HistogramQuantile: 0.95));

        registry.SetGauge("strata_cpu_pct", 90.0, new Dictionary<string, string> { ["role"] = "leader" });
        registry.SetGauge("strata_cpu_pct", 99.0, new Dictionary<string, string> { ["role"] = "follower" });
        registry.ObserveHistogram("strata_latency_s", 0.1, new[] { 0.1, 0.5, 1.0 });
        registry.ObserveHistogram("strata_latency_s", 0.8, new[] { 0.1, 0.5, 1.0 });

        IReadOnlyList<AlertEvaluationEvent> t0 = evaluator.Evaluate(registry, start);
        AlertEvaluationEvent cpu0 = t0.Single(e => e.RuleName == "high_cpu");
        AlertEvaluationEvent lat0 = t0.Single(e => e.RuleName == "slow_p95");
        Assert.Equal(AlertState.Pending, cpu0.State);
        Assert.Equal(AlertState.Firing, lat0.State);

        IReadOnlyList<AlertEvaluationEvent> t1 = evaluator.Evaluate(registry, start.AddSeconds(35));
        Assert.Equal(AlertState.Firing, t1.Single(e => e.RuleName == "high_cpu").State);

        registry.SetGauge("strata_cpu_pct", 40.0, new Dictionary<string, string> { ["role"] = "leader" });
        IReadOnlyList<AlertEvaluationEvent> t2 = evaluator.Evaluate(registry, start.AddSeconds(40));
        Assert.Equal(AlertState.Resolved, t2.Single(e => e.RuleName == "high_cpu").State);

        registry.SetGauge("strata_cpu_pct", 95.0, new Dictionary<string, string> { ["role"] = "leader" });
        IReadOnlyList<AlertEvaluationEvent> t3 = evaluator.Evaluate(registry, start.AddSeconds(50));
        AlertEvaluationEvent suppressed = t3.Single(e => e.RuleName == "high_cpu");
        Assert.Equal(AlertState.Resolved, suppressed.State);
        Assert.Contains("cooldown", suppressed.Message);
    }
}
