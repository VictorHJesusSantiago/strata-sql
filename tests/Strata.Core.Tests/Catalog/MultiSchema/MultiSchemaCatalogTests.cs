using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Catalog;
using Strata.Core.Catalog.MultiSchema;
using Strata.Core.Engine;
using Strata.Core.Storage;
using Xunit;

namespace Strata.Core.Tests.Catalog.MultiSchema;

public sealed class MultiSchemaCatalogTests
{
    [Fact]
    public void MultiSchemaRegistry_CreateSearchPathMoveAndDrop_ShouldResolveAndProtectSchemas()
    {
        MultiSchemaRegistry registry = new();
        Assert.True(registry.SchemaExists("sys"));
        Assert.True(registry.SchemaExists("public"));

        registry.CreateSchema("analytics", owner: "bi_admin");
        SchemaMetadata same = registry.CreateSchema("analytics", ifNotExists: true);
        Assert.Equal("bi_admin", same.Owner);
        Assert.Equal("ST2001", Assert.Throws<StrataStorageException>(() => registry.CreateSchema("analytics")).Code);
        Assert.Equal("ST2005", Assert.Throws<StrataStorageException>(() => registry.CreateSchema("1invalid")).Code);

        registry.RegisterObject("public", "orders", SchemaObjectKind.Table);
        registry.RegisterObject("analytics", "orders", SchemaObjectKind.View);
        registry.RegisterObject("analytics", "seq_id", SchemaObjectKind.Sequence);

        registry.SetSearchPath(new[] { "analytics", "public" });
        CatalogObjectEntry shadow = registry.ResolveOrThrow("orders");
        Assert.Equal("analytics.orders", shadow.QualifiedName.FullName);
        Assert.Equal(SchemaObjectKind.View, shadow.Kind);

        CatalogObjectEntry explicitPublic = registry.ResolveOrThrow("public.orders", SchemaObjectKind.Table);
        Assert.Equal("public.orders", explicitPublic.QualifiedName.FullName);
        Assert.Equal("ST2007", Assert.Throws<StrataStorageException>(() => registry.ResolveOrThrow("orders", SchemaObjectKind.Table)).Code);

        CatalogObjectEntry moved = registry.MoveObject("analytics", "seq_id", "public");
        Assert.Equal("public.seq_id", moved.QualifiedName.FullName);

        Assert.Equal("ST2002", Assert.Throws<StrataStorageException>(() => registry.DropSchema("sys", cascade: true)).Code);
        Assert.Equal("ST2004", Assert.Throws<StrataStorageException>(() => registry.DropSchema("analytics", cascade: false)).Code);

        int dropped = registry.DropSchema("analytics", cascade: true);
        Assert.Equal(1, dropped);
        Assert.False(registry.SchemaExists("analytics"));
        Assert.Equal(new[] { "public" }, registry.SearchPath);
    }

    [Fact]
    public void MultiSchemaRegistry_EdgeCases_ShouldValidatePathsIdentifiersAndListing()
    {
        MultiSchemaRegistry registry = new();
        registry.CreateSchema("reporting");
        registry.RegisterObject("reporting", "daily_kpis", SchemaObjectKind.MaterializedView);
        registry.RegisterObject("public", "calc_tax", SchemaObjectKind.Function);

        Assert.Equal("ST2009", Assert.Throws<StrataStorageException>(() => registry.SetSearchPath(Array.Empty<string>())).Code);
        Assert.Equal("ST2003", Assert.Throws<StrataStorageException>(() => registry.SetSearchPath(new[] { "ghost" })).Code);
        Assert.Equal("ST2005", Assert.Throws<StrataStorageException>(() => registry.ParseIdentifier("a.b.c")).Code);
        Assert.Equal("ST2008", Assert.Throws<StrataStorageException>(() => registry.ResolveOrThrow("missing_obj")).Code);
        Assert.Equal(0, registry.DropSchema("nonexistent", ifExists: true));

        IReadOnlyList<CatalogObjectEntry> mvOnly = registry.ListObjects(kind: SchemaObjectKind.MaterializedView);
        Assert.Single(mvOnly);
        Assert.Equal("reporting.daily_kpis", mvOnly[0].QualifiedName.FullName);

        Assert.True(registry.UnregisterObject("reporting", "daily_kpis"));
        Assert.False(registry.TryResolveObject("reporting.daily_kpis", out _));
        Assert.Equal(3, registry.ListSchemas().Count);
    }

    [Fact]
    public void ViewDefinitionManager_DependencyExtractionCyclesAndExpansion_ShouldWorkCorrectly()
    {
        ViewDefinitionManager views = new();
        views.CreateOrReplaceView("v_active_users", "SELECT id, name FROM public.users WHERE name <> 'from ignored_tbl'");
        views.CreateOrReplaceView("v_user_orders", "SELECT u.id, o.total FROM v_active_users u JOIN orders o ON u.id = o.user_id");

        ViewDefinition active = views.GetViewOrThrow("v_active_users");
        Assert.Equal(new[] { "public.users" }, active.Dependencies);

        ViewDefinition joined = views.GetViewOrThrow("v_user_orders");
        Assert.Equal(new[] { "v_active_users", "orders" }, joined.Dependencies);

        Assert.Equal("ST2012", Assert.Throws<StrataStorageException>(() =>
            views.CreateOrReplaceView("v_active_users", "SELECT * FROM v_user_orders", replace: true)).Code);
        Assert.Equal("ST2012", Assert.Throws<StrataStorageException>(() =>
            views.CreateOrReplaceView("v_self", "SELECT * FROM v_self")).Code);

        IReadOnlyList<string> topo = views.GetTopologicalOrder();
        Assert.Equal(new[] { "v_active_users", "v_user_orders" }, topo);

        string expanded = views.ExpandViewSql("v_user_orders");
        Assert.Contains("(SELECT id, name FROM public.users WHERE name <> 'from ignored_tbl') u", expanded);
        Assert.Equal("ST2015", Assert.Throws<StrataStorageException>(() => views.ExpandViewSql("v_user_orders", maxDepth: 0)).Code);
    }

    [Fact]
    public void ViewDefinitionManager_InvalidationRevalidationDropAndUpdatability_ShouldEnforceSemantics()
    {
        ViewDefinitionManager views = new();
        views.CreateOrReplaceView("v_base", "SELECT id, email FROM users WHERE active = 1");
        views.CreateOrReplaceView("v_upper", "SELECT id FROM v_base");
        views.CreateOrReplaceView("v_summary", "SELECT DISTINCT email FROM users");
        views.CreateOrReplaceView("v_agg", "SELECT COUNT(*) FROM users");
        views.CreateOrReplaceView("v_derived", "SELECT id FROM (SELECT id FROM users) sub");

        Assert.True(views.CheckUpdatability("v_base").IsUpdatable);
        Assert.True(views.CheckUpdatability("v_upper").IsUpdatable);
        Assert.False(views.CheckUpdatability("v_summary").IsUpdatable);
        Assert.False(views.CheckUpdatability("v_agg").IsUpdatable);
        Assert.False(views.CheckUpdatability("v_derived").IsUpdatable);

        IReadOnlyList<string> invalidated = views.InvalidateDependents("users");
        Assert.Contains("v_base", invalidated);
        Assert.Contains("v_upper", invalidated);
        Assert.Equal(ViewStatus.Invalid, views.GetViewOrThrow("v_upper").Status);
        Assert.Equal("ST2016", Assert.Throws<StrataStorageException>(() => views.ExpandViewSql("v_upper")).Code);

        Assert.False(views.RevalidateView("v_upper", _ => false));
        Assert.True(views.RevalidateView("v_upper", rel => string.Equals(rel, "users", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(ViewStatus.Valid, views.GetViewOrThrow("v_upper").Status);

        Assert.Equal("ST2014", Assert.Throws<StrataStorageException>(() => views.DropView("v_base", cascade: false)).Code);
        IReadOnlyList<string> dropped = views.DropView("v_base", cascade: true);
        Assert.Equal(new[] { "v_upper", "v_base" }, dropped);
        Assert.Equal(3, views.ViewCount);
    }

    [Fact]
    public void SequenceGeneratorEngine_CacheCycleDescendingAndSessions_ShouldGenerateAccurately()
    {
        SequenceGeneratorEngine seq = new();
        seq.CreateSequence("inv_seq", startWith: 1, incrementBy: 2, minValue: 1, maxValue: 5, cycle: false, cacheSize: 2);

        Assert.Equal("ST2024", Assert.Throws<StrataStorageException>(() => seq.CurrVal("inv_seq", "s1")).Code);
        Assert.Equal(1L, seq.NextVal("inv_seq", "s1"));
        Assert.Equal(3L, seq.GetSnapshot("inv_seq").PersistedHighWaterMark);
        Assert.Equal(3L, seq.NextVal("inv_seq", "s2"));
        Assert.Equal(1L, seq.CurrVal("inv_seq", "s1"));
        Assert.Equal(3L, seq.CurrVal("inv_seq", "s2"));
        Assert.Equal(5L, seq.NextVal("inv_seq", "s1"));

        Assert.True(seq.GetSnapshot("inv_seq").IsExhausted);
        Assert.Equal("ST2025", Assert.Throws<StrataStorageException>(() => seq.NextVal("inv_seq", "s1")).Code);

        seq.CreateSequence("desc_cycle", startWith: 10, incrementBy: -4, minValue: 2, maxValue: 10, cycle: true, cacheSize: 3);
        Assert.Equal(10L, seq.NextVal("desc_cycle"));
        Assert.Equal(6L, seq.NextVal("desc_cycle"));
        Assert.Equal(2L, seq.NextVal("desc_cycle"));
        Assert.Equal(10L, seq.NextVal("desc_cycle"));
    }

    [Fact]
    public void SequenceGeneratorEngine_SetValAlterReserveAndOverflowGuard_ShouldBehaveCorrectly()
    {
        SequenceGeneratorEngine seq = new();
        seq.CreateSequence("ord_seq", startWith: 1, incrementBy: 1, minValue: 1, maxValue: 10, cycle: false, cacheSize: 4);

        seq.SetVal("ord_seq", 7, isCalled: false);
        Assert.Equal(7L, seq.NextVal("ord_seq"));
        seq.SetVal("ord_seq", 8, isCalled: true, sessionId: "sA");
        Assert.Equal(8L, seq.CurrVal("ord_seq", "sA"));
        Assert.Equal(9L, seq.NextVal("ord_seq"));

        Assert.Equal("ST2025", Assert.Throws<StrataStorageException>(() => seq.ReserveBatch("ord_seq", 2)).Code);
        IReadOnlyList<long> lastOne = seq.ReserveBatch("ord_seq", 1);
        Assert.Equal(new[] { 10L }, lastOne);

        seq.AlterSequence("ord_seq", incrementBy: 5, minValue: 1, maxValue: 50, cacheSize: 2, restartWith: 5);
        Assert.Equal(new[] { 5L, 10L, 15L }, seq.ReserveBatch("ord_seq", 3));

        seq.CreateSequence("edge_max", startWith: long.MaxValue - 2, incrementBy: 5, minValue: 1, maxValue: long.MaxValue, cycle: false);
        Assert.Equal(long.MaxValue - 2, seq.NextVal("edge_max"));
        Assert.Equal("ST2025", Assert.Throws<StrataStorageException>(() => seq.NextVal("edge_max")).Code);
        Assert.Equal("ST2026", Assert.Throws<StrataStorageException>(() => seq.SetVal("ord_seq", 999)).Code);
    }

    [Fact]
    public void SynonymResolver_PrecedenceMultiHopCyclesAndAudits_ShouldResolveDeterministically()
    {
        SynonymResolver resolver = new();
        resolver.CreateSynonym("orders", "sales.orders_v2", isPublic: true);
        resolver.CreateSynonym("orders", "app.local_orders", schemaName: "app", isPublic: false);
        resolver.CreateSynonym("s1", "s2", schemaName: "app");
        resolver.CreateSynonym("s2", "hr.s3", schemaName: "app");
        resolver.CreateSynonym("s3", "core.employees", schemaName: "hr");

        SynonymResolutionResult privMatch = resolver.Resolve("orders", new[] { "app", "public" });
        Assert.Equal("app.local_orders", privMatch.ResolvedTarget);
        Assert.False(privMatch.MatchedPublicSynonym);

        SynonymResolutionResult pubMatch = resolver.Resolve("orders", new[] { "public" });
        Assert.Equal("sales.orders_v2", pubMatch.ResolvedTarget);
        Assert.True(pubMatch.MatchedPublicSynonym);

        SynonymResolutionResult chained = resolver.Resolve("s1", new[] { "app" });
        Assert.Equal("core.employees", chained.ResolvedTarget);
        Assert.Equal(3, chained.HopCount);
        Assert.Equal(new[] { "s1", "s2", "hr.s3", "core.employees" }, chained.ResolutionChain);

        resolver.CreateSynonym("cyc_a", "app.cyc_b", schemaName: "app");
        resolver.CreateSynonym("cyc_b", "app.cyc_a", schemaName: "app");
        Assert.Equal("ST2032", Assert.Throws<StrataStorageException>(() => resolver.Resolve("app.cyc_a")).Code);
        Assert.Equal("ST2033", Assert.Throws<StrataStorageException>(() => resolver.Resolve("s1", new[] { "app" }, maxHops: 2)).Code);

        IReadOnlyList<DanglingSynonymReport> dangling = resolver.FindDanglingSynonyms(
            t => string.Equals(t, "core.employees", StringComparison.OrdinalIgnoreCase),
            new[] { "app" });
        Assert.Contains(dangling, r => r.SynonymKey == "PUBLIC.orders" && r.TargetName == "sales.orders_v2");
        Assert.DoesNotContain(dangling, r => r.SynonymKey == "app.s1");

        IReadOnlyList<SynonymDefinition> pointing = resolver.FindSynonymsPointingTo("core.employees", transitive: true, new[] { "app" });
        Assert.Equal(3, pointing.Count);
        Assert.True(resolver.DropSynonym("cyc_b", schemaName: "app"));
    }

    [Fact]
    public void DefaultValueEvaluator_ValidationExpressionsSequencesAndMaterialization_ShouldBehaveCorrectly()
    {
        SequenceGeneratorEngine sequences = new();
        sequences.CreateSequence("sales.ord_seq", startWith: 100, incrementBy: 10);

        DefaultValueEvaluator evaluator = new();
        ColumnDefinition idCol = new("id", ColumnType.Int, IsPrimaryKey: true, IsNullable: false);
        ColumnDefinition codeCol = new("code", ColumnType.Text, IsNullable: false);
        ColumnDefinition rateCol = new("rate", ColumnType.Real, IsNullable: false);
        ColumnDefinition tsCol = new("created_at", ColumnType.Text, IsNullable: false);
        ColumnDefinition noteCol = new("note", ColumnType.Text, IsNullable: true);
        ColumnDefinition reqCol = new("tenant", ColumnType.Text, IsNullable: false);

        Assert.Equal("ST2042", Assert.Throws<StrataStorageException>(() => evaluator.RegisterDefault("orders", idCol, "'not_int'")).Code);
        Assert.Equal("ST2043", Assert.Throws<StrataStorageException>(() => evaluator.RegisterDefault("orders", codeCol, "NULL")).Code);

        evaluator.RegisterDefault("orders", idCol, "NEXTVAL('sales.ord_seq')");
        evaluator.RegisterDefault("orders", codeCol, "'ORD-' || UPPER('vip') || '-' || LENGTH('abc')");
        evaluator.RegisterDefault("orders", rateCol, "10 + 5 * 2");
        evaluator.RegisterDefault("orders", tsCol, "COALESCE(NULL, CURRENT_DATE)");

        DateTimeOffset fixedNow = new(2026, 12, 21, 10, 30, 0, TimeSpan.Zero);
        DefaultEvaluationContext ctx = new("alice", fixedNow, sequences, () => Guid.Parse("11111111-2222-3333-4444-555555555555"));

        IReadOnlyList<ColumnDefinition> cols = new[] { idCol, codeCol, rateCol, tsCol, noteCol, reqCol };
        Assert.Equal("ST2044", Assert.Throws<StrataStorageException>(() =>
            evaluator.MaterializeRowDefaults("orders", cols, new Dictionary<string, DbValue>(), ctx)).Code);

        Dictionary<string, DbValue> explicitVals = new() { ["TENANT"] = DbValue.FromText("acme") };
        IReadOnlyList<DbValue> row = evaluator.MaterializeRowDefaults("orders", cols, explicitVals, ctx);
        Assert.Equal(100L, row[0].IntValue);
        Assert.Equal("ORD-VIP-3", row[1].TextValue);
        Assert.Equal(ColumnType.Real, row[2].Type);
        Assert.Equal(20.0, row[2].RealValue);
        Assert.Equal("2026-12-21", row[3].TextValue);
        Assert.True(row[4].IsNull);
        Assert.Equal("acme", row[5].TextValue);

        DbValue escaped = evaluator.EvaluateExpression("'it''s ok'", ColumnType.Text, isNullable: false, ctx);
        Assert.Equal("it's ok", escaped.TextValue);
        DbValue uuid = evaluator.EvaluateExpression("UUID()", ColumnType.Text, isNullable: false, ctx);
        Assert.Equal("11111111-2222-3333-4444-555555555555", uuid.TextValue);
    }
}
