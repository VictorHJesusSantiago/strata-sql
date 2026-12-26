using System;
using System.Collections.Generic;
using System.IO;
using Strata.Core.Catalog;
using Strata.Core.Engine;
using Strata.Core.Execution;
using Xunit;

namespace Strata.Core.Tests;

public sealed class Batch8VolcanoAndSortTests : IDisposable
{
    private readonly string _tempDir;

    public Batch8VolcanoAndSortTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"strata_b8_vol_{Guid.NewGuid():N}");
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
    public void VolcanoPipeline_DeveEncadearScanFilterProjectionLimitCorretamente()
    {
        string dbPath = Path.Combine(_tempDir, "volcano.strata");
        using StrataDatabase db = StrataDatabase.OpenOrCreate(dbPath);
        db.CreateTable("produtos", new[]
        {
            new ColumnDefinition("id", ColumnType.Int, IsPrimaryKey: true, IsNullable: false),
            new ColumnDefinition("nome", ColumnType.Text, IsNullable: false),
            new ColumnDefinition("preco", ColumnType.Int, IsNullable: false)
        });

        for (int i = 1; i <= 10; i++)
        {
            db.InsertRow("produtos", new[]
            {
                DbValue.FromInt(i),
                DbValue.FromText($"P{i}"),
                DbValue.FromInt(i * 10)
            });
        }

        using TableScanOperator scan = new(db, "produtos");
        using FilterOperator filter = new(scan, row => row[2].IntValue >= 40);
        using ProjectionLimitOperator proj = new(
            filter,
            new[] { "nome", "preco" },
            new[] { 1, 2 },
            offset: 1,
            limit: 3);

        proj.Open();
        List<DbValue[]> rows = new();
        while (proj.TryNext(out DbValue[] r))
        {
            rows.Add(r);
        }
        proj.Close();

        Assert.Equal(3, rows.Count);
        Assert.Equal("P5", rows[0][0].TextValue);
        Assert.Equal(50L, rows[0][1].IntValue);
        Assert.Equal("P7", rows[2][0].TextValue);
    }

    [Fact]
    public void ExternalMergeSorter_DeveOrdenarComRunCapacityReduzidaEMultiplasChaves()
    {
        List<DbValue[]> rows = new();
        for (int i = 20; i >= 1; i--)
        {
            rows.Add(new[] { DbValue.FromInt(i % 4), DbValue.FromInt(i) });
        }

        IReadOnlyList<DbValue[]> sorted = ExternalMergeSorter.Sort(
            rows,
            new[] { new SortKeySpec(0, Descending: false), new SortKeySpec(1, Descending: true) },
            runCapacity: 3);

        Assert.Equal(20, sorted.Count);
        Assert.Equal(0L, sorted[0][0].IntValue);
        Assert.Equal(20L, sorted[0][1].IntValue);
        Assert.Equal(3L, sorted[^1][0].IntValue);
        Assert.Equal(3L, sorted[^1][1].IntValue);
    }

    [Fact]
    public void SortMergeJoinEHashAggregate_DeveExecutarJuncaoComDuplicatasEAgregacoes()
    {
        DbValue[][] clientes =
        {
            new[] { DbValue.FromInt(1), DbValue.FromText("Sul"), DbValue.FromText("Ana") },
            new[] { DbValue.FromInt(2), DbValue.FromText("Norte"), DbValue.FromText("Bruno") },
            new[] { DbValue.FromInt(3), DbValue.FromText("Sul"), DbValue.FromText("Carla") }
        };
        DbValue[][] pedidos =
        {
            new[] { DbValue.FromInt(100), DbValue.FromInt(1), DbValue.FromInt(50) },
            new[] { DbValue.FromInt(101), DbValue.FromInt(1), DbValue.FromInt(150) },
            new[] { DbValue.FromInt(102), DbValue.FromInt(2), DbValue.FromInt(80) }
        };

        var joined = SortMergeJoinOperator.ExecuteEquiJoin(clientes, 0, pedidos, 1);
        Assert.Equal(3, joined.Count);

        var unmatched = SortMergeJoinOperator.ExecuteLeftAntiJoin(clientes, 0, pedidos, 1);
        Assert.Single(unmatched);
        Assert.Equal("Carla", unmatched[0][2].TextValue);

        var grouped = HashAggregateOperator.Aggregate(
            joined,
            new[] { 1 },
            new[]
            {
                new AggregateRequest("qtd", AggregateKind.Count, -1),
                new AggregateRequest("soma", AggregateKind.Sum, 5),
                new AggregateRequest("minimo", AggregateKind.Min, 5),
                new AggregateRequest("maximo", AggregateKind.Max, 5),
                new AggregateRequest("media", AggregateKind.Avg, 5)
            });

        Assert.Equal(2, grouped.Count);
        DbValue[] sul = grouped[0][0].TextValue == "Sul" ? grouped[0] : grouped[1];
        Assert.Equal(2L, sul[1].IntValue);
        Assert.Equal(200L, sul[2].IntValue);
        Assert.Equal(50L, sul[3].IntValue);
        Assert.Equal(150L, sul[4].IntValue);
        Assert.Equal(100.0, sul[5].RealValue, 4);
    }
}
