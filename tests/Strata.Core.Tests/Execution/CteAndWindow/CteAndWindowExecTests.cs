using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Execution.CteAndWindow;
using Xunit;

namespace Strata.Core.Tests.Execution.CteAndWindow;

public sealed class CteAndWindowExecTests
{
    [Fact]
    public void CommonTableExprMaterializer_OrdersAndCachesDependencies()
    {
        int baseCalls = 0;
        var mat = new CommonTableExprMaterializer(memoryBudgetBytes: 1024 * 1024);

        mat.RegisterCte(new CteDefinition(
            "derived",
            new[] { "id", "val" },
            new[] { "base_cte" },
            m => m.ReadRows("base_cte").Select(r => new object?[] { r[0], (int)r[1]! * 2 }).ToArray()));

        mat.RegisterCte(new CteDefinition(
            "base_cte",
            new[] { "id", "val" },
            Array.Empty<string>(),
            _ =>
            {
                baseCalls++;
                return new object?[][] { new object?[] { 1, 10 }, new object?[] { 2, 20 } };
            }));

        var order = mat.GetExecutionOrder();
        Assert.Equal(new[] { "base_cte", "derived" }, order);

        mat.MaterializeAll();
        var derivedRows = mat.ReadRows("derived");
        Assert.Equal(1, baseCalls);
        Assert.Equal(2, derivedRows.Count);
        Assert.Equal(20, derivedRows[0][1]);
        Assert.Equal(40, derivedRows[1][1]);
        Assert.True(mat.TryGetCte("base_cte", out var baseEntry));
        Assert.NotNull(baseEntry);
        Assert.False(baseEntry!.SpilledToDisk);
        Assert.Equal(1, baseEntry.ReadCount);
    }

    [Fact]
    public void CommonTableExprMaterializer_DetectsCyclesAndMemorySpill()
    {
        var cyclic = new CommonTableExprMaterializer();
        cyclic.RegisterCte(new CteDefinition("a", new[] { "x" }, new[] { "b" }, _ => Array.Empty<object?[]>()));
        cyclic.RegisterCte(new CteDefinition("b", new[] { "x" }, new[] { "a" }, _ => Array.Empty<object?[]>()));
        Assert.Throws<InvalidOperationException>(() => cyclic.GetExecutionOrder());

        var tiny = new CommonTableExprMaterializer(memoryBudgetBytes: 16);
        tiny.RegisterCte(new CteDefinition(
            "big",
            new[] { "text" },
            Array.Empty<string>(),
            _ => new object?[][] { new object?[] { "a very long string exceeding budget" } }));

        var entry = tiny.Materialize("big");
        Assert.True(entry.SpilledToDisk);
        Assert.True(tiny.Evict("big"));
        Assert.Equal(0, tiny.TotalEstimatedBytes);
        Assert.Throws<KeyNotFoundException>(() => tiny.ReadRows("missing"));
    }

    [Fact]
    public void CommonTableExprMaterializer_RejectsColumnMismatchAndDuplicates()
    {
        var mat = new CommonTableExprMaterializer();
        var def = new CteDefinition(
            "bad",
            new[] { "a", "b" },
            Array.Empty<string>(),
            _ => new object?[][] { new object?[] { 1 } });

        mat.RegisterCte(def);
        Assert.Throws<InvalidOperationException>(() => mat.RegisterCte(def));
        Assert.Throws<InvalidOperationException>(() => mat.Materialize("bad"));
    }

    [Fact]
    public void RecursiveCteEvaluator_TraversesHierarchyAndDeduplicatesUnion()
    {
        var edges = new (int Parent, int Child)[]
        {
            (1, 2), (1, 3), (2, 4), (3, 4)
        };

        var evaluator = new RecursiveCteEvaluator(maxIterations: 10, maxTotalRows: 50);
        var anchor = new object?[][] { new object?[] { 1 } };

        var unionResult = evaluator.Evaluate(
            "reach",
            anchor,
            (working, _) => working
                .SelectMany(r => edges.Where(e => e.Parent == (int)r[0]!).Select(e => new object?[] { e.Child }))
                .ToArray(),
            unionAll: false);

        Assert.True(unionResult.TerminatedByFixedPoint);
        Assert.Equal(4, unionResult.Rows.Count);
        Assert.Equal(1, unionResult.DuplicatesRemoved);

        var unionAllResult = evaluator.Evaluate(
            "reach_all",
            anchor,
            (working, _) => working
                .SelectMany(r => edges.Where(e => e.Parent == (int)r[0]!).Select(e => new object?[] { e.Child }))
                .ToArray(),
            unionAll: true);

        Assert.Equal(5, unionAllResult.Rows.Count);
        Assert.Equal(0, unionAllResult.DuplicatesRemoved);
    }

    [Fact]
    public void RecursiveCteEvaluator_EnforcesLimitsAndCycleDetection()
    {
        var shallow = new RecursiveCteEvaluator(maxIterations: 2, maxTotalRows: 100);
        Assert.Throws<InvalidOperationException>(() => shallow.Evaluate(
            "cnt",
            new object?[][] { new object?[] { 1 } },
            (working, _) => new object?[][] { new object?[] { (int)working[0][0]! + 1 } },
            unionAll: true));

        var smallRows = new RecursiveCteEvaluator(maxIterations: 20, maxTotalRows: 3);
        Assert.Throws<InvalidOperationException>(() => smallRows.Evaluate(
            "rows",
            new object?[][] { new object?[] { 1 } },
            (working, _) => new object?[][] { new object?[] { (int)working[0][0]! + 1 } },
            unionAll: true));

        var cycleEval = new RecursiveCteEvaluator();
        Assert.Throws<InvalidOperationException>(() => cycleEval.EvaluateWithCycleCheck(
            "loop",
            new object?[][] { new object?[] { 1 } },
            (working, _) => new object?[][] { new object?[] { (int)working[0][0]! == 1 ? 2 : 1 } },
            cycleColumnIndex: 0,
            unionAll: true,
            throwOnCycle: true));
    }

    [Fact]
    public void WindowPartitionSorter_PartitionsAndSortsWithNullOrdering()
    {
        var rows = new object?[][]
        {
            new object?[] { "eng", 100 },
            new object?[] { "eng", null },
            new object?[] { "sales", 50.5 },
            new object?[] { "eng", 100L },
            new object?[] { "sales", 75 }
        };

        var sorter = new WindowPartitionSorter();
        var sortKeys = new[]
        {
            new WindowSortKey(1, WindowSortDirection.Descending, WindowNullOrdering.NullsFirst)
        };

        var partitions = sorter.PartitionAndSort(rows, new[] { 0 }, sortKeys);
        Assert.Equal(2, partitions.Count);

        var eng = partitions[0];
        Assert.Equal("eng", eng.KeyValues[0]);
        Assert.Null(eng.Rows[0][1]);
        Assert.True(WindowPartitionSorter.ArePeerRows(eng.Rows[1], eng.Rows[2], sortKeys));

        var sales = partitions[1];
        Assert.Equal(75, sales.Rows[0][1]);
        Assert.Equal(50.5, sales.Rows[1][1]);
        Assert.Throws<ArgumentOutOfRangeException>(() => sorter.PartitionAndSort(rows, new[] { 5 }, sortKeys));
    }

    [Fact]
    public void RowNumberRankEvaluator_ComputesAllRankingFunctions()
    {
        var rows = new object?[][]
        {
            new object?[] { "d1", 100 },
            new object?[] { "d1", 90 },
            new object?[] { "d1", 90 },
            new object?[] { "d1", 70 }
        };

        var eval = new RowNumberRankEvaluator();
        var keys = new[] { new WindowSortKey(1, WindowSortDirection.Descending) };

        var rowNum = eval.Evaluate(rows, new[] { 0 }, keys, RankingFunctionKind.RowNumber);
        Assert.Equal(new object[] { 1L, 2L, 3L, 4L }, rowNum.Select(r => r[2]!).ToArray());

        var rank = eval.Evaluate(rows, new[] { 0 }, keys, RankingFunctionKind.Rank);
        Assert.Equal(new object[] { 1L, 2L, 2L, 4L }, rank.Select(r => r[2]!).ToArray());

        var dense = eval.Evaluate(rows, new[] { 0 }, keys, RankingFunctionKind.DenseRank);
        Assert.Equal(new object[] { 1L, 2L, 2L, 3L }, dense.Select(r => r[2]!).ToArray());

        var ntile = eval.Evaluate(rows, new[] { 0 }, keys, RankingFunctionKind.Ntile, ntileBuckets: 3);
        Assert.Equal(new object[] { 1L, 1L, 2L, 3L }, ntile.Select(r => r[2]!).ToArray());

        var pct = eval.Evaluate(rows, new[] { 0 }, keys, RankingFunctionKind.PercentRank);
        Assert.Equal(0.0, (double)pct[0][2]!, precision: 6);
        Assert.Equal(1.0 / 3.0, (double)pct[1][2]!, precision: 6);
        Assert.Equal(1.0, (double)pct[3][2]!, precision: 6);

        var cume = eval.Evaluate(rows, new[] { 0 }, keys, RankingFunctionKind.CumeDist);
        Assert.Equal(0.25, (double)cume[0][2]!, precision: 6);
        Assert.Equal(0.75, (double)cume[1][2]!, precision: 6);
        Assert.Equal(1.0, (double)cume[3][2]!, precision: 6);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            eval.Evaluate(rows, new[] { 0 }, keys, RankingFunctionKind.Ntile, ntileBuckets: 0));
    }

    [Fact]
    public void LagLeadFrameOperator_EvaluatesOffsetsAndFrames()
    {
        var partition = new WindowPartition(
            new object?[] { "p1" },
            new object?[][]
            {
                new object?[] { 1, 10 },
                new object?[] { 2, 20 },
                new object?[] { 3, 30 },
                new object?[] { 4, 40 }
            },
            new[] { 0, 1, 2, 3 });

        var op = new LagLeadFrameOperator();

        Assert.Equal(new object?[] { -1, 10, 20, 30 }, op.EvaluateLag(partition, 1, offset: 1, defaultValue: -1));
        Assert.Equal(new object?[] { 30, 40, -1, -1 }, op.EvaluateLead(partition, 1, offset: 2, defaultValue: -1));

        var sliding = new WindowFrameSpec(WindowFrameBound.Preceding(1), WindowFrameBound.Following(1));
        Assert.Equal(new object?[] { 10, 10, 20, 30 }, op.EvaluateFirstValue(partition, 1, sliding));
        Assert.Equal(new object?[] { 20, 30, 40, 40 }, op.EvaluateLastValue(partition, 1, sliding));
        Assert.Equal(new object?[] { 20, 20, 30, 40 }, op.EvaluateNthValue(partition, 1, n: 2, sliding));

        var sums = op.EvaluateAggregateOverFrame(
            partition,
            1,
            sliding,
            vals => vals.Sum(v => Convert.ToInt32(v)));
        Assert.Equal(new object?[] { 30, 60, 90, 70 }, sums);

        var inverted = new WindowFrameSpec(WindowFrameBound.Following(2), WindowFrameBound.Preceding(1));
        Assert.Throws<InvalidOperationException>(() => LagLeadFrameOperator.ValidateFrame(inverted));
        Assert.Throws<ArgumentOutOfRangeException>(() => op.EvaluateLag(partition, 1, offset: -1));
    }
}
