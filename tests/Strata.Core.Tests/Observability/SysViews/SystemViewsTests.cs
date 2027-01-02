using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Observability.SysViews;
using Xunit;

namespace Strata.Core.Tests.Observability.SysViews;

public sealed class SystemViewsTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 30, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void SysTablesViewProvider_QueryFilterSortAndSummary_WorksCorrectly()
    {
        SysTablesViewProvider provider = new();
        provider.RegisterOrUpdate(new SysTableEntry("dbo", "orders", SysTableKind.BaseTable, "app", 6, 1000, 100_000, 25_000, 400, BaseTime, BaseTime));
        provider.RegisterOrUpdate(new SysTableEntry("dbo", "customers", SysTableKind.BaseTable, "app", 8, 500, 80_000, 20_000, 20, BaseTime, BaseTime));
        provider.RegisterOrUpdate(new SysTableEntry("sys", "tables", SysTableKind.View, "system", 10, 0, 0, 0, 0, BaseTime, BaseTime, IsSystemObject: true));

        IReadOnlyList<SysTableEntry> userTables = provider.Query(
            new SysTableFilter(IncludeSystemObjects: false),
            SysTableSortField.TotalSizeBytes,
            descending: true);

        Assert.Equal(2, userTables.Count);
        Assert.Equal("dbo.orders", userTables[0].QualifiedName);
        Assert.Equal("dbo.customers", userTables[1].QualifiedName);

        IReadOnlyList<SysTableEntry> bloated = provider.GetBloatCandidates(0.25, minDeadTuples: 50);
        Assert.Single(bloated);
        Assert.Equal("dbo.orders", bloated[0].QualifiedName);
        Assert.Equal(400.0 / 1400.0, provider.ComputeBloatRatio("DBO", "ORDERS"), 6);

        SysTableSummary summary = provider.BuildSummary("dbo");
        Assert.Equal(2, summary.TableCount);
        Assert.Equal(1500, summary.TotalRows);
        Assert.Equal("dbo.orders", summary.LargestTableQualifiedName);
        Assert.Equal(225_000, summary.TotalDataSizeBytes + summary.TotalIndexSizeBytes);

        IReadOnlyList<IReadOnlyDictionary<string, object?>> exported = provider.ExportRows(new SysTableFilter(SchemaName: "dbo"));
        Assert.Equal(2, exported.Count);
        Assert.Equal("dbo.customers", exported[0]["qualified_name"]);
    }

    [Fact]
    public void SysTablesViewProvider_ValidationAndMissingLookup_Throws()
    {
        SysTablesViewProvider provider = new();
        Assert.Throws<KeyNotFoundException>(() => provider.GetByName("dbo", "missing"));
        Assert.Throws<ArgumentOutOfRangeException>(() => provider.GetBloatCandidates(1.5));
        Assert.Throws<ArgumentOutOfRangeException>(() => provider.Query(limit: -1));
        Assert.Throws<ArgumentException>(() => provider.RegisterOrUpdate(
            new SysTableEntry("", "t", SysTableKind.BaseTable, "app", 1, 0, 0, 0, 0, BaseTime, BaseTime)));
        Assert.Throws<ArgumentOutOfRangeException>(() => provider.RegisterOrUpdate(
            new SysTableEntry("dbo", "t", SysTableKind.BaseTable, "app", 1, -5, 0, 0, 0, BaseTime, BaseTime)));
    }

    [Fact]
    public void SysColumnsViewProvider_ProfileOrdinalValidationAndLookup_WorksCorrectly()
    {
        SysColumnsViewProvider provider = new();
        provider.RegisterTableColumns("dbo", "orders", new[]
        {
            new SysColumnEntry("dbo", "orders", "id", 1, "BIGINT", false, IsPrimaryKey: true, IsIdentity: true, IsIndexed: true, DistinctCount: 1000),
            new SysColumnEntry("dbo", "orders", "customer_id", 2, "INT", false, IsIndexed: true, DistinctCount: 250),
            new SysColumnEntry("dbo", "orders", "notes", 3, "VARCHAR", true, MaxLength: 200, NullFraction: 0.45)
        });
        provider.RegisterOrUpdateColumn(new SysColumnEntry("dbo", "invoices", "id", 1, "BIGINT", false, IsPrimaryKey: true));
        provider.RegisterOrUpdateColumn(new SysColumnEntry("dbo", "invoices", "total", 3, "DECIMAL", false));

        SysColumnTableProfile profile = provider.BuildTableProfile("dbo", "orders");
        Assert.Equal(3, profile.TotalColumns);
        Assert.Equal(1, profile.NullableColumns);
        Assert.Equal(1, profile.PrimaryKeyColumns);
        Assert.Equal(2, profile.IndexedColumns);
        Assert.Equal(212, profile.EstimatedFixedWidthBytes);
        Assert.Equal(0.45, profile.MaxNullFraction, 4);

        Assert.True(provider.ValidateOrdinalContiguity("dbo", "orders").IsContiguous);
        SysOrdinalValidationResult invalid = provider.ValidateOrdinalContiguity("dbo", "invoices");
        Assert.False(invalid.IsContiguous);
        Assert.Equal(new[] { 2 }, invalid.MissingOrdinals);

        IReadOnlyList<SysColumnEntry> idMatches = provider.FindByColumnName("ID");
        Assert.Equal(2, idMatches.Count);

        IReadOnlyList<SysColumnEntry> nullable = provider.Query(new SysColumnFilter(IsNullable: true));
        Assert.Single(nullable);
        Assert.Equal("notes", nullable[0].ColumnName);

        Assert.Equal(3, provider.ExportRows(new SysColumnFilter(TableName: "orders")).Count);
    }

    [Fact]
    public void SysColumnsViewProvider_RejectsDuplicateOrdinalsAndInvalidValues()
    {
        SysColumnsViewProvider provider = new();
        Assert.Throws<InvalidOperationException>(() => provider.RegisterTableColumns("dbo", "bad", new[]
        {
            new SysColumnEntry("dbo", "bad", "a", 1, "INT", false),
            new SysColumnEntry("dbo", "bad", "b", 1, "INT", false)
        }));
        Assert.Throws<ArgumentException>(() => provider.RegisterTableColumns("dbo", "bad", new[]
        {
            new SysColumnEntry("other", "bad", "a", 1, "INT", false)
        }));
        Assert.Throws<ArgumentOutOfRangeException>(() => provider.RegisterOrUpdateColumn(
            new SysColumnEntry("dbo", "bad", "c", 0, "INT", false)));
        Assert.Throws<ArgumentOutOfRangeException>(() => provider.RegisterOrUpdateColumn(
            new SysColumnEntry("dbo", "bad", "c", 1, "INT", false, NullFraction: 1.2)));
    }

    [Fact]
    public void SysIndexesViewProvider_UnusedFragmentedRedundantAndHealth_WorksCorrectly()
    {
        SysIndexesViewProvider provider = new();
        provider.RegisterOrUpdate(new SysIndexEntry("dbo", "orders", "pk_orders", SysIndexType.BTree, new[] { "id" }, Array.Empty<string>(), true, true, null, 40_000, 5, 2, 500, 10, 100, 5.0));
        provider.RegisterOrUpdate(new SysIndexEntry("dbo", "orders", "ix_customer", SysIndexType.BTree, new[] { "customer_id" }, Array.Empty<string>(), false, false, null, 60_000, 8, 2, 0, 0, 250, 42.5));
        provider.RegisterOrUpdate(new SysIndexEntry("dbo", "orders", "ix_customer_date", SysIndexType.BTree, new[] { "customer_id", "created_at" }, new[] { "total" }, false, false, null, 90_000, 12, 3, 120, 30, 250, 12.0));

        SysIndexEntry updated = provider.RecordUsage("dbo", "orders", "ix_customer_date", 10, 5, 2);
        Assert.Equal(165, updated.TotalReads);
        Assert.Equal(252, updated.IndexUpdates);

        IReadOnlyList<SysIndexEntry> unused = provider.FindUnusedIndexes(minUpdatesThreshold: 10);
        Assert.Single(unused);
        Assert.Equal("ix_customer", unused[0].IndexName);

        IReadOnlyList<SysIndexEntry> fragmented = provider.FindFragmentedIndexes(30.0);
        Assert.Single(fragmented);
        Assert.Equal("ix_customer", fragmented[0].IndexName);

        IReadOnlyList<SysRedundantIndexPair> redundant = provider.FindRedundantIndexes("dbo", "orders");
        Assert.Single(redundant);
        Assert.Equal("ix_customer", redundant[0].RedundantIndexName);
        Assert.Equal("ix_customer_date", redundant[0].CoveringIndexName);

        SysIndexHealthReport health = provider.BuildHealthReport("dbo");
        Assert.Equal(3, health.TotalIndexes);
        Assert.Equal(1, health.UnusedIndexCount);
        Assert.Equal(1, health.FragmentedIndexCount);
        Assert.Equal(1, health.RedundantPairCount);

        Assert.Equal(3, provider.ExportRows().Count);
        Assert.Equal(3, provider.RemoveTableIndexes("dbo", "orders"));
        Assert.Equal(0, provider.Count);
    }

    [Fact]
    public void SysLocksViewProvider_WaitGraphDeadlockDetectionAndSummary_WorksCorrectly()
    {
        SysLocksViewProvider provider = new();
        Assert.True(SysLocksViewProvider.AreModesCompatible(SysLockMode.Shared, SysLockMode.Shared));
        Assert.False(SysLocksViewProvider.AreModesCompatible(SysLockMode.Shared, SysLockMode.Exclusive));
        Assert.False(SysLocksViewProvider.AreModesCompatible(SysLockMode.Update, SysLockMode.Update));

        provider.Upsert(new SysLockEntry("L1", 101, SysLockResourceType.Row, "dbo.orders:1", SysLockMode.Exclusive, SysLockStatus.Granted, BaseTime, BaseTime));
        provider.Upsert(new SysLockEntry("L2", 102, SysLockResourceType.Row, "dbo.orders:2", SysLockMode.Exclusive, SysLockStatus.Granted, BaseTime, BaseTime));
        provider.Upsert(new SysLockEntry("L3", 101, SysLockResourceType.Row, "dbo.orders:2", SysLockMode.Exclusive, SysLockStatus.Waiting, BaseTime.AddSeconds(1)));
        provider.Upsert(new SysLockEntry("L4", 102, SysLockResourceType.Row, "dbo.orders:1", SysLockMode.Shared, SysLockStatus.Waiting, BaseTime.AddSeconds(2)));

        IReadOnlyList<SysLockWaitEdge> edges = provider.BuildWaitForEdges();
        Assert.Equal(2, edges.Count);

        IReadOnlyList<IReadOnlyList<long>> cycles = provider.DetectDeadlockCycles();
        Assert.Single(cycles);
        Assert.Contains(101L, cycles[0]);
        Assert.Contains(102L, cycles[0]);

        DateTimeOffset now = BaseTime.AddSeconds(5);
        SysLockSummary summary = provider.BuildSummary(now);
        Assert.Equal(4, summary.TotalLocks);
        Assert.Equal(2, summary.GrantedCount);
        Assert.Equal(2, summary.WaitingCount);
        Assert.Equal(1, summary.DeadlockCycleCount);
        Assert.Equal(4000.0, summary.MaxWaitMilliseconds, 1);

        SysLockEntry promoted = provider.PromoteToGranted("L3", now);
        Assert.Equal(SysLockStatus.Granted, promoted.Status);
        Assert.Equal(2, provider.ReleaseTransaction(102));
        Assert.Equal(2, provider.Count);
        Assert.Throws<ArgumentOutOfRangeException>(() => provider.PromoteToGranted("L1", BaseTime.AddSeconds(-1)));
    }

    [Fact]
    public void SysBufferPoolViewProvider_PinLeaksColdDirtyAndStats_WorksCorrectly()
    {
        SysBufferPoolViewProvider provider = new();
        provider.ReplaceSnapshot(new[]
        {
            new SysBufferFrameEntry(0, 0, 10, SysBufferPageKind.Data, "dbo.orders", 1, false, true, 50, BaseTime.AddMinutes(-10)),
            new SysBufferFrameEntry(1, 0, 11, SysBufferPageKind.Index, "dbo.orders", 0, true, false, 3, BaseTime.AddMinutes(-15)),
            new SysBufferFrameEntry(2, 1, 12, SysBufferPageKind.Data, "dbo.customers", 0, true, true, 20, BaseTime.AddMinutes(-1)),
            new SysBufferFrameEntry(3, 1, null, SysBufferPageKind.Free, null, 0, false, false, 0, BaseTime)
        });

        Assert.Equal(4, provider.FrameCount);
        Assert.Equal(0.8, SysBufferPoolViewProvider.ComputeHitRatio(80, 20), 4);
        Assert.Equal(0.0, SysBufferPoolViewProvider.ComputeHitRatio(0, 0), 4);

        IReadOnlyList<SysBufferFrameEntry> leaks = provider.FindPinLeaks(BaseTime, TimeSpan.FromMinutes(5));
        Assert.Single(leaks);
        Assert.Equal(0, leaks[0].FrameId);

        IReadOnlyList<SysBufferFrameEntry> coldDirty = provider.FindColdDirtyFrames(BaseTime, TimeSpan.FromMinutes(5));
        Assert.Single(coldDirty);
        Assert.Equal(1, coldDirty[0].FrameId);

        SysBufferPoolStats stats = provider.BuildStats(cacheHits: 90, cacheMisses: 10);
        Assert.Equal(4, stats.TotalFrames);
        Assert.Equal(3, stats.UsedFrames);
        Assert.Equal(1, stats.FreeFrames);
        Assert.Equal(2, stats.DirtyFrames);
        Assert.Equal(1, stats.PinnedFrames);
        Assert.Equal(0.75, stats.UtilizationRatio, 4);
        Assert.Equal(2, stats.TopObjectsByFrameCount["dbo.orders"]);

        IReadOnlyList<SysBufferPoolPartitionStats> partitions = provider.BuildPartitionStats();
        Assert.Equal(2, partitions.Count);
        Assert.Equal(2, partitions[0].TotalFrames);
        Assert.Equal(1, partitions[1].UsedFrames);

        Assert.Equal(4, provider.ExportRows().Count);
        Assert.Throws<ArgumentException>(() => provider.UpsertFrame(
            new SysBufferFrameEntry(4, 0, 99, SysBufferPageKind.Free, null, 0, false, false, 0, BaseTime)));
        Assert.Throws<ArgumentException>(() => provider.UpsertFrame(
            new SysBufferFrameEntry(4, 0, null, SysBufferPageKind.Data, "dbo.x", 0, false, false, 0, BaseTime)));
    }
}
