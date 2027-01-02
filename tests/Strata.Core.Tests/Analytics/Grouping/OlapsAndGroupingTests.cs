using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Analytics.Grouping;
using Xunit;

namespace Strata.Core.Tests.Analytics.Grouping
{
    public sealed class OlapsAndGroupingTests
    {
        private static List<IReadOnlyDictionary<string, object?>> SampleSalesRows() =>
            new()
            {
                new Dictionary<string, object?> { ["Region"] = "East", ["Category"] = "Books", ["Quarter"] = "Q1", ["Amount"] = 100.0 },
                new Dictionary<string, object?> { ["Region"] = "East", ["Category"] = "Books", ["Quarter"] = "Q2", ["Amount"] = 150.0 },
                new Dictionary<string, object?> { ["Region"] = "East", ["Category"] = "Music", ["Quarter"] = "Q1", ["Amount"] = 200.0 },
                new Dictionary<string, object?> { ["Region"] = "West", ["Category"] = "Books", ["Quarter"] = "Q1", ["Amount"] = 300.0 }
            };

        [Fact]
        public void GroupingSetsExpander_RollupAndCube_ExpandWithExpectedGroupingIds()
        {
            var expander = new GroupingSetsExpander();
            var idCols = new[] { "Region", "Category" };

            var rollup = expander.Expand(new[] { GroupingTerm.Rollup("Region", "Category") }, idCols);
            Assert.Equal(3, rollup.Count);
            Assert.Equal(0L, rollup[0].GroupingId);
            Assert.Equal(1L, rollup[1].GroupingId);
            Assert.Equal(3L, rollup[2].GroupingId);
            Assert.True(rollup[2].IsGrandTotal);

            var cube = expander.Expand(new[] { GroupingTerm.Cube("Region", "Category") }, idCols);
            Assert.Equal(4, cube.Count);
            Assert.Contains(cube, s => s.GroupingId == 2L && s.ContainsColumn("Category") && !s.ContainsColumn("Region"));
        }

        [Fact]
        public void GroupingSetsExpander_CrossProductAndDeduplication_WorkCorrectly()
        {
            var expander = new GroupingSetsExpander();
            var terms = new[]
            {
                GroupingTerm.SingleSet("Region"),
                GroupingTerm.GroupingSets(GroupingTerm.Rollup("Category"), GroupingTerm.SingleSet("Category"))
            };

            var deduped = expander.Expand(terms, new[] { "Region", "Category" }, deduplicate: true);
            Assert.Equal(2, deduped.Count);

            var preserved = expander.Expand(terms, new[] { "Region", "Category" }, deduplicate: false);
            Assert.Equal(3, preserved.Count);

            Assert.Equal(0, expander.ComputeGroupingIndicator(deduped[0].Columns, "Region"));
            Assert.Equal(1, expander.ComputeGroupingIndicator(deduped[0].Columns, "Quarter"));
        }

        [Fact]
        public void GroupingSetsExpander_EnforcesMaxLimitAndValidation()
        {
            var expander = new GroupingSetsExpander(maxExpandedSets: 4);
            Assert.Throws<InvalidOperationException>(() => expander.Expand(new[] { GroupingTerm.Cube("A", "B", "C") }));
            Assert.Throws<ArgumentOutOfRangeException>(() => new GroupingSetsExpander(0));
            Assert.Throws<ArgumentException>(() => GroupingTerm.Rollup());
            Assert.Throws<ArgumentException>(() => GroupingTerm.SingleSet(" "));
        }

        [Fact]
        public void RollupHierarchyBuilder_BuildsLevelsAndAggregatesMeasures()
        {
            var builder = new RollupHierarchyBuilder("Region", "Category");
            var levels = builder.BuildLevels(includeGrandTotal: true);

            Assert.Equal(3, levels.Count);
            Assert.Equal(0L, levels[0].GroupingMask);
            Assert.Equal(1L, levels[1].GroupingMask);
            Assert.Equal(3L, levels[2].GroupingMask);

            var parent = builder.FindParentLevel(levels, 0);
            Assert.NotNull(parent);
            Assert.Equal(1, parent.LevelIndex);
            Assert.Null(builder.FindParentLevel(levels, 2));

            var measures = new[]
            {
                new RollupMeasure("TotalSales", "Amount", RollupAggregateType.Sum),
                new RollupMeasure("Cnt", "Amount", RollupAggregateType.Count),
                new RollupMeasure("AvgSales", "Amount", RollupAggregateType.Average)
            };

            var rows = builder.Aggregate(SampleSalesRows(), measures);
            var grandTotal = rows.Single(r => r.Level.Depth == 0);
            Assert.Equal(750.0, grandTotal.Measures["TotalSales"]);
            Assert.Equal(4.0, grandTotal.Measures["Cnt"]);
            Assert.Equal(187.5, grandTotal.Measures["AvgSales"]);

            var eastSubTotal = rows.Single(r => r.Level.Depth == 1 && Equals(r.DimensionValues["Region"], "East"));
            Assert.Equal(450.0, eastSubTotal.Measures["TotalSales"]);
        }

        [Fact]
        public void RollupHierarchyBuilder_CompositeElementsAndErrors()
        {
            var composite = new RollupHierarchyBuilder(new[] { new[] { "Region", "Category" }, new[] { "Quarter" } });
            var levels = composite.BuildLevels();
            Assert.Equal(3, levels.Count);
            Assert.Equal(new[] { "Region", "Category" }, levels[1].ActiveColumns);

            var path = composite.ComputeRollupPath(SampleSalesRows()[0]);
            Assert.Equal(new[] { "East", "Books", "Q1" }, path);

            Assert.Throws<ArgumentException>(() => new RollupHierarchyBuilder("Region", "region"));
            Assert.Throws<ArgumentException>(() => new RollupHierarchyBuilder(Array.Empty<string>()));
            Assert.Throws<ArgumentOutOfRangeException>(() => composite.FindParentLevel(levels, 99));
        }

        [Fact]
        public void CubeCombinationEngine_GeneratesLatticeMaterializesAndSlices()
        {
            var engine = new CubeCombinationEngine(new[] { "Region", "Category", "Quarter" });
            var cuboids = engine.GenerateCuboids();
            Assert.Equal(8, cuboids.Count);

            var edges = engine.BuildLatticeEdges(cuboids);
            Assert.Equal(12, edges.Count);

            var plan = engine.PlanMaterialization(SampleSalesRows());
            Assert.Equal(8, plan.Count);
            Assert.Null(plan[0].SourceCuboidId);

            var cells = engine.MaterializeSumCube(SampleSalesRows(), "Amount");
            var apex = cells.Single(c => c.Cuboid.IsApex);
            Assert.Equal(750.0, apex.SumValue);
            Assert.Equal(4L, apex.RowCount);

            var sliced = engine.SliceCube(cells, new Dictionary<string, object?> { ["Region"] = "East", ["Category"] = "Books" });
            Assert.Contains(sliced, c => c.SumValue == 250.0 && c.Cuboid.Degree == 2);
            Assert.Contains(sliced, c => c.SumValue == 100.0 && c.Cuboid.Degree == 3);
        }

        [Fact]
        public void CubeCombinationEngine_DegreeBoundsAndErrors()
        {
            var engine = new CubeCombinationEngine(new[] { "A", "B", "C" });
            var partial = engine.GenerateCuboids(minDegree: 1, maxDegree: 2);
            Assert.Equal(6, partial.Count);

            Assert.Throws<ArgumentOutOfRangeException>(() => engine.GenerateCuboids(minDegree: 4));
            Assert.Throws<ArgumentException>(() => new CubeCombinationEngine(new[] { "A", "a" }));
            Assert.Throws<InvalidOperationException>(() => new CubeCombinationEngine(new[] { "A", "B", "C" }, maxDimensions: 2));
        }

        [Fact]
        public void PivotColumnTransformer_PivotsWithTotalsAndAggregates()
        {
            var transformer = new PivotColumnTransformer();
            var options = new PivotOptions(
                RowKeyColumns: new[] { "Region", "Category" },
                PivotColumn: "Quarter",
                ValueColumn: "Amount",
                Aggregate: PivotAggregate.Sum,
                ExplicitPivotValues: new[] { "Q1", "Q2" },
                ColumnPrefix: "Amt_",
                DefaultValue: 0.0,
                IncludeRowTotal: true,
                RowTotalColumnName: "YearTotal");

            var result = transformer.Transform(SampleSalesRows(), options);
            Assert.Equal(new[] { "Region", "Category", "Amt_Q1", "Amt_Q2", "YearTotal" }, result.OutputColumns);
            Assert.Equal(3, result.Rows.Count);
            Assert.Equal(4, result.Statistics.PopulatedCells);
            Assert.Equal(2, result.Statistics.MissingCells);

            var eastBooks = result.Rows.Single(r => Equals(r["Region"], "East") && Equals(r["Category"], "Books"));
            Assert.Equal(100.0, eastBooks["Amt_Q1"]);
            Assert.Equal(150.0, eastBooks["Amt_Q2"]);
            Assert.Equal(250.0, eastBooks["YearTotal"]);
        }

        [Fact]
        public void PivotColumnTransformer_HandlesCollisionErrorsAndAutoDiscovery()
        {
            var transformer = new PivotColumnTransformer();
            var rows = new List<IReadOnlyDictionary<string, object?>>
            {
                new Dictionary<string, object?> { ["Id"] = 1, ["Metric"] = "A", ["Val"] = 10.0 },
                new Dictionary<string, object?> { ["Id"] = 1, ["Metric"] = "A", ["Val"] = 20.0 }
            };

            var auto = transformer.Transform(rows, new PivotOptions(new[] { "Id" }, "Metric", "Val", PivotAggregate.Average));
            Assert.Equal(15.0, auto.Rows[0]["A"]);
            Assert.Equal(1, auto.Statistics.CollidedSourceCells);

            Assert.Throws<InvalidOperationException>(() =>
                transformer.Transform(rows, new PivotOptions(new[] { "Id" }, "Metric", "Val", ExplicitPivotValues: new[] { "Id" })));
            Assert.Throws<ArgumentException>(() =>
                transformer.Transform(rows, new PivotOptions(Array.Empty<string>(), "Metric", "Val")));
        }

        [Fact]
        public void UnpivotRowNormalizer_NormalizesSingleAndMultiMeasureGroups()
        {
            var normalizer = new UnpivotRowNormalizer();
            var wide = new List<IReadOnlyDictionary<string, object?>>
            {
                new Dictionary<string, object?> { ["Region"] = "East", ["Q1"] = 100.0, ["Q2"] = null, ["Q3"] = 50.0 }
            };

            var excluded = normalizer.Normalize(wide, new UnpivotOptions(
                KeyColumns: new[] { "Region" },
                NameColumn: "Quarter",
                ValueColumns: new[] { "Amount" },
                IncludeNulls: false));
            Assert.Equal(2, excluded.Rows.Count);
            Assert.Equal(1, excluded.Statistics.NullEntriesSkipped);

            var included = normalizer.Normalize(wide, new UnpivotOptions(
                KeyColumns: new[] { "Region" },
                NameColumn: "Quarter",
                ValueColumns: new[] { "Amount" },
                IncludeNulls: true));
            Assert.Equal(3, included.Rows.Count);

            var multiWide = new List<IReadOnlyDictionary<string, object?>>
            {
                new Dictionary<string, object?> { ["Region"] = "East", ["Q1_Sales"] = 100.0, ["Q1_Cost"] = 60.0, ["Q2_Sales"] = 200.0, ["Q2_Cost"] = 110.0 }
            };
            var multi = normalizer.NormalizeGroups(
                multiWide,
                new[] { "Region" },
                "Period",
                new[] { "Sales", "Cost" },
                new[]
                {
                    new UnpivotColumnGroup("Q1", new[] { "Q1_Sales", "Q1_Cost" }),
                    new UnpivotColumnGroup("Q2", new[] { "Q2_Sales", "Q2_Cost" })
                });
            Assert.Equal(2, multi.Rows.Count);
            Assert.Equal(100.0, multi.Rows[0]["Sales"]);
            Assert.Equal(110.0, multi.Rows[1]["Cost"]);
        }

        [Fact]
        public void UnpivotRowNormalizer_ValidatesCollisionsAndMissingColumns()
        {
            var normalizer = new UnpivotRowNormalizer();
            var wide = new List<IReadOnlyDictionary<string, object?>>
            {
                new Dictionary<string, object?> { ["Region"] = "East", ["Q1"] = 10.0 }
            };

            Assert.Throws<KeyNotFoundException>(() =>
                normalizer.Normalize(wide, new UnpivotOptions(new[] { "Region" }, "Quarter", new[] { "Val" }, new[] { "Q2" }, StrictMissingColumns: true)));
            Assert.Throws<InvalidOperationException>(() =>
                normalizer.Normalize(wide, new UnpivotOptions(new[] { "Region" }, "Region", new[] { "Val" })));
            Assert.Throws<ArgumentException>(() =>
                normalizer.Normalize(wide, new UnpivotOptions(new[] { "Region" }, "Quarter", new[] { "V1", "V2" })));
        }
    }
}
