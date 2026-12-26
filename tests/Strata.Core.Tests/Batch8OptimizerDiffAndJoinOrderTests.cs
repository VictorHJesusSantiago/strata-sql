using Strata.Core.Catalog;
using Strata.Core.Optimizer;
using Strata.Core.Sql;
using Xunit;

namespace Strata.Core.Tests;

public sealed class Batch8OptimizerDiffAndJoinOrderTests
{
    [Fact]
    public void JoinOrderCostEstimator_DeveOrdenarMenorCardinalidadePrimeiroEReduzirCusto()
    {
        JoinTableRelation[] relations =
        {
            new("pedidos_grandes", 10_000),
            new("categorias_pequenas", 15),
            new("clientes_medios", 500)
        };

        JoinOrderPlan best = JoinOrderCostEstimator.ChooseGreedyLeftDeepOrder(relations, defaultJoinSelectivity: 0.1);
        Assert.Equal(3, best.OrderedTables.Count);
        Assert.Equal("categorias_pequenas", best.OrderedTables[0]);
        Assert.Equal("clientes_medios", best.OrderedTables[1]);
        Assert.Equal("pedidos_grandes", best.OrderedTables[2]);

        double speedup = JoinOrderCostEstimator.CompareNaiveVsOptimizedRatio(relations, defaultJoinSelectivity: 0.1);
        Assert.True(speedup > 1.0);

        string formatted = JoinOrderCostEstimator.FormatJoinPlan(best);
        Assert.Contains("categorias_pequenas -> clientes_medios -> pedidos_grandes", formatted);
    }

    [Fact]
    public void QueryPlanDiffTool_DeveDetectarReducaoDeCustoEntreSeqScanEIndexSeek()
    {
        SchemaCatalog catalog = new();
        catalog.RegisterTable(new TableSchema("usuarios", new[]
        {
            new ColumnDefinition("id", ColumnType.Int, IsPrimaryKey: true, IsNullable: false),
            new ColumnDefinition("nome", ColumnType.Text, IsNullable: false)
        }, 1));

        SelectStmt byScan = Assert.IsType<SelectStmt>(
            new SqlParser("SELECT nome FROM usuarios WHERE nome = 'Ana';").ParseStatement());
        SelectStmt byPk = Assert.IsType<SelectStmt>(
            new SqlParser("SELECT nome FROM usuarios WHERE id = 1;").ParseStatement());

        QueryPlanner planner = new();
        planner.UpdateStatistics("usuarios", rowCount: 5_000, hasPkIndex: true);

        PhysicalPlanNode scanPlan = planner.BuildPlan(byScan, catalog);
        PhysicalPlanNode seekPlan = planner.BuildPlan(byPk, catalog);

        PlanDiffReport diff = QueryPlanDiffTool.Compare(scanPlan, seekPlan);
        Assert.False(diff.SameTopology);
        Assert.True(diff.CostDelta < 0);
        Assert.True(diff.CostReductionPercent > 95.0);

        string formatted = QueryPlanDiffTool.FormatDiffReport(diff);
        Assert.Contains("Comparativo de Planos Físicos", formatted);
        Assert.Contains("economia", formatted);

        PlanDiffReport sameDiff = QueryPlanDiffTool.Compare(seekPlan, seekPlan);
        Assert.True(sameDiff.SameTopology);
        Assert.Contains("Topologia      : Idêntica", QueryPlanDiffTool.FormatDiffReport(sameDiff));
    }

    [Fact]
    public void QueryPlanDiffTool_DeveTratarAridadeDiferenteEntrePlanos()
    {
        PhysicalPlanNode leaf = new SeqScanPlan("t", 10.0, 10);
        PhysicalPlanNode filtered = new FilterPlan(leaf, "id > 1", 11.0, 5);

        PlanDiffReport diff = QueryPlanDiffTool.Compare(leaf, filtered);
        Assert.False(diff.SameTopology);
        Assert.Contains(diff.Differences, d => d.Contains("aridade 0 -> 1"));

        double stepCost = JoinOrderCostEstimator.EstimateHashJoinStepCost(100, 1000, 0.05);
        Assert.True(stepCost > 1000.0);

        Assert.True(JoinOrderCostEstimator.IsStrictlyIncreasingCardinality(new[]
        {
            new JoinTableRelation("a", 10),
            new JoinTableRelation("b", 50),
            new JoinTableRelation("c", 200)
        }));
        Assert.False(JoinOrderCostEstimator.IsStrictlyIncreasingCardinality(new[]
        {
            new JoinTableRelation("a", 50),
            new JoinTableRelation("b", 10)
        }));

        PhysicalPlanNode seekLeaf = new IndexSeekPlan("t", 1, 1.5, 1);
        Assert.True(QueryPlanDiffTool.HasIndexSeekUpgrade(leaf, seekLeaf));
        Assert.False(QueryPlanDiffTool.HasIndexSeekUpgrade(seekLeaf, leaf));

        JoinOrderPlan emptyOrder = JoinOrderCostEstimator.ChooseGreedyLeftDeepOrder(System.Array.Empty<JoinTableRelation>());
        Assert.Empty(emptyOrder.OrderedTables);
        Assert.Equal(0L, emptyOrder.EstimatedOutputRows);

        PhysicalPlanNode joinPlan = new HashJoinPlan(leaf, seekLeaf, "t.id = t2.id", 20.0, 5);
        Assert.True(QueryPlanDiffTool.ContainsOperator(joinPlan, "HashJoin"));
        Assert.True(QueryPlanDiffTool.ContainsOperator(joinPlan, "IndexSeek"));

        PhysicalPlanNode deepSeq = new FilterPlan(new SeqScanPlan("t", 100.0, 100), "x = 1", 110.0, 20);
        PhysicalPlanNode sortPlan = new SortLimitPlan(deepSeq, 5, 115.0, 5);
        PlanDiffReport deepDiff = QueryPlanDiffTool.Compare(deepSeq, sortPlan);
        Assert.False(deepDiff.SameTopology);
        Assert.Equal("SortLimit(limit=5)", deepDiff.CandidateRootOperator);
        Assert.True(deepDiff.CostDelta > 0);
        Assert.Equal(-15L, deepDiff.RowsDelta);

        string emptyJoinFormatted = JoinOrderCostEstimator.FormatJoinPlan(emptyOrder);
        Assert.Contains("Ordem Estimada de Junção", emptyJoinFormatted);
        Assert.Contains("Custo Total    : 0", emptyJoinFormatted);

        PlanDiffReport samePlanDiff = QueryPlanDiffTool.Compare(seekLeaf, seekLeaf);
        Assert.True(samePlanDiff.SameTopology);
        Assert.Equal(0.0, samePlanDiff.CostDelta, 6);
        Assert.Equal(1.0, JoinOrderCostEstimator.CompareNaiveVsOptimizedRatio(new[] { new JoinTableRelation("single", 10) }), 6);
        Assert.False(QueryPlanDiffTool.ContainsOperator(seekLeaf, "HashJoin"));
        Assert.Equal(0.0, samePlanDiff.CostReductionPercent, 6);
    }
}
