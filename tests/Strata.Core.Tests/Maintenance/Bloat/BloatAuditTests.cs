using System;
using System.Collections.Generic;
using Strata.Core.Maintenance.Bloat;
using Xunit;

namespace Strata.Core.Tests.Maintenance.Bloat
{
    public sealed class BloatAuditTests
    {
        [Fact]
        public void TableBloatEstimator_EstimatesHealthyAndCriticalTables()
        {
            TableBloatEstimator estimator = new TableBloatEstimator();
            TableStorageSample healthy = new TableStorageSample(
                "orders",
                LiveTuples: 1000,
                DeadTuples: 20,
                AverageTupleBytes: 120,
                TupleHeaderBytes: 24,
                PageSizeBytes: 8192,
                PageHeaderBytes: 24,
                PhysicalPages: 21);
            TableStorageSample critical = new TableStorageSample(
                "events",
                LiveTuples: 1000,
                DeadTuples: 2000,
                AverageTupleBytes: 120,
                TupleHeaderBytes: 24,
                PageSizeBytes: 8192,
                PageHeaderBytes: 24,
                PhysicalPages: 120);

            IReadOnlyList<TableBloatEstimate> batch = estimator.EstimateBatch([healthy, critical]);

            Assert.Equal(2, batch.Count);
            Assert.Equal("events", batch[0].TableName);
            Assert.Equal(TableBloatSeverity.Critical, batch[0].Severity);
            Assert.Equal("VacuumAndOnlineRepack", batch[0].RecommendedAction);
            Assert.True(batch[0].WastedBytes > 0);
            Assert.Equal(TableBloatSeverity.Healthy, batch[1].Severity);
            Assert.Equal("None", batch[1].RecommendedAction);
            Assert.Equal(batch[0].WastedBytes, estimator.SummarizeWastedBytes(batch, TableBloatSeverity.Notice));
        }

        [Fact]
        public void TableBloatEstimator_HandlesEmptyTableAndRejectsOversizedTuple()
        {
            TableBloatEstimator estimator = new TableBloatEstimator();
            TableStorageSample empty = new TableStorageSample("empty_tbl", 0, 0, 64, 24, 8192, 24, 0);
            TableBloatEstimate result = estimator.Estimate(empty);

            Assert.Equal(0, result.PhysicalBytes);
            Assert.Equal(0.0, result.BloatRatio);
            Assert.Equal(TableBloatSeverity.Healthy, result.Severity);

            TableStorageSample oversized = new TableStorageSample("huge_row", 10, 0, 9000, 24, 8192, 24, 10);
            Assert.Throws<InvalidOperationException>(() => estimator.Estimate(oversized));
            Assert.Throws<ArgumentOutOfRangeException>(() => new TableBloatEstimator(0.5, 0.3, 0.8));
        }

        [Fact]
        public void IndexDepthBalanceAuditor_DetectsDegradedAndBalancedIndexes()
        {
            IndexDepthBalanceAuditor auditor = new IndexDepthBalanceAuditor();
            IndexTreeSnapshot balanced = new IndexTreeSnapshot(
                "idx_users_email", "users", 3, 500, 20, 2, 85.0, 75.0, 92.0, 50000, 32, 8192, true);
            IndexTreeSnapshot degraded = new IndexTreeSnapshot(
                "idx_logs_ts", "logs", 6, 4000, 300, 900, 35.0, 5.0, 95.0, 100000, 24, 8192);

            IReadOnlyList<IndexAuditReport> reports = auditor.AuditAll([balanced, degraded]);

            Assert.Equal("idx_logs_ts", reports[0].IndexName);
            Assert.Equal(IndexHealthStatus.Degraded, reports[0].Status);
            Assert.NotEmpty(reports[0].Findings);
            Assert.Equal(IndexHealthStatus.Balanced, reports[1].Status);
            Assert.Single(auditor.FilterByStatus(reports, IndexHealthStatus.Skewed));
        }

        [Fact]
        public void IndexDepthBalanceAuditor_ValidatesSnapshotInvariants()
        {
            IndexDepthBalanceAuditor auditor = new IndexDepthBalanceAuditor();
            IndexTreeSnapshot invalidDensity = new IndexTreeSnapshot(
                "idx_bad", "t", 2, 10, 1, 0, 50.0, 60.0, 80.0, 100, 16, 8192);
            IndexTreeSnapshot invalidEmpty = new IndexTreeSnapshot(
                "idx_bad2", "t", 2, 10, 1, 15, 50.0, 40.0, 60.0, 100, 16, 8192);

            Assert.Throws<ArgumentOutOfRangeException>(() => auditor.Audit(invalidDensity));
            Assert.Throws<ArgumentOutOfRangeException>(() => auditor.Audit(invalidEmpty));
            Assert.Throws<ArgumentOutOfRangeException>(() => new IndexDepthBalanceAuditor(maxHealthyDepth: 0));
        }

        [Fact]
        public void UnusedIndexAdvisor_ProtectsConstraintsAndFlagsUnusedIndexes()
        {
            UnusedIndexAdvisor advisor = new UnusedIndexAdvisor(minObservationDays: 30);
            IndexUsageProfile pk = new IndexUsageProfile("pk_orders", "orders", 5_000_000, 0, 0, 0, 10000, 60, IsPrimaryKey: true);
            IndexUsageProfile fk = new IndexUsageProfile("idx_orders_user", "orders", 2_000_000, 0, 0, 0, 10000, 60, SupportsForeignKey: true);
            IndexUsageProfile unused = new IndexUsageProfile("idx_orders_legacy", "orders", 10_000_000, 0, 0, 0, 50000, 45);
            IndexUsageProfile tooShort = new IndexUsageProfile("idx_orders_new", "orders", 4_000_000, 0, 0, 0, 500, 10);
            IndexUsageProfile lowUsage = new IndexUsageProfile("idx_orders_status", "orders", 8_000_000, 2, 20, 10, 5000, 40, DaysSinceLastScan: 35);

            IReadOnlyList<IndexDropRecommendation> recs = advisor.EvaluateBatch([pk, fk, unused, tooShort, lowUsage]);

            Assert.Equal(IndexDropAction.SafeDropCandidate, recs[0].Action);
            Assert.Equal("idx_orders_legacy", recs[0].IndexName);
            Assert.Equal(18_000_000, advisor.EstimateTotalReclaimableBytes(recs, includeConsiderDrop: true));
            Assert.Equal(10_000_000, advisor.EstimateTotalReclaimableBytes(recs, includeConsiderDrop: false));
            Assert.Equal(IndexDropAction.Keep, advisor.Evaluate(pk).Action);
            Assert.Equal(IndexDropAction.Keep, advisor.Evaluate(fk).Action);
            Assert.Equal(IndexDropAction.Monitor, advisor.Evaluate(tooShort).Action);
            Assert.Equal(IndexDropAction.ConsiderDrop, advisor.Evaluate(lowUsage).Action);
        }

        [Fact]
        public void FragmentationScoreCalculator_ComputesGradesAndFleetScore()
        {
            FragmentationScoreCalculator calculator = new FragmentationScoreCalculator();
            FragmentationMetrics clean = new FragmentationMetrics(
                "customers", 100, 105, 1, 20, 92.0, 2048, 1_000_000, 1, 0.02);
            FragmentationMetrics fragmented = new FragmentationMetrics(
                "audit_log", 500, 1000, 45, 50, 35.0, 450_000, 1_000_000, 400, 0.55, HasSequentialScanPressure: true);

            IReadOnlyList<FragmentationScoreResult> batch = calculator.CalculateBatch([clean, fragmented]);
            Dictionary<string, long> sizes = new Dictionary<string, long>
            {
                ["customers"] = 1_000_000,
                ["audit_log"] = 3_000_000
            };

            double fleetScore = calculator.CalculateWeightedFleetScore(batch, sizes);

            Assert.Equal("audit_log", batch[0].ObjectName);
            Assert.True(batch[0].NeedsOnlineRebuild);
            Assert.True(batch[0].Grade >= FragmentationGrade.High);
            Assert.Equal(FragmentationGrade.Optimal, batch[1].Grade);
            Assert.True(fleetScore > batch[1].OverallScore && fleetScore < batch[0].OverallScore);
            Assert.Throws<ArgumentException>(() => new FragmentationScoreCalculator(new FragmentationWeights(0, 0, 0, 0, 0)));
        }

        [Fact]
        public void MaintenanceWindowPolicy_HandlesOvernightWindowAndBudgetScheduling()
        {
            HashSet<DayOfWeek> nights = new HashSet<DayOfWeek> { DayOfWeek.Saturday };
            MaintenanceWindowSlot overnight = new MaintenanceWindowSlot(
                "weekend_night", nights, new TimeOnly(22, 0), new TimeOnly(4, 0), 2, 100.0, true);
            MaintenanceWindowPolicy policy = new MaintenanceWindowPolicy([overnight]);

            MaintenanceJobRequest sundayEarly = new MaintenanceJobRequest(
                "job-1", "orders", MaintenanceTaskKind.IndexRebuildOnline,
                new DateTimeOffset(2026, 12, 27, 1, 0, 0, TimeSpan.Zero),
                TimeSpan.FromHours(1), 60.0, true, Priority: 5);
            MaintenanceJobRequest competing = new MaintenanceJobRequest(
                "job-2", "events", MaintenanceTaskKind.TableRepack,
                new DateTimeOffset(2026, 12, 27, 1, 0, 0, TimeSpan.Zero),
                TimeSpan.FromHours(1), 60.0, true, Priority: 1);
            MaintenanceJobRequest outside = new MaintenanceJobRequest(
                "job-3", "users", MaintenanceTaskKind.VacuumAnalyze,
                new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero),
                TimeSpan.FromMinutes(30), 20.0, false);
            MaintenanceJobRequest emergency = new MaintenanceJobRequest(
                "job-4", "payments", MaintenanceTaskKind.VacuumAnalyze,
                new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero),
                TimeSpan.FromMinutes(15), 300.0, false, IsEmergency: true);

            IReadOnlyList<MaintenanceDecision> plan = policy.PlanSchedule([outside, competing, sundayEarly, emergency]);

            Assert.True(plan[0].Approved);
            Assert.Equal("job-4", plan[0].JobId);
            Assert.Equal(250.0, plan[0].EffectiveIoAllocationMbPerSec);
            Assert.False(plan[2].Approved);
            Assert.NotNull(policy.Evaluate(outside).NextEligibleUtc);
            Assert.Throws<ArgumentException>(() => new MaintenanceWindowPolicy([]));
        }
    }
}
