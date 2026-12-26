using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Catalog;
using Strata.Core.Catalog.MaterializedViews;
using Strata.Core.Engine;
using Strata.Core.Storage;
using Xunit;

namespace Strata.Core.Tests.Catalog.MaterializedViews;

public sealed class MaterializedViewsTests
{
    [Fact]
    public void DependencyGraphResolver_DeveOrdenarTopologicamenteEDetectarCiclos()
    {
        DependencyGraphResolver graph = new();
        graph.RegisterObject(new CatalogObjectId("public", "orders", CatalogObjectKind.Table));
        graph.RegisterObject(new CatalogObjectId("public", "customers", CatalogObjectKind.Table));
        graph.RegisterObject(new CatalogObjectId("public", "mv_daily", CatalogObjectKind.MaterializedView));
        graph.RegisterObject(new CatalogObjectId("public", "mv_monthly", CatalogObjectKind.MaterializedView));

        graph.AddDependency("public", "mv_daily", "public", "orders");
        graph.AddDependency("public", "mv_monthly", "public", "mv_daily");
        graph.AddDependency("public", "mv_monthly", "public", "customers");

        IReadOnlyList<CatalogObjectId> topo = graph.GetTopologicalOrder();
        List<string> names = topo.Select(x => x.ObjectName).ToList();
        Assert.Equal(4, names.Count);
        Assert.True(names.IndexOf("orders") < names.IndexOf("mv_daily"));
        Assert.True(names.IndexOf("mv_daily") < names.IndexOf("mv_monthly"));
        Assert.True(names.IndexOf("customers") < names.IndexOf("mv_monthly"));

        IReadOnlyList<CatalogObjectId> subgraph = graph.GetSubgraphRefreshOrder("public", "orders");
        Assert.Equal(new[] { "mv_daily", "mv_monthly" }, subgraph.Select(x => x.ObjectName).ToArray());

        Assert.True(graph.WouldIntroduceCycle("public", "orders", "public", "mv_monthly"));
        Assert.False(graph.WouldIntroduceCycle("public", "mv_monthly", "public", "orders"));

        StrataStorageException cycleEx = Assert.Throws<StrataStorageException>(() =>
            graph.AddDependency("public", "orders", "public", "mv_monthly"));
        Assert.Equal("ST2103", cycleEx.Code);

        StrataStorageException kindEx = Assert.Throws<StrataStorageException>(() =>
            graph.RegisterObject(new CatalogObjectId("public", "orders", CatalogObjectKind.View)));
        Assert.Equal("ST2101", kindEx.Code);

        Assert.True(graph.RemoveDependency("public", "mv_monthly", "public", "customers"));
        Assert.False(graph.RemoveDependency("public", "mv_monthly", "public", "customers"));
        graph.RemoveObject("public", "customers");
        Assert.False(graph.ContainsObject("public", "customers"));
    }

    [Fact]
    public void MaterializedViewRegistry_DeveGerenciarDefinicoesInvalidacaoESerializacao()
    {
        MaterializedViewRegistry registry = new();
        MaterializedViewColumn[] cols =
        {
            new("region", ColumnType.Text, IsNullable: false),
            new("total", ColumnType.Int, IsNullable: false)
        };

        MaterializedViewEntry baseMv = registry.Register(new MaterializedViewDefinition(
            "analytics",
            "mv_z_region_totals",
            "SELECT region, SUM(amount) FROM orders GROUP BY region",
            new[] { "public.orders" },
            cols,
            RefreshPolicy.Scheduled,
            TimeSpan.FromMinutes(15),
            WithData: false), nowEpochMs: 1_000);

        Assert.Equal(MaterializedViewState.Unpopulated, baseMv.State);

        registry.Register(new MaterializedViewDefinition(
            "analytics",
            "mv_a_executive_rollup",
            "SELECT region, total FROM analytics.mv_z_region_totals",
            new[] { "analytics.mv_z_region_totals" },
            cols,
            RefreshPolicy.OnDemand,
            WithData: true), nowEpochMs: 1_000);

        IReadOnlyList<string> staleAffected = registry.NotifySourceChanged("public", "orders", structuralChange: false);
        Assert.Equal(2, staleAffected.Count);
        Assert.Equal(MaterializedViewState.Stale, registry.GetOrThrow("analytics", "mv_a_executive_rollup").State);

        string json = registry.ExportJson();
        MaterializedViewRegistry restored = MaterializedViewRegistry.ImportJson(json);
        Assert.Equal(2, restored.Count);
        Assert.True(restored.DependencyGraph.TryGetObject("analytics", "mv_z_region_totals", out CatalogObjectId? zId));
        Assert.NotNull(zId);
        Assert.Equal(CatalogObjectKind.MaterializedView, zId.Kind);

        StrataStorageException restrictEx = Assert.Throws<StrataStorageException>(() =>
            restored.Unregister("analytics", "mv_z_region_totals", cascade: false));
        Assert.Equal("ST2206", restrictEx.Code);

        IReadOnlyList<string> invalidated = restored.NotifySourceChanged("public", "orders", structuralChange: true, "Coluna removida");
        Assert.Equal(2, invalidated.Count);
        Assert.Equal(MaterializedViewState.Invalid, restored.GetOrThrow("analytics", "mv_a_executive_rollup").State);

        restored.Unregister("analytics", "mv_z_region_totals", cascade: true);
        Assert.Equal(0, restored.Count);

        StrataStorageException badPolicy = Assert.Throws<StrataStorageException>(() =>
            registry.Register(new MaterializedViewDefinition(
                "analytics",
                "mv_bad",
                "SELECT 1",
                new[] { "public.orders" },
                cols,
                RefreshPolicy.Scheduled,
                RefreshInterval: null)));
        Assert.Equal("ST2203", badPolicy.Code);
    }

    [Fact]
    public void MaterializedViewRefresher_DeveExecutarRefreshConcorrenteIncrementalECascata()
    {
        long fakeClock = 10_000L;
        MaterializedViewRegistry registry = new();
        MaterializedViewColumn[] cols =
        {
            new("id", ColumnType.Int, IsNullable: false),
            new("label", ColumnType.Text, IsNullable: false)
        };

        registry.Register(new MaterializedViewDefinition(
            "public",
            "mv_stage1",
            "SELECT id, label FROM raw_items",
            new[] { "raw_items" },
            cols,
            RefreshPolicy.Scheduled,
            TimeSpan.FromSeconds(30),
            WithData: false));
        registry.Register(new MaterializedViewDefinition(
            "public",
            "mv_stage2",
            "SELECT id, label FROM mv_stage1",
            new[] { "mv_stage1" },
            cols,
            RefreshPolicy.OnDemand,
            WithData: false));

        MaterializedViewRefresher refresher = new(registry, () => fakeClock += 25);

        StrataStorageException unpopEx = Assert.Throws<StrataStorageException>(() =>
            refresher.ReadSnapshot("public", "mv_stage1"));
        Assert.Equal("ST2301", unpopEx.Code);

        RefreshExecutionReport initial = refresher.RefreshView("public", "mv_stage1", () => new[]
        {
            new MaterializedRow("1", new[] { DbValue.FromInt(1), DbValue.FromText("Alpha") }),
            new MaterializedRow("2", new[] { DbValue.FromInt(2), DbValue.FromText("Beta") })
        }, RefreshMode.ConcurrentDiff);
        Assert.False(initial.SkippedBecauseFresh);
        Assert.Equal(2, initial.Delta.InsertedRows);

        RefreshExecutionReport skipped = refresher.RefreshView("public", "mv_stage1", () => Array.Empty<MaterializedRow>());
        Assert.True(skipped.SkippedBecauseFresh);

        registry.MarkStale("public", "mv_stage1", "Novas linhas em raw_items");
        RefreshExecutionReport diffReport = refresher.RefreshView("public", "mv_stage1", () => new[]
        {
            new MaterializedRow("1", new[] { DbValue.FromInt(1), DbValue.FromText("Alpha") }),
            new MaterializedRow("2", new[] { DbValue.FromInt(2), DbValue.FromText("Beta-v2") }),
            new MaterializedRow("3", new[] { DbValue.FromInt(3), DbValue.FromText("Gamma") })
        }, RefreshMode.ConcurrentDiff);
        Assert.Equal(1, diffReport.Delta.InsertedRows);
        Assert.Equal(1, diffReport.Delta.UpdatedRows);
        Assert.Equal(0, diffReport.Delta.DeletedRows);
        Assert.Equal(1, diffReport.Delta.UnchangedRows);

        RefreshExecutionReport deltaReport = refresher.ApplyIncrementalDelta(
            "public",
            "mv_stage1",
            new[] { new MaterializedRow("4", new[] { DbValue.FromInt(4), DbValue.FromText("Delta") }) },
            new[] { "1" });
        Assert.Equal(1, deltaReport.Delta.InsertedRows);
        Assert.Equal(1, deltaReport.Delta.DeletedRows);
        Assert.Equal(3L, deltaReport.ResultingRowCount);

        IReadOnlyList<RefreshExecutionReport> cascadeReports = refresher.RefreshCascadeFromSource(
            "public",
            "raw_items",
            entry => entry.Definition.ViewName == "mv_stage1"
                ? refresher.ReadSnapshot("public", "mv_stage1")
                : refresher.ReadSnapshot("public", "mv_stage1").Select(r => new MaterializedRow(r.RowKey, r.Values)).ToList(),
            RefreshMode.Complete,
            forceIfFresh: true);
        Assert.Equal(2, cascadeReports.Count);
        Assert.Equal("public.mv_stage1", cascadeReports[0].QualifiedName);
        Assert.Equal("public.mv_stage2", cascadeReports[1].QualifiedName);
        Assert.Equal(3, refresher.ReadSnapshot("public", "mv_stage2").Count);

        StrataStorageException dupKeyEx = Assert.Throws<StrataStorageException>(() =>
            refresher.RefreshView("public", "mv_stage1", () => new[]
            {
                new MaterializedRow("dup", new[] { DbValue.FromInt(1), DbValue.FromText("A") }),
                new MaterializedRow("dup", new[] { DbValue.FromInt(2), DbValue.FromText("B") })
            }, RefreshMode.ConcurrentDiff, forceIfFresh: true));
        Assert.Equal("ST2305", dupKeyEx.Code);

        StrataStorageException reentrantEx = Assert.Throws<StrataStorageException>(() =>
            refresher.RefreshView("public", "mv_stage1", () =>
            {
                Assert.True(refresher.IsRefreshing("public", "mv_stage1"));
                return refresher.RefreshView("public", "mv_stage1", () => Array.Empty<MaterializedRow>(), RefreshMode.Complete, forceIfFresh: true).SkippedBecauseFresh
                    ? Array.Empty<MaterializedRow>()
                    : Array.Empty<MaterializedRow>();
            }, RefreshMode.Complete, forceIfFresh: true));
        Assert.Equal("ST2303", reentrantEx.Code);
        Assert.False(refresher.IsRefreshing("public", "mv_stage1"));
    }

    [Fact]
    public void CascadeDropPlanner_DevePlanejarRestrictCascadeEProtecoes()
    {
        MaterializedViewRegistry registry = new();
        MaterializedViewColumn[] cols = { new("id", ColumnType.Int, IsNullable: false) };
        registry.Register(new MaterializedViewDefinition("public", "mv_l1", "SELECT id FROM base_tbl", new[] { "base_tbl" }, cols));
        registry.Register(new MaterializedViewDefinition("public", "mv_l2", "SELECT id FROM mv_l1", new[] { "mv_l1" }, cols));

        CascadeDropPlanner planner = new(registry.DependencyGraph, registry);
        DropImpactSummary impact = planner.GetImpactSummary("public", "base_tbl");
        Assert.Equal(3, impact.TotalObjectsAffected);
        Assert.Equal(2, impact.CountsByKind[CatalogObjectKind.MaterializedView]);

        DropPlan restrictPlan = planner.BuildPlan("public", "base_tbl", DropBehavior.Restrict);
        Assert.False(restrictPlan.CanExecute);
        Assert.Single(restrictPlan.BlockingObjects);
        Assert.Contains("[BLOQUEIO]", CascadeDropPlanner.FormatPlan(restrictPlan));

        StrataStorageException restrictErr = Assert.Throws<StrataStorageException>(() =>
            planner.BuildExecutablePlanOrThrow("public", "base_tbl", DropBehavior.Restrict));
        Assert.Equal("ST2402", restrictErr.Code);

        planner.ProtectObject("public", "mv_l2", "Relatório regulatório travado");
        StrataStorageException protErr = Assert.Throws<StrataStorageException>(() =>
            planner.BuildExecutablePlanOrThrow("public", "base_tbl", DropBehavior.Cascade));
        Assert.Equal("ST2403", protErr.Code);
        Assert.True(planner.UnprotectObject("public", "mv_l2"));

        DropPlan cascadePlan = planner.BuildExecutablePlanOrThrow("public", "base_tbl", DropBehavior.Cascade);
        Assert.True(cascadePlan.CanExecute);
        Assert.Equal(3, cascadePlan.Steps.Count);
        Assert.Equal("mv_l2", cascadePlan.Steps[0].Target.ObjectName);
        Assert.Equal("mv_l1", cascadePlan.Steps[1].Target.ObjectName);
        Assert.Equal("base_tbl", cascadePlan.Steps[2].Target.ObjectName);

        IReadOnlyList<CatalogObjectId> dropped = planner.ExecutePlan(cascadePlan);
        Assert.Equal(3, dropped.Count);
        Assert.Equal(0, registry.Count);
        Assert.Equal(0, registry.DependencyGraph.ObjectCount);
    }

    [Fact]
    public void SchemaMigrationHistory_DeveValidarChecksumsDependenciasReversaoEDrift()
    {
        SchemaMigrationHistory history = new();
        MigrationScript m1 = new("V001_init", 1, "Tabela base", "CREATE TABLE orders (id INT PRIMARY KEY);\r\n");
        MigrationScript m2 = new("V002_mv", 2, "MV diária", "CREATE MATERIALIZED VIEW mv_orders AS SELECT id FROM orders;", DependsOn: new[] { "V001_init" });
        MigrationScript m3 = new("V003_idx", 3, "Índice", "CREATE INDEX idx_mv ON mv_orders(id);", DependsOn: new[] { "V002_mv" });

        Assert.Equal(
            SchemaMigrationHistory.ComputeScriptChecksum("CREATE TABLE orders (id INT PRIMARY KEY);\n"),
            SchemaMigrationHistory.ComputeScriptChecksum(m1.UpSql));

        history.RecordApplied(m1, appliedEpochMs: 100, durationMs: 5, executedBy: "ci");
        IReadOnlyList<MigrationScript> pendingOrder = history.OrderPendingMigrations(new[] { m3, m1, m2 });
        Assert.Equal(new[] { "V002_mv", "V003_idx" }, pendingOrder.Select(s => s.MigrationId).ToArray());

        history.RecordApplied(m2, appliedEpochMs: 200, durationMs: 8);
        history.RecordFailure(m3, attemptEpochMs: 250, durationMs: 3, "Erro de sintaxe simulado");
        Assert.Equal(2, history.ActiveCount);
        Assert.Equal(3, history.AuditLogCount);

        StrataStorageException rbBlocked = Assert.Throws<StrataStorageException>(() =>
            history.RecordRollback("V001_init", rolledBackEpochMs: 300));
        Assert.Equal("ST2506", rbBlocked.Code);

        history.RecordRollback("V002_mv", rolledBackEpochMs: 310);
        Assert.Equal(1L, history.CurrentVersion);
        history.RecordApplied(m2, appliedEpochMs: 320, durationMs: 6);
        Assert.Equal(2L, history.CurrentVersion);

        MigrationScript tamperedM1 = m1 with { UpSql = "CREATE TABLE orders (id INT PRIMARY KEY, extra TEXT);" };
        MigrationVerificationReport report = history.VerifyIntegrity(new[] { tamperedM1, m2, m3 });
        Assert.False(report.IsClean);
        Assert.Single(report.DriftItems);
        Assert.Equal("V001_init", report.DriftItems[0].MigrationId);
        Assert.Single(report.PendingScriptIds);

        SchemaMigrationHistory rehydrated = SchemaMigrationHistory.ImportJson(history.ExportJson());
        Assert.Equal(2, rehydrated.ActiveCount);
        Assert.Equal(history.AuditLogCount, rehydrated.AuditLogCount);
        Assert.True(rehydrated.TryGetActive("V002_mv", out MigrationRecord? rec2));
        Assert.NotNull(rec2);
        Assert.Equal(MigrationStatus.Applied, rec2.Status);

        MigrationScript cycleA = new("C1", 10, "A", "SELECT 1;", DependsOn: new[] { "C2" });
        MigrationScript cycleB = new("C2", 11, "B", "SELECT 2;", DependsOn: new[] { "C1" });
        StrataStorageException cycleErr = Assert.Throws<StrataStorageException>(() =>
            history.OrderPendingMigrations(new[] { cycleA, cycleB }));
        Assert.Equal("ST2507", cycleErr.Code);
    }
}
