using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Strata.Cli.Benchmarks;
using Xunit;

namespace Strata.Core.Tests.Cli.Benchmarks
{
    public sealed class BenchmarksTests
    {
        [Fact]
        public void LatencyPercentileTracker_ComputesPercentilesAndStats()
        {
            LatencyPercentileTracker tracker = new LatencyPercentileTracker(1, 100_000, 16);
            for (long i = 1; i <= 100; i++)
            {
                tracker.Record(i * 10);
            }

            LatencyPercentileSnapshot snap = tracker.Snapshot();
            Assert.Equal(100, snap.Count);
            Assert.Equal(10, snap.MinMicros);
            Assert.Equal(1000, snap.MaxMicros);
            Assert.Equal(505.0, snap.MeanMicros, 1);
            Assert.True(snap.StdDevMicros > 280.0);
            Assert.InRange(snap.P50Micros, 450, 560);
            Assert.InRange(snap.P99Micros, 950, 1000);
            Assert.True(tracker.MeetsSla(95.0, 1000));
            Assert.False(tracker.MeetsSla(95.0, 100));
        }

        [Fact]
        public void LatencyPercentileTracker_MergeClampResetAndErrors()
        {
            LatencyPercentileTracker a = new LatencyPercentileTracker(10, 1000, 8);
            LatencyPercentileTracker b = new LatencyPercentileTracker(10, 1000, 8);
            a.Record(2);
            a.Record(500);
            b.Record(2000);
            b.RecordDuration(TimeSpan.FromMilliseconds(0.25));

            Assert.Equal(1, a.ClampedLowCount);
            Assert.Equal(1, b.ClampedHighCount);

            a.Merge(b);
            Assert.Equal(4, a.Count);
            Assert.Equal(2, a.Snapshot().MinMicros);
            Assert.Equal(2000, a.Snapshot().MaxMicros);
            Assert.True(a.CountOverThreshold(400) >= 2);

            Assert.Throws<ArgumentOutOfRangeException>(() => a.Record(-1));
            Assert.Throws<ArgumentOutOfRangeException>(() => a.GetPercentile(101));
            Assert.Throws<InvalidOperationException>(() => a.Merge(new LatencyPercentileTracker(1, 1000, 8)));

            a.Reset();
            Assert.Equal(0, a.Count);
            Assert.Equal(0, a.GetPercentile(50));
        }

        [Fact]
        public void TpccLiteWorkloadRunner_RunsDeterministicallyAndTracksMix()
        {
            TpccWorkloadConfig config = new TpccWorkloadConfig(
                WarehouseCount: 2,
                DistrictsPerWarehouse: 4,
                ItemsPerWarehouse: 50,
                CustomersPerDistrict: 25,
                TransactionCount: 200,
                Seed: 7);

            TpccLiteWorkloadRunner runner = new TpccLiteWorkloadRunner();
            InMemoryTpccState state1 = new InMemoryTpccState(2, 4, 50, 25);
            TpccWorkloadSummary summary1 = runner.Run(config, state1);

            InMemoryTpccState state2 = new InMemoryTpccState(2, 4, 50, 25);
            TpccWorkloadSummary summary2 = runner.Run(config, state2);

            Assert.Equal(200, summary1.TotalTransactions);
            Assert.Equal(summary1.CommittedCount + summary1.AbortedCount, summary1.TotalTransactions);
            Assert.Equal(summary1.CountsByKind, summary2.CountsByKind);
            Assert.Equal(summary1.CommittedCount, summary2.CommittedCount);
            Assert.True(summary1.ThroughputTps > 0.0);
            Assert.Equal(200, summary1.CountsByKind.Values.Sum());
        }

        [Fact]
        public void TpccLiteWorkloadRunner_ValidatesConfigAndHandlesNuRand()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => TpccLiteWorkloadRunner.ValidateConfig(new TpccWorkloadConfig(WarehouseCount: 0)));
            Assert.Throws<ArgumentOutOfRangeException>(() => TpccLiteWorkloadRunner.ValidateConfig(new TpccWorkloadConfig(MaxRetries: -1)));
            Assert.Throws<ArgumentException>(() => TpccLiteWorkloadRunner.ValidateConfig(
                new TpccWorkloadConfig(NewOrderWeight: 0, PaymentWeight: 0, OrderStatusWeight: 0, DeliveryWeight: 0, StockLevelWeight: 0)));

            Random rng = new Random(12);
            for (int i = 0; i < 50; i++)
            {
                int value = TpccLiteWorkloadRunner.ComputeNuRand(15, 5, 25, 3, rng);
                Assert.InRange(value, 5, 25);
            }

            Assert.Throws<ArgumentOutOfRangeException>(() => TpccLiteWorkloadRunner.ComputeNuRand(10, 20, 10, 1, rng));
        }

        [Fact]
        public void YcsbMixWorkloadDriver_ExecutesProfilesAndValidates()
        {
            YcsbMixWorkloadDriver driver = new YcsbMixWorkloadDriver();
            foreach (YcsbWorkloadProfile profile in new[]
                     {
                         YcsbWorkloadProfile.WorkloadA,
                         YcsbWorkloadProfile.WorkloadB,
                         YcsbWorkloadProfile.WorkloadC,
                         YcsbWorkloadProfile.WorkloadD,
                         YcsbWorkloadProfile.WorkloadE,
                         YcsbWorkloadProfile.WorkloadF
                     })
            {
                YcsbWorkloadConfig cfg = YcsbMixWorkloadDriver.CreateProfileConfig(profile, recordCount: 60, operationCount: 100, seed: 9);
                YcsbWorkloadSummary summary = driver.Run(cfg);
                Assert.Equal(100, summary.TotalOperations);
                Assert.Equal(100, summary.CountsByKind.Values.Sum());
                Assert.True(summary.SucceededOperations > 0);
                Assert.True(summary.ThroughputOpsPerSec > 0.0);
            }

            Assert.Throws<ArgumentOutOfRangeException>(() => YcsbMixWorkloadDriver.CreateProfileConfig(YcsbWorkloadProfile.Custom));
            Assert.Throws<ArgumentException>(() => YcsbMixWorkloadDriver.ValidateConfig(
                new YcsbWorkloadConfig(ReadProportion: 0.2, UpdateProportion: 0.2)));
            double[] cdf = YcsbMixWorkloadDriver.BuildZipfianCdf(10, 0.99);
            Assert.Equal(1.0, cdf[9]);
            Assert.InRange(YcsbMixWorkloadDriver.SampleZipfian(cdf, new Random(1)), 0, 9);
        }

        [Fact]
        public void MemoryFootprintAuditor_DetectsBudgetBreachesAndRegressions()
        {
            MemoryFootprintAuditor auditor = new MemoryFootprintAuditor();
            auditor.RegisterRegion("BufferPool", 1000);
            auditor.RegisterRegion("WalBuffer", 500);
            auditor.RecordUsage("BufferPool", 900, 400, 10);
            auditor.RecordUsage("WalBuffer", 200, 180, 4);

            MemorySnapshot baseline = auditor.CaptureSnapshot();
            MemoryAuditReport report = auditor.Audit(baseline, warningThreshold: 0.85, wasteThreshold: 0.30);
            Assert.True(report.IsWithinBudget);
            Assert.Contains(report.Findings, f => f.RegionName == "BufferPool" && f.Severity == "WARN");

            auditor.RecordUsage("WalBuffer", 600, 500, 8);
            MemorySnapshot current = auditor.CaptureSnapshot();
            MemoryAuditReport breach = auditor.Audit(current);
            Assert.False(breach.IsWithinBudget);
            Assert.Contains(breach.Findings, f => f.RegionName == "WalBuffer" && f.Severity == "ERROR");

            IReadOnlyList<MemoryAuditFinding> regressions = auditor.CompareSnapshots(baseline, current, growthThreshold: 0.50);
            Assert.Contains(regressions, r => r.RegionName == "WalBuffer");
            Assert.Contains("OVER_BUDGET", auditor.FormatReport(breach));
            Assert.True(auditor.RemoveRegion("WalBuffer"));
            Assert.Throws<KeyNotFoundException>(() => auditor.RecordUsage("Missing", 10, 5));
        }

        [Fact]
        public void DiskThroughputBenchmark_RunsPatternsCleansUpAndValidates()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"strata_bench_test_{Guid.NewGuid():N}");
            DiskThroughputBenchmark benchmark = new DiskThroughputBenchmark();
            try
            {
                DiskBenchmarkConfig cfg = new DiskBenchmarkConfig(
                    TargetDirectory: tempDir,
                    FileSizeBytes: 32_768,
                    BlockSizeBytes: 4096,
                    RandomOperationCount: 8,
                    UseFlush: true,
                    KeepFile: false,
                    Seed: 33);

                DiskBenchmarkSummary summary = benchmark.Run(cfg);
                Assert.Equal(5, summary.Results.Count);
                Assert.All(summary.Results, r => Assert.True(r.BytesTransferred > 0 && r.Iops > 0.0));
                Assert.Empty(Directory.GetFiles(tempDir, "strata_bench_*.bin"));
                Assert.Contains("SequentialWrite", benchmark.FormatSummary(summary));

                Assert.Throws<ArgumentException>(() => DiskThroughputBenchmark.ValidateConfig(
                    new DiskBenchmarkConfig(tempDir, FileSizeBytes: 5000, BlockSizeBytes: 4096)));
                Assert.Throws<ArgumentOutOfRangeException>(() => DiskThroughputBenchmark.ValidateConfig(
                    new DiskBenchmarkConfig(tempDir, FileSizeBytes: 4096, BlockSizeBytes: 256)));
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, true);
                }
            }
        }
    }
}
