using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Index.Advisors;
using Xunit;

namespace Strata.Core.Tests.Index.Advisors;

public sealed class IndexAdvisorsTests
{
    [Fact]
    public void MissingIndexRecommender_RecommendsAndRanksUncoveredPatterns()
    {
        var recommender = new MissingIndexRecommender(minBenefitScore: 5.0, maxKeyColumns: 3, maxIncludedColumns: 4);
        var samples = new List<QueryPredicateSample>
        {
            new("Orders", new[] { "CustomerId" }, new[] { "OrderDate" }, new[] { "TotalAmount" }, 100_000, 120, 500),
            new("Orders", new[] { "CustomerId" }, new[] { "OrderDate" }, new[] { "Status", "TotalAmount" }, 100_000, 80, 250),
            new("Orders", new[] { "Status" }, Array.Empty<string>(), Array.Empty<string>(), 50_000, 20_000, 10),
            new("Orders", new[] { "OrderId" }, Array.Empty<string>(), new[] { "CustomerId" }, 100_000, 1, 1000)
        };
        var existing = new List<ExistingIndexSignature>
        {
            new("pk_orders", "Orders", new[] { "OrderId" }, new[] { "CustomerId" }, IsUnique: true)
        };

        var recs = recommender.Recommend(samples, existing);

        Assert.NotEmpty(recs);
        Assert.Equal("orders", recs[0].TableName);
        Assert.Equal(new[] { "customerid", "orderdate" }, recs[0].KeyColumns);
        Assert.Contains("totalamount", recs[0].IncludedColumns);
        Assert.Equal(2, recs[0].SupportingQueryCount);
        Assert.DoesNotContain(recs, r => r.KeyColumns.SequenceEqual(new[] { "orderid" }));
        Assert.True(recs[0].EstimatedScanReduction > 0.99);
    }

    [Fact]
    public void MissingIndexRecommender_SkipsZeroRowsAndValidatesInputs()
    {
        var recommender = new MissingIndexRecommender();
        var emptyResult = recommender.Recommend(Array.Empty<QueryPredicateSample>(), Array.Empty<ExistingIndexSignature>());
        Assert.Empty(emptyResult);

        var zeroExec = recommender.Recommend(
            new[] { new QueryPredicateSample("T", new[] { "A" }, Array.Empty<string>(), Array.Empty<string>(), 1000, 10, 0) },
            Array.Empty<ExistingIndexSignature>());
        Assert.Empty(zeroExec);

        Assert.Throws<ArgumentOutOfRangeException>(() => new MissingIndexRecommender(minBenefitScore: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MissingIndexRecommender(maxKeyColumns: 0));
        Assert.Throws<ArgumentException>(() => recommender.Recommend(
            new[] { new QueryPredicateSample("", new[] { "A" }, Array.Empty<string>(), Array.Empty<string>(), 100, 10, 5) },
            Array.Empty<ExistingIndexSignature>()));
    }

    [Fact]
    public void RedundantIndexDetector_FindsDuplicatesSubsumedAndUnusedWithoutDroppingPk()
    {
        var detector = new RedundantIndexDetector(unusedReadThreshold: 5, minWriteCountForUnused: 1000);
        var entries = new List<IndexCatalogEntry>
        {
            new("pk_orders", "Orders", new[] { "OrderId" }, Array.Empty<string>(), IsUnique: true, IsPrimaryKey: true, IsClustered: true, SizeBytes: 4096, ReadCount: 100, WriteCount: 5000),
            new("idx_dup_a", "Orders", new[] { "CustomerId", "OrderDate" }, new[] { "Total" }, IsUnique: false, IsPrimaryKey: false, IsClustered: false, SizeBytes: 8192, ReadCount: 50, WriteCount: 4000),
            new("idx_dup_b", "Orders", new[] { "CustomerId", "OrderDate" }, new[] { "Total" }, IsUnique: false, IsPrimaryKey: false, IsClustered: false, SizeBytes: 8192, ReadCount: 10, WriteCount: 4000),
            new("idx_prefix", "Orders", new[] { "CustomerId" }, Array.Empty<string>(), IsUnique: false, IsPrimaryKey: false, IsClustered: false, SizeBytes: 4096, ReadCount: 20, WriteCount: 4000),
            new("idx_unique_cust", "Orders", new[] { "Email" }, Array.Empty<string>(), IsUnique: true, IsPrimaryKey: false, IsClustered: false, SizeBytes: 4096, ReadCount: 0, WriteCount: 5000),
            new("idx_unused", "Orders", new[] { "Region" }, Array.Empty<string>(), IsUnique: false, IsPrimaryKey: false, IsClustered: false, SizeBytes: 16384, ReadCount: 2, WriteCount: 9000)
        };

        var findings = detector.Detect(entries);
        var summary = detector.SummarizeSavings(findings);

        Assert.DoesNotContain(findings, f => f.RedundantIndexName == "pk_orders");
        Assert.DoesNotContain(findings, f => f.RedundantIndexName == "idx_unique_cust");
        Assert.Contains(findings, f => f.RedundantIndexName == "idx_dup_b" && f.Type == RedundancyType.ExactDuplicate);
        Assert.Contains(findings, f => f.RedundantIndexName == "idx_prefix" && f.Type == RedundancyType.PrefixSubsumed);
        Assert.Contains(findings, f => f.RedundantIndexName == "idx_unused" && f.Type == RedundancyType.UnusedHighWrite);
        Assert.Equal(3, summary.TotalFindings);
        Assert.Equal(1, summary.DuplicateCount);
        Assert.Equal(1, summary.SubsumedCount);
        Assert.Equal(1, summary.UnusedCount);
        Assert.Equal(8192 + 4096 + 16384, summary.TotalReclaimableBytes);
    }

    [Fact]
    public void RedundantIndexDetector_RejectsInvalidArguments()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RedundantIndexDetector(unusedReadThreshold: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RedundantIndexDetector(minWriteCountForUnused: -1));

        var detector = new RedundantIndexDetector();
        Assert.Throws<ArgumentOutOfRangeException>(() => detector.Detect(new[]
        {
            new IndexCatalogEntry("idx_bad", "T", new[] { "A" }, Array.Empty<string>(), false, false, false, SizeBytes: -10, ReadCount: 0, WriteCount: 0)
        }));
    }

    [Fact]
    public void KeySelectivityScorer_EvaluatesSkewNullsAndRecommendsBestOrder()
    {
        var scorer = new KeySelectivityScorer();
        var distributions = new List<ColumnDistribution>
        {
            new("Status", TotalRows: 100_000, DistinctCount: 4, NullCount: 0, TopValueFrequency: 80_000),
            new("CustomerId", TotalRows: 100_000, DistinctCount: 25_000, NullCount: 500, TopValueFrequency: 20),
            new("CreatedAt", TotalRows: 100_000, DistinctCount: 95_000, NullCount: 0, TopValueFrequency: 5, HasMonotonicTrend: true)
        };

        var statusMetric = scorer.EvaluateColumn(distributions[0]);
        var custMetric = scorer.EvaluateColumn(distributions[1]);
        Assert.True(custMetric.EffectiveSelectivity > statusMetric.EffectiveSelectivity);
        Assert.Equal(0.8, statusMetric.SkewRatio);

        var best = scorer.RecommendBestOrder(
            distributions,
            maxColumns: 3,
            equalityColumns: new[] { "Status", "CustomerId" },
            rangeColumns: new[] { "CreatedAt" });

        Assert.Equal("CustomerId", best.OrderedColumns[0]);
        Assert.Equal("Status", best.OrderedColumns[1]);
        Assert.Equal("CreatedAt", best.OrderedColumns[2]);

        var rangeFirst = scorer.ScoreColumnOrder(distributions, new[] { "CreatedAt", "CustomerId" }, new HashSet<string> { "CreatedAt" });
        var eqFirst = scorer.ScoreColumnOrder(distributions, new[] { "CustomerId", "CreatedAt" }, new HashSet<string> { "CreatedAt" });
        Assert.True(eqFirst.Score > rangeFirst.Score);
        Assert.Contains("Warning", rangeFirst.Notes);
    }

    [Fact]
    public void KeySelectivityScorer_ValidatesInputsAndMissingColumn()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new KeySelectivityScorer(correlationDampening: 0.0));
        var scorer = new KeySelectivityScorer();
        var dists = new[] { new ColumnDistribution("A", 100, 10, 0, 10) };

        Assert.Throws<KeyNotFoundException>(() => scorer.ScoreColumnOrder(dists, new[] { "Missing" }));
        Assert.Throws<ArgumentOutOfRangeException>(() => scorer.EvaluateColumn(new ColumnDistribution("A", 10, 2, 11, 1)));
    }

    [Fact]
    public void IndexWriteOverheadEstimator_ComputesAmplificationAndSeverity()
    {
        var estimator = new IndexWriteOverheadEstimator();
        var lowWorkload = new TableWriteWorkload("Logs", InsertsPerSecond: 10, UpdatesPerSecond: 0, DeletesPerSecond: 2, KeyUpdateFraction: 0.0);
        var highWorkload = new TableWriteWorkload("Orders", InsertsPerSecond: 2000, UpdatesPerSecond: 1500, DeletesPerSecond: 500, KeyUpdateFraction: 0.6, HotPageRatio: 0.6);

        var narrowProfile = new IndexWriteProfile("idx_narrow", "Logs", 1, 0, 8, 0, IsUnique: false, IsClustered: false, TreeHeight: 2, FillFactor: 0.9);
        var wideUniqueProfile = new IndexWriteProfile("idx_wide", "Orders", 4, 3, 64, 48, IsUnique: true, IsClustered: false, TreeHeight: 4, FillFactor: 0.98);

        var lowEst = estimator.Estimate(lowWorkload, narrowProfile);
        var highEst = estimator.Estimate(highWorkload, wideUniqueProfile);

        Assert.Equal(WriteOverheadSeverity.Low, lowEst.Severity);
        Assert.True(highEst.ExtraIosPerSecond > lowEst.ExtraIosPerSecond);
        Assert.True(highEst.WriteAmplificationFactor > 1.0);
        Assert.True(highEst.Severity >= WriteOverheadSeverity.High);

        var summary = estimator.EstimateTableTotal(highWorkload, new[] { narrowProfile, wideUniqueProfile });
        Assert.Equal(2, summary.IndexCount);
        Assert.True(summary.TotalExtraIosPerSecond >= highEst.ExtraIosPerSecond);
    }

    [Fact]
    public void IndexWriteOverheadEstimator_HandlesZeroWritesAndInvalidParams()
    {
        var estimator = new IndexWriteOverheadEstimator();
        var idle = new TableWriteWorkload("Idle", 0, 0, 0, 0.0);
        var profile = new IndexWriteProfile("idx_a", "Idle", 1, 0, 16, 0, false, false, 2);

        var est = estimator.Estimate(idle, profile);
        Assert.Equal(0.0, est.ExtraIosPerSecond);
        Assert.Equal(1.0, est.WriteAmplificationFactor);

        Assert.Throws<ArgumentOutOfRangeException>(() => estimator.Estimate(idle, profile with { FillFactor = 1.5 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => estimator.Estimate(idle with { PageSizeBytes = 128 }, profile));
    }

    [Fact]
    public void WorkloadIndexTuner_DropsRedundantAndCreatesUnderBudget()
    {
        var tuner = new WorkloadIndexTuner();
        var input = new WorkloadTuningInput(
            TableName: "Orders",
            QuerySamples: new[]
            {
                new QueryPredicateSample("Orders", new[] { "Status", "CustomerId" }, Array.Empty<string>(), new[] { "Amount" }, 200_000, 50, 800),
                new QueryPredicateSample("Orders", new[] { "Region" }, new[] { "OrderDate" }, Array.Empty<string>(), 200_000, 200, 400)
            },
            ExistingIndexes: new[]
            {
                new IndexCatalogEntry("pk_orders", "Orders", new[] { "OrderId" }, Array.Empty<string>(), true, true, true, 16384, 5000, 2000),
                new IndexCatalogEntry("idx_old_unused", "Orders", new[] { "Notes" }, Array.Empty<string>(), false, false, false, 65536, 0, 5000)
            },
            ColumnDistributions: new[]
            {
                new ColumnDistribution("Status", 200_000, 5, 0, 120_000),
                new ColumnDistribution("CustomerId", 200_000, 50_000, 0, 20),
                new ColumnDistribution("Region", 200_000, 10, 0, 40_000),
                new ColumnDistribution("OrderDate", 200_000, 150_000, 0, 10)
            },
            WriteWorkload: new TableWriteWorkload("Orders", 50, 20, 5, 0.2),
            Budget: new TuningBudget(MaxNewIndexes: 1, MaxExtraWriteIosPerSecond: 500, MaxStorageBytes: 50_000_000, MinNetBenefitScore: 1.0, AllowDrops: true));

        var plan = tuner.Tune(input);

        Assert.Equal("Orders", plan.TableName);
        Assert.Equal(1, plan.DroppedCount);
        Assert.Equal(1, plan.CreatedCount);
        Assert.Single(plan.UnappliedRecommendations);

        var created = plan.Actions.Single(a => a.ActionType == TuningActionType.CreateIndex);
        Assert.Equal("CustomerId", created.KeyColumns[0]);
        Assert.Contains(plan.Actions, a => a.ActionType == TuningActionType.DropIndex && a.IndexName == "idx_old_unused");
    }
}
