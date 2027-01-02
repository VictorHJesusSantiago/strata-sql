using System;
using System.Collections.Generic;
using Strata.Core.Optimizer.Verifiers;
using Xunit;

namespace Strata.Core.Tests.Optimizer.Verifiers
{
    public sealed class PlanVerifiersTests
    {
        [Fact]
        public void PlanEquivalenceProver_CommutesInnerJoinAndCombinesFilters()
        {
            var prover = new PlanEquivalenceProverLite();
            var scanA = new VerifierPlanNode("sA", PlanOpKind.Scan, Array.Empty<VerifierPlanNode>(),
                new Dictionary<string, string> { ["table"] = "orders" });
            var scanB = new VerifierPlanNode("sB", PlanOpKind.Scan, Array.Empty<VerifierPlanNode>(),
                new Dictionary<string, string> { ["table"] = "customers" });

            var left = new VerifierPlanNode("f1", PlanOpKind.Filter,
                new[]
                {
                    new VerifierPlanNode("f2", PlanOpKind.Filter,
                        new[]
                        {
                            new VerifierPlanNode("j1", PlanOpKind.Join, new[] { scanA, scanB },
                                new Dictionary<string, string>
                                {
                                    ["joinType"] = "INNER",
                                    ["leftKey"] = "cid",
                                    ["rightKey"] = "id"
                                })
                        },
                        new Dictionary<string, string> { ["predicate"] = "amount > 10" })
                },
                new Dictionary<string, string> { ["predicate"] = "status = 'OPEN'" });

            var right = new VerifierPlanNode("f3", PlanOpKind.Filter,
                new[]
                {
                    new VerifierPlanNode("j2", PlanOpKind.Join, new[] { scanB, scanA },
                        new Dictionary<string, string>
                        {
                            ["joinType"] = "INNER",
                            ["leftKey"] = "id",
                            ["rightKey"] = "cid"
                        })
                },
                new Dictionary<string, string> { ["predicate"] = "status = 'OPEN' AND amount > 10" });

            EquivalenceProofResult result = prover.Prove(left, right);

            Assert.Equal(EquivalenceProofStatus.Equivalent, result.Status);
            Assert.Contains(EquivalenceRule.CommuteInnerJoin, result.AppliedRules);
            Assert.Contains(EquivalenceRule.CombineFilters, result.AppliedRules);
            Assert.Null(result.MismatchPath);
        }

        [Fact]
        public void PlanEquivalenceProver_DistinguishesDifferentOperatorsAndEnforcesDepthLimit()
        {
            var scanA = new VerifierPlanNode("sA", PlanOpKind.Scan, Array.Empty<VerifierPlanNode>(),
                new Dictionary<string, string> { ["table"] = "orders" });
            var distinct = new VerifierPlanNode("d", PlanOpKind.Distinct, new[] { scanA });
            var sort = new VerifierPlanNode("s", PlanOpKind.Sort, new[] { scanA });

            var prover = new PlanEquivalenceProverLite(maxDepth: 2);
            EquivalenceProofResult mismatch = prover.Prove(distinct, sort);
            Assert.Equal(EquivalenceProofStatus.NotEquivalent, mismatch.Status);
            Assert.Equal("root", mismatch.MismatchPath);

            var deep = new VerifierPlanNode("d2", PlanOpKind.Distinct, new[] { distinct });
            EquivalenceProofResult unknown = prover.Prove(deep, scanA);
            Assert.Equal(EquivalenceProofStatus.Unknown, unknown.Status);
            Assert.Throws<ArgumentOutOfRangeException>(() => new PlanEquivalenceProverLite(0));
        }

        [Fact]
        public void CardinalityErrorAuditor_ComputesQErrorPercentilesAndAnomalies()
        {
            var auditor = new CardinalityErrorAuditor(maxAllowedQError: 10.0, warningQError: 4.0, criticalQError: 50.0);
            Assert.Equal(5.0, auditor.ComputeQError(10, 50), 6);
            Assert.Equal(10.0, auditor.ComputeQError(0, 10), 6);

            var observations = new List<CardinalityObservation>
            {
                new("op1", "Scan", 100, 100),
                new("op2", "Filter", 50, 100),
                new("op3", "Join", 10, 600, "a.id = b.id"),
                new("op4", "Join", 200, 40)
            };

            CardinalityAuditReport report = auditor.Audit(observations);
            Assert.Equal(4, report.SampleCount);
            Assert.Equal(60.0, report.MaxQError, 6);
            Assert.False(report.PassedThreshold);
            Assert.Equal(2, report.Anomalies.Count);
            Assert.Equal("Critical", report.Anomalies[0].Severity);
            Assert.True(report.Anomalies[0].IsUnderEstimate);
            Assert.Equal("Join", report.ByOperatorKind[0].OperatorKind);
            Assert.Throws<ArgumentOutOfRangeException>(() => auditor.ComputeQError(-1, 5));
        }

        [Fact]
        public void OperatorSchemaValidator_ValidatesJoinsProjectsAndCatchesErrors()
        {
            var catalog = new Dictionary<string, IReadOnlyList<SchemaColumnDef>>
            {
                ["orders"] = new[]
                {
                    new SchemaColumnDef("id", "INT"),
                    new SchemaColumnDef("customer_id", "BIGINT"),
                    new SchemaColumnDef("amount", "DECIMAL")
                },
                ["customers"] = new[]
                {
                    new SchemaColumnDef("id", "INT"),
                    new SchemaColumnDef("name", "VARCHAR")
                }
            };

            var validPlan = new VerifierPlanNode("p1", PlanOpKind.Project,
                new[]
                {
                    new VerifierPlanNode("j1", PlanOpKind.Join,
                        new[]
                        {
                            new VerifierPlanNode("s1", PlanOpKind.Scan, Array.Empty<VerifierPlanNode>(),
                                new Dictionary<string, string> { ["table"] = "orders" }),
                            new VerifierPlanNode("s2", PlanOpKind.Scan, Array.Empty<VerifierPlanNode>(),
                                new Dictionary<string, string> { ["table"] = "customers" })
                        },
                        new Dictionary<string, string> { ["leftKey"] = "customer_id", ["rightKey"] = "id" })
                },
                OutputColumns: new[] { "order_total=amount", "name" });

            var validator = new OperatorSchemaValidator();
            SchemaValidationResult ok = validator.Validate(validPlan, catalog);
            Assert.True(ok.IsValid);
            Assert.Contains(ok.Violations, v => v.Code == "AMBIGUOUS_COLUMN" && v.Severity == SchemaSeverity.Warning);

            var badPlan = new VerifierPlanNode("lim", PlanOpKind.Limit,
                new[]
                {
                    new VerifierPlanNode("scan", PlanOpKind.Scan, Array.Empty<VerifierPlanNode>(),
                        new Dictionary<string, string> { ["table"] = "missing_tbl" })
                },
                new Dictionary<string, string> { ["limit"] = "-5" });

            SchemaValidationResult bad = validator.Validate(badPlan, catalog);
            Assert.False(bad.IsValid);
            Assert.Contains(bad.Violations, v => v.Code == "UNKNOWN_TABLE");
            Assert.Contains(bad.Violations, v => v.Code == "INVALID_LIMIT_VALUE");
        }

        [Fact]
        public void CostMonotonicityChecker_VerifiesTreeScaleAndBounds()
        {
            var checker = new CostMonotonicityChecker();
            var leafA = new CostedPlanNode("a", "Scan", 100, 10.0, 10.0, Array.Empty<CostedPlanNode>());
            var leafB = new CostedPlanNode("b", "Scan", 50, 5.0, 5.0, Array.Empty<CostedPlanNode>());
            var validRoot = new CostedPlanNode("r", "Join", 80, 20.0, 35.0, new[] { leafA, leafB });

            Assert.True(checker.CheckTree(validRoot).IsValid);

            var badRoot = new CostedPlanNode("r2", "Join", 80, 20.0, 25.0, new[] { leafA, leafB });
            CostCheckResult treeFail = checker.CheckTree(badRoot);
            Assert.False(treeFail.IsValid);
            Assert.Contains(treeFail.Violations, v => v.Code == "CUMULATIVE_BELOW_LOWER_BOUND");

            var badSweep = new List<CostSweepPoint>
            {
                new(1.0, 100.0, 1000.0),
                new(2.0, 180.0, 2000.0),
                new(4.0, 150.0, 4000.0)
            };
            CostCheckResult sweepFail = checker.CheckScaleMonotonicity(badSweep);
            Assert.False(sweepFail.IsValid);
            Assert.Contains(sweepFail.Violations, v => v.Code == "COST_NOT_MONOTONIC");

            CostCheckResult drift = checker.CheckBoundedCost(validRoot, n => n.LocalCost * 2.0, 0.1);
            Assert.False(drift.IsValid);
            Assert.Contains(drift.Violations, v => v.Code == "LOCAL_COST_DRIFT");
        }

        [Fact]
        public void PlanRegressionGate_DetectsRegressionsMissingQueriesAndDuplicates()
        {
            var gate = new PlanRegressionGate(
                warnCostRatio: 1.15,
                failCostRatio: 1.50,
                failRowRatio: 10.0,
                failOnMissingCandidate: true);

            var baselines = new List<PlanBaselineEntry>
            {
                new("q1", 100.0, 1000.0, "h1"),
                new("q2", 100.0, 1000.0, "h2"),
                new("q3", 0.5, 10.0, "h3"),
                new("q4", 50.0, 500.0, "h4")
            };

            var candidates = new List<PlanCandidateEntry>
            {
                new("q1", 120.0, 1000.0, "h1"),
                new("q2", 200.0, 1000.0, "h2_new"),
                new("q3", 0.9, 10.0, "h3"),
                new("q5", 10.0, 100.0, "h5")
            };

            PlanRegressionGateReport report = gate.Evaluate(baselines, candidates);
            Assert.Equal(GateDecision.Fail, report.OverallDecision);
            Assert.Equal(1, report.PassedCount);
            Assert.Equal(1, report.WarnedCount);
            Assert.Equal(1, report.FailedCount);
            Assert.Equal(1, report.MissingCandidateCount);
            Assert.Equal(1, report.NewQueryCount);
            Assert.Contains("q4", report.MissingQueryIds);
            Assert.Contains("q5", report.NewQueryIds);

            var top = gate.TopRegressions(report, 1);
            Assert.Single(top);
            Assert.Equal("q2", top[0].QueryId);

            Assert.Throws<ArgumentException>(() => gate.Evaluate(
                new[] { new PlanBaselineEntry("dup", 1, 1, "a"), new PlanBaselineEntry("dup", 2, 2, "b") },
                Array.Empty<PlanCandidateEntry>()));
        }
    }
}
