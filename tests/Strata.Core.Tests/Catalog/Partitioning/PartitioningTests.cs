using System;
using System.Collections.Generic;
using System.IO;
using Strata.Core.Catalog;
using Strata.Core.Catalog.Partitioning;
using Strata.Core.Engine;
using Strata.Core.Sql;
using Strata.Core.Storage;
using Xunit;

namespace Strata.Core.Tests.Catalog.Partitioning;

public sealed class PartitioningTests : IDisposable
{
    private readonly string _tempDir;

    public PartitioningTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"strata_part_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void PartitionMetadataStore_ShouldValidateInvariantsManageLifecycleAndPersist()
    {
        TableSchema ordersSchema = new(
            "orders",
            new[]
            {
                new ColumnDefinition("order_id", ColumnType.Int, IsPrimaryKey: true, IsNullable: false),
                new ColumnDefinition("region", ColumnType.Text, IsNullable: false)
            },
            FirstDataPageId: 1);

        PartitionMetadataStore store = new();
        Assert.Throws<StrataStorageException>(() => store.RegisterPartitionedTable(ordersSchema, "missing_col", PartitionStrategy.Range));
        Assert.Throws<StrataStorageException>(() => store.RegisterPartitionedTable("bad_hash", "order_id", ColumnType.Int, PartitionStrategy.Hash, bucketCount: 0));

        store.RegisterPartitionedTable(ordersSchema, "order_id", PartitionStrategy.Range);
        Assert.Throws<StrataStorageException>(() => store.RegisterPartitionedTable("orders", "order_id", ColumnType.Int, PartitionStrategy.Range));

        store.AddPartition("orders", new PartitionDefinition("p_0", "orders", 0, 10, PartitionStatus.Active, DbValue.FromInt(0), DbValue.FromInt(100), EstimatedRowCount: 500));
        store.AddPartition("orders", new PartitionDefinition("p_1", "orders", 1, 11, PartitionStatus.Active, DbValue.FromInt(100), DbValue.FromInt(200), EstimatedRowCount: 300));

        Assert.Throws<StrataStorageException>(() =>
            store.AddPartition("orders", new PartitionDefinition("p_overlap", "orders", 2, 12, PartitionStatus.Active, DbValue.FromInt(150), DbValue.FromInt(250))));
        Assert.Throws<StrataStorageException>(() =>
            store.AddPartition("orders", new PartitionDefinition("p_inverted", "orders", 2, 12, PartitionStatus.Active, DbValue.FromInt(300), DbValue.FromInt(200))));
        Assert.Throws<StrataStorageException>(() => { store.DropPartition("orders", "p_1"); });

        PartitionDefinition readOnlyP1 = store.SetPartitionReadOnly("orders", "p_1", readOnly: true);
        Assert.Equal(PartitionStatus.ReadOnly, readOnlyP1.Status);
        Assert.Equal(2, store.GetReadablePartitions("orders").Count);
        Assert.Single(store.GetWritablePartitions("orders"));

        store.DetachPartition("orders", "p_1");
        Assert.Throws<StrataStorageException>(() => store.DetachPartition("orders", "p_1"));
        Assert.Single(store.GetReadablePartitions("orders"));

        store.AttachPartition("orders", "p_1");
        store.UpdateEstimatedRowCount("orders", "p_1", 950);
        Assert.Equal(950, store.GetTableOrThrow("orders").Partitions[1].EstimatedRowCount);

        store.DetachPartition("orders", "p_1");
        Assert.True(store.DropPartition("orders", "p_1"));
        Assert.False(store.DropPartition("orders", "p_nonexistent"));

        string dbFile = Path.Combine(_tempDir, "partitions.strata");
        PageId metaPage;
        using (PageManager pm = PageManager.OpenOrCreate(dbFile))
        {
            metaPage = store.SaveTo(pm, PageId.Invalid);
        }
        using (PageManager pm = PageManager.OpenOrCreate(dbFile))
        {
            PartitionMetadataStore reloaded = PartitionMetadataStore.LoadFrom(pm, metaPage);
            Assert.True(reloaded.TryGetTable("orders", out PartitionedTableMetadata? meta));
            Assert.NotNull(meta);
            Assert.Equal("order_id", meta.PartitionKeyColumn);
            Assert.Single(meta.Partitions);
            Assert.Equal(500, meta.Partitions[0].EstimatedRowCount);
        }
    }

    [Fact]
    public void RangePartitionRouter_ShouldBinarySearchScanGapsSkipDefaultAndSplit()
    {
        PartitionMetadataStore store = new();
        store.RegisterPartitionedTable("events", "event_id", ColumnType.Int, PartitionStrategy.Range);
        store.AddPartition("events", new PartitionDefinition("p_low", "events", 0, 10, PartitionStatus.Active, null, DbValue.FromInt(100)));
        store.AddPartition("events", new PartitionDefinition("p_mid", "events", 1, 11, PartitionStatus.ReadOnly, DbValue.FromInt(100), DbValue.FromInt(200)));
        store.AddPartition("events", new PartitionDefinition("p_high", "events", 2, 12, PartitionStatus.Active, DbValue.FromInt(300), DbValue.FromInt(400)));
        store.AddPartition("events", new PartitionDefinition("p_def", "events", 3, 13, PartitionStatus.Active, IsDefaultPartition: true));

        RangePartitionRouter router = new(store);
        RangeRoutingResult r0 = router.RouteKey("events", DbValue.FromInt(-50));
        Assert.Equal("p_low", r0.Partition.PartitionName);
        Assert.False(r0.IsDefaultFallback);

        RangeRoutingResult rMid = router.RouteKey("events", DbValue.FromInt(100));
        Assert.Equal("p_mid", rMid.Partition.PartitionName);
        Assert.Throws<StrataStorageException>(() => router.RouteForInsert("events", DbValue.FromInt(100)));

        RangeRoutingResult rGap = router.RouteKey("events", DbValue.FromInt(250));
        Assert.True(rGap.IsDefaultFallback);
        Assert.Equal("p_def", rGap.Partition.PartitionName);

        RangeRoutingResult rNull = router.RouteKey("events", DbValue.Null(ColumnType.Int));
        Assert.True(rNull.IsDefaultFallback);

        IReadOnlyList<PartitionDefinition> contiguousScan = router.FindPartitionsForRange(
            "events", DbValue.FromInt(50), minInclusive: true, DbValue.FromInt(200), maxInclusive: false);
        Assert.Equal(2, contiguousScan.Count);
        Assert.DoesNotContain(contiguousScan, p => p.IsDefaultPartition);

        IReadOnlyList<PartitionDefinition> gapCrossingScan = router.FindPartitionsForRange(
            "events", DbValue.FromInt(150), minInclusive: true, DbValue.FromInt(350), maxInclusive: true);
        Assert.Contains(gapCrossingScan, p => p.PartitionName == "p_mid");
        Assert.Contains(gapCrossingScan, p => p.PartitionName == "p_high");
        Assert.Contains(gapCrossingScan, p => p.IsDefaultPartition);

        IReadOnlyList<PartitionDefinition> emptyWindow = router.FindPartitionsForRange(
            "events", DbValue.FromInt(150), minInclusive: false, DbValue.FromInt(150), maxInclusive: true);
        Assert.Empty(emptyWindow);

        IReadOnlyList<RangeGap> gaps = router.FindCoverageGaps("events", includeOpenEnds: true);
        Assert.Equal(2, gaps.Count);
        RangeGap gap0 = gaps[0];
        RangeGap gap1 = gaps[1];
        Assert.NotNull(gap0.LowerBoundInclusive);
        Assert.NotNull(gap0.UpperBoundExclusive);
        Assert.NotNull(gap1.LowerBoundInclusive);
        Assert.Equal(200, gap0.LowerBoundInclusive.IntValue);
        Assert.Equal(300, gap0.UpperBoundExclusive.IntValue);
        Assert.Equal(400, gap1.LowerBoundInclusive.IntValue);
        Assert.Null(gap1.UpperBoundExclusive);

        (PartitionDefinition leftHalf, PartitionDefinition rightHalf) = router.ComputeSplitBounds(
            rMid.Partition, DbValue.FromInt(150), "p_mid_a", "p_mid_b", upperHalfPageId: 25);
        Assert.NotNull(leftHalf.UpperBoundExclusive);
        Assert.NotNull(rightHalf.LowerBoundInclusive);
        Assert.Equal(150, leftHalf.UpperBoundExclusive.IntValue);
        Assert.Equal(150, rightHalf.LowerBoundInclusive.IntValue);
        Assert.Equal(25, rightHalf.FirstDataPageId);
        Assert.Throws<StrataStorageException>(() =>
        {
            _ = router.ComputeSplitBounds(rMid.Partition, DbValue.FromInt(100), "a", "b", 26);
        });
    }

    [Fact]
    public void HashPartitionRouter_ShouldDistributeEvenlySupportJumpHashAndPlanRebalance()
    {
        PartitionMetadataStore store = new();
        store.RegisterPartitionedTable("users", "user_id", ColumnType.Int, PartitionStrategy.Hash, bucketCount: 4);
        for (int i = 0; i < 4; i++)
        {
            store.AddPartition("users", new PartitionDefinition($"p_h{i}", "users", i, 20 + i, PartitionStatus.Active));
        }
        Assert.Throws<StrataStorageException>(() =>
            store.AddPartition("users", new PartitionDefinition("p_dup", "users", 2, 30, PartitionStatus.Active)));

        HashPartitionRouter router = new(store);
        HashRoutingResult first = router.RouteKey("users", DbValue.FromInt(42));
        HashRoutingResult repeat = router.RouteKey("users", DbValue.FromInt(42));
        Assert.Equal(first.BucketIndex, repeat.BucketIndex);
        Assert.Equal(first.HashCode, repeat.HashCode);
        Assert.InRange(first.BucketIndex, 0, 3);
        Assert.Throws<StrataStorageException>(() => router.RouteKey("users", DbValue.FromText("wrong_type")));

        ulong negZeroHash = router.ComputeStableHash64(DbValue.FromReal(-0.0));
        ulong posZeroHash = router.ComputeStableHash64(DbValue.FromReal(0.0));
        Assert.Equal(posZeroHash, negZeroHash);

        ulong compositeA = router.ComputeCompositeHash64(new[] { DbValue.FromInt(1), DbValue.FromText("abc") });
        ulong compositeB = router.ComputeCompositeHash64(new[] { DbValue.FromInt(1), DbValue.FromText("abd") });
        Assert.NotEqual(compositeA, compositeB);

        List<DbValue> sampleKeys = new(200);
        for (int k = 0; k < 200; k++)
        {
            sampleKeys.Add(DbValue.FromInt(k));
        }

        HashDistributionReport report = router.AnalyzeBucketDistribution("users", sampleKeys);
        Assert.Equal(200, report.TotalKeys);
        Assert.True(report.MinBucketSize > 25);
        Assert.True(report.SkewRatio < 1.6);

        IReadOnlyList<BucketRebalanceMove> modMoves = router.PlanRebalanceMoves(sampleKeys, 4, 5, useJumpConsistentHash: false);
        IReadOnlyList<BucketRebalanceMove> jumpMoves = router.PlanRebalanceMoves(sampleKeys, 4, 5, useJumpConsistentHash: true);
        Assert.True(jumpMoves.Count < modMoves.Count);
        Assert.True(jumpMoves.Count is > 15 and < 70);
        Assert.Empty(router.PlanRebalanceMoves(sampleKeys, 4, 4));

        store.DetachPartition("users", first.Partition.PartitionName);
        Assert.Throws<StrataStorageException>(() => router.RouteForInsert("users", DbValue.FromInt(42)));
    }

    [Fact]
    public void ListPartitionRouter_ShouldRouteResolveInListAndBlockDetachedOwnerLeakage()
    {
        PartitionMetadataStore store = new();
        store.RegisterPartitionedTable("sales", "country", ColumnType.Text, PartitionStrategy.List);
        store.AddPartition("sales", new PartitionDefinition("p_latam", "sales", 0, 40, PartitionStatus.Active,
            ExplicitValues: new[] { DbValue.FromText("BR"), DbValue.FromText("AR"), DbValue.FromText("UY") }));
        store.AddPartition("sales", new PartitionDefinition("p_us", "sales", 1, 41, PartitionStatus.ReadOnly,
            ExplicitValues: new[] { DbValue.FromText("US") }));
        store.AddPartition("sales", new PartitionDefinition("p_other", "sales", 2, 42, PartitionStatus.Active, IsDefaultPartition: true));

        Assert.Throws<StrataStorageException>(() =>
            store.AddPartition("sales", new PartitionDefinition("p_conflict", "sales", 3, 43, PartitionStatus.Active,
                ExplicitValues: new[] { DbValue.FromText("BR") })));
        Assert.Throws<StrataStorageException>(() =>
            store.AddPartition("sales", new PartitionDefinition("p_second_def", "sales", 3, 43, PartitionStatus.Active, IsDefaultPartition: true)));

        ListPartitionRouter router = new(store);
        ListRoutingResult br = router.RouteForInsert("sales", DbValue.FromText("BR"));
        Assert.Equal("p_latam", br.Partition.PartitionName);
        Assert.False(br.MatchedViaDefault);

        ListRoutingResult us = router.RouteKey("sales", DbValue.FromText("US"));
        Assert.Equal("p_us", us.Partition.PartitionName);
        Assert.Throws<StrataStorageException>(() => router.RouteForInsert("sales", DbValue.FromText("US")));

        ListRoutingResult jp = router.RouteKey("sales", DbValue.FromText("JP"));
        Assert.True(jp.MatchedViaDefault);
        Assert.Equal("p_other", jp.Partition.PartitionName);

        IReadOnlyList<PartitionDefinition> inResolved = router.ResolveInList(
            "sales",
            new[] { DbValue.FromText("BR"), DbValue.FromText("AR"), DbValue.FromText("JP"), DbValue.FromText("DE") });
        Assert.Equal(2, inResolved.Count);
        Assert.Equal(3, router.GetAllowedValuesForPartition("sales", "p_latam").Count);

        Assert.False(router.CanDropDefaultPartitionSafely("sales", new[] { DbValue.FromText("BR"), DbValue.FromText("JP") }));
        Assert.True(router.CanDropDefaultPartitionSafely("sales", new[] { DbValue.FromText("BR"), DbValue.FromText("US") }));

        store.DetachPartition("sales", "p_latam");
        Assert.Throws<StrataStorageException>(() => router.RouteKey("sales", DbValue.FromText("BR")));
    }

    [Fact]
    public void PartitionPruningAnalyzer_ShouldPruneRangeHashListAndHandleComplexSqlPredicates()
    {
        PartitionMetadataStore store = new();
        store.RegisterPartitionedTable("metrics", "day", ColumnType.Int, PartitionStrategy.Range);
        store.AddPartition("metrics", new PartitionDefinition("p_d1", "metrics", 0, 50, PartitionStatus.Active, DbValue.FromInt(0), DbValue.FromInt(100), EstimatedRowCount: 1000));
        store.AddPartition("metrics", new PartitionDefinition("p_d2", "metrics", 1, 51, PartitionStatus.Active, DbValue.FromInt(100), DbValue.FromInt(200), EstimatedRowCount: 1000));
        store.AddPartition("metrics", new PartitionDefinition("p_d3", "metrics", 2, 52, PartitionStatus.Active, DbValue.FromInt(200), DbValue.FromInt(300), EstimatedRowCount: 2000));

        store.RegisterPartitionedTable("tenants", "tenant_id", ColumnType.Int, PartitionStrategy.Hash, bucketCount: 4);
        for (int b = 0; b < 4; b++)
        {
            store.AddPartition("tenants", new PartitionDefinition($"p_t{b}", "tenants", b, 60 + b, PartitionStatus.Active, EstimatedRowCount: 250));
        }

        store.RegisterPartitionedTable("logs", "env", ColumnType.Text, PartitionStrategy.List);
        store.AddPartition("logs", new PartitionDefinition("p_prod", "logs", 0, 70, PartitionStatus.Active, ExplicitValues: new[] { DbValue.FromText("PROD") }, EstimatedRowCount: 800));
        store.AddPartition("logs", new PartitionDefinition("p_stage", "logs", 1, 71, PartitionStatus.Active, ExplicitValues: new[] { DbValue.FromText("STAGE") }, EstimatedRowCount: 200));

        PartitionPruningAnalyzer analyzer = new(store);

        SelectStmt rangeAnd = Assert.IsType<SelectStmt>(new SqlParser("SELECT * FROM metrics WHERE 120 <= metrics.day AND metrics.day < 250 AND metrics.region = 'SP';").ParseStatement());
        PartitionPruningResult rangeResult = analyzer.Analyze("metrics", rangeAnd.WhereClause);
        Assert.False(rangeResult.IsFullScanFallback);
        Assert.False(rangeResult.IsEmptyElimination);
        Assert.Equal(new[] { "p_d2", "p_d3" }, new[] { rangeResult.SelectedPartitions[0].PartitionName, rangeResult.SelectedPartitions[1].PartitionName });
        Assert.Equal(new[] { "p_d1" }, rangeResult.PrunedPartitionNames);
        Assert.Equal(25.0, analyzer.EstimatePrunedRowReductionPercent(rangeResult, "metrics"), 4);

        PartitionPruningResult aliasResult = analyzer.Analyze("metrics", new BinaryExpr(new ColumnRefExpr("m", "day"), "=", new LiteralExpr(50L, ColumnType.Int)), tableAlias: "m");
        Assert.Single(aliasResult.SelectedPartitions);
        Assert.Equal("p_d1", aliasResult.SelectedPartitions[0].PartitionName);

        PartitionPruningResult noWhere = analyzer.Analyze("metrics", null);
        Assert.True(noWhere.IsFullScanFallback);
        Assert.Equal(3, noWhere.SelectedPartitions.Count);

        SelectStmt contradiction = Assert.IsType<SelectStmt>(new SqlParser("SELECT * FROM metrics WHERE day > 250 AND day < 100;").ParseStatement());
        PartitionPruningResult emptyResult = analyzer.Analyze("metrics", contradiction.WhereClause);
        Assert.True(emptyResult.IsEmptyElimination);
        Assert.Empty(emptyResult.SelectedPartitions);
        Assert.Equal(3, emptyResult.PrunedPartitionNames.Count);

        SelectStmt orWithUnrelated = Assert.IsType<SelectStmt>(new SqlParser("SELECT * FROM metrics WHERE day = 50 OR status = 'OK';").ParseStatement());
        PartitionPruningResult fullScan = analyzer.Analyze("metrics", orWithUnrelated.WhereClause);
        Assert.True(fullScan.IsFullScanFallback);
        Assert.Equal(3, fullScan.SelectedPartitions.Count);

        SelectStmt hashEq = Assert.IsType<SelectStmt>(new SqlParser("SELECT * FROM tenants WHERE tenant_id = 3 + 4;").ParseStatement());
        PartitionPruningResult hashResult = analyzer.Analyze("tenants", hashEq.WhereClause);
        Assert.Single(hashResult.SelectedPartitions);
        Assert.Equal(3, hashResult.PrunedPartitionNames.Count);

        SelectStmt listNeq = Assert.IsType<SelectStmt>(new SqlParser("SELECT * FROM logs WHERE env != 'PROD';").ParseStatement());
        PartitionPruningResult listResult = analyzer.Analyze("logs", listNeq.WhereClause);
        Assert.Single(listResult.SelectedPartitions);
        Assert.Equal("p_stage", listResult.SelectedPartitions[0].PartitionName);
        Assert.Contains("Poda Seletiva", analyzer.FormatPruningReport(listResult));
    }
}
