using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Xml.Linq;
using Strata.Cli.Exporters;
using Xunit;

namespace Strata.Core.Tests.Cli.Exporters
{
    public sealed class VisualExportersTests
    {
        [Fact]
        public void SqlPlanMermaidExporter_ExportsFlowchartWithShapesAndBottlenecks()
        {
            var plan = new MermaidPlanNode(
                "n1",
                "Hash Join",
                EstimatedCost: 40.0,
                EstimatedRows: 1000,
                ActualRows: 980,
                ActualTimeMs: 12.5,
                Detail: "a.id = b.id",
                Children:
                [
                    new MermaidPlanNode("n2", "Seq Scan", 50.0, 5000, 4900, 20.1, "orders"),
                    new MermaidPlanNode("n3", "Sort", 10.0, 500, Detail: "created_at DESC")
                ]);

            var exporter = new SqlPlanMermaidExporter();
            var output = exporter.Export(plan, new MermaidExportOptions(Direction: "LR", WrapInFence: true));

            Assert.StartsWith("```mermaid", output);
            Assert.Contains("flowchart LR", output);
            Assert.Contains("classDef bottleneck", output);
            Assert.Contains("{{", output);
            Assert.Contains("[(", output);
            Assert.Contains("[[", output);
            Assert.Contains("est=5000 / act=4900", output);
            Assert.Contains("class n1,n2 bottleneck;", output);
            Assert.EndsWith("```", output);
        }

        [Fact]
        public void SqlPlanMermaidExporter_RejectsInvalidDirectionAndDuplicateIds()
        {
            var exporter = new SqlPlanMermaidExporter();
            var single = new MermaidPlanNode("1a", "Index Scan", 10.0, 50);

            Assert.Throws<ArgumentException>(() =>
                exporter.Export(single, new MermaidExportOptions(Direction: "DIAG")));

            var duplicate = new MermaidPlanNode("dup", "Join", 5.0, 10, Children:
            [
                new MermaidPlanNode("dup", "Scan", 5.0, 10)
            ]);

            Assert.Throws<InvalidOperationException>(() => exporter.Export(duplicate));
            Assert.Equal("n1a", SqlPlanMermaidExporter.SanitizeId("1a"));
            Assert.Contains("&quot;", SqlPlanMermaidExporter.EscapeLabel("a\"b|<c>\n"));
        }

        [Fact]
        public void SqlPlanJsonVisualizer_ExportsValidJsonWithSummaryAndFlatten()
        {
            var plan = new JsonPlanNode(
                "root",
                "Aggregate",
                EstimatedCost: 25.0,
                EstimatedRows: 10,
                ActualRows: 20,
                ActualTimeMs: 4.0,
                Properties: new Dictionary<string, string> { ["groupBy"] = "region" },
                Children:
                [
                    new JsonPlanNode("scan1", "Seq Scan", 75.0, 1000, 1000, 18.0)
                ]);

            var visualizer = new SqlPlanJsonVisualizer();
            var json = visualizer.ExportToJson(plan);
            using var doc = JsonDocument.Parse(json);

            var summary = doc.RootElement.GetProperty("summary");
            Assert.Equal(2, summary.GetProperty("totalNodes").GetInt32());
            Assert.Equal("scan1", summary.GetProperty("highestCostNodeId").GetString());
            Assert.Equal("scan1", summary.GetProperty("slowestNodeId").GetString());
            Assert.Equal(2.0, summary.GetProperty("maxRowEstimationErrorRatio").GetDouble());

            var flat = visualizer.Flatten(plan);
            Assert.Equal(2, flat.Count);
            Assert.Null(flat[0].ParentId);
            Assert.Equal("root", flat[1].ParentId);
            Assert.Equal(75.0, flat[1].CostSharePercent);
        }

        [Fact]
        public void SqlPlanJsonVisualizer_EnforcesMaxDepthAndNonNegativeMetrics()
        {
            var visualizer = new SqlPlanJsonVisualizer();
            var deep = new JsonPlanNode("a", "Join", 1.0, 1, Children:
            [
                new JsonPlanNode("b", "Scan", 1.0, 1)
            ]);

            Assert.Throws<InvalidOperationException>(() => visualizer.ComputeMetrics(deep, maxDepth: 1));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                visualizer.ComputeMetrics(new JsonPlanNode("bad", "Scan", -1.0, 10)));
        }

        [Fact]
        public void SchemaErdDotGenerator_GeneratesClustersOrphansAndCrowFeet()
        {
            var tables = new[]
            {
                new ErdTable("users", "auth", [
                    new ErdColumn("id", "INT", IsPrimaryKey: true, IsNullable: false),
                    new ErdColumn("email", "TEXT", IsUnique: true, IsNullable: false)
                ]),
                new ErdTable("orders", "sales", [
                    new ErdColumn("id", "INT", IsPrimaryKey: true, IsNullable: false),
                    new ErdColumn("user_id", "INT", IsForeignKey: true, IsNullable: false)
                ]),
                new ErdTable("audit_log", "ops", [
                    new ErdColumn("id", "BIGINT", IsPrimaryKey: true, IsNullable: false)
                ])
            };

            var relationships = new[]
            {
                new ErdRelationship("sales.orders", "user_id", "auth.users", "id", "N:1", IsIdentifying: false, Label: "placed_by")
            };

            var generator = new SchemaErdDotGenerator();
            var dot = generator.Generate(tables, relationships);

            Assert.Contains("subgraph cluster_", dot);
            Assert.Contains("label=\"auth\"", dot);
            Assert.Contains("arrowtail=crow, arrowhead=tee", dot);
            Assert.Contains("style=dashed", dot);
            Assert.Contains("#fff3e0", dot);

            var orphans = generator.FindOrphanTables(tables, relationships);
            Assert.Single(orphans);
            Assert.Contains("ops.audit_log", orphans);
        }

        [Fact]
        public void SchemaErdDotGenerator_RejectsDanglingRelationshipColumn()
        {
            var tables = new[]
            {
                new ErdTable("orders", null, [new ErdColumn("id", "INT", IsPrimaryKey: true)])
            };
            var badRel = new[]
            {
                new ErdRelationship("orders", "missing_col", "orders", "id")
            };

            var generator = new SchemaErdDotGenerator();
            Assert.Throws<InvalidOperationException>(() => generator.Generate(tables, badRel));
            Assert.Throws<ArgumentException>(() => generator.Generate([], []));
        }

        [Fact]
        public void TableProfileMarkdownReport_RendersStatsTopValuesAndFindings()
        {
            var profile = new TableProfileData(
                TableName: "events",
                Schema: "public",
                RowCount: 1000,
                SizeBytes: 2048,
                CapturedAt: new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero),
                Columns:
                [
                    new ColumnProfile("id", "BIGINT", 1000, 0, 1000, "1", "1000", 500.5, 288.7),
                    new ColumnProfile("status", "TEXT", 1000, 0, 2, "err", "ok",
                        TopValues: [new ColumnTopValue("ok", 900), new ColumnTopValue("err", 100)]),
                    new ColumnProfile("notes", "TEXT", 0, 1000, 0)
                ]);

            var reporter = new TableProfileMarkdownReport();
            var md = reporter.Generate(profile);

            Assert.Contains("# Table Profile: `public.events`", md);
            Assert.Contains("2.00 KB", md);
            Assert.Contains("## Top Values", md);
            Assert.Contains("Critical", md);
            Assert.Contains("Data skew detected", md);
            Assert.Contains("potential candidate key", md);
            Assert.Equal("1.50 KB", TableProfileMarkdownReport.FormatBytes(1536));
        }

        [Fact]
        public void StorageHeatmapRenderer_RendersAsciiAndValidSvg()
        {
            var cells = new[]
            {
                new StorageCell("orders", "sales", 800_000, 1_000_000, 100, 0.25),
                new StorageCell("archive", "history", 100_000, 1_000_000, 50, 0.85)
            };

            var renderer = new StorageHeatmapRenderer();
            var ascii = renderer.RenderAscii(cells, new HeatmapRenderOptions(Width: 64, UseUnicodeBlocks: false));
            Assert.Contains("Storage Heatmap", ascii);
            Assert.Contains("[sales]", ascii);
            Assert.Contains("[history]", ascii);
            Assert.Contains("Legend:", ascii);

            var svg = renderer.RenderSvg(cells, columns: 2, metric: HeatmapMetric.Fragmentation);
            var doc = XDocument.Parse(svg);
            Assert.Equal("svg", doc.Root?.Name.LocalName);
            Assert.Equal("#c62828", StorageHeatmapRenderer.InterpolateColorHex(1.0));
            Assert.Equal('#', StorageHeatmapRenderer.GetIntensityChar(0.75, useUnicode: false));
            Assert.Throws<ArgumentException>(() => renderer.RenderAscii([]));
        }
    }
}
