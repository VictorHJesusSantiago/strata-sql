using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Connectors.Fdw;
using Xunit;

namespace Strata.Core.Tests.Connectors.Fdw;

public sealed class FdwRegistryTests
{
    [Fact]
    public void ForeignServerCatalog_RegistersUpdatesAndFiltersServers()
    {
        ForeignServerCatalog catalog = new();
        ForeignServerDefinition pg = catalog.RegisterServer(
            "pg_analytics",
            ForeignWrapperType.Postgres,
            "postgresql://db.example.com:5432/warehouse",
            new Dictionary<string, string> { ["sslmode"] = "require", ["timeout"] = "10" });

        catalog.RegisterServer("csv_drop", ForeignWrapperType.Csv, "C:/data/orders.csv", isEnabled: false);
        Assert.Equal("pg_analytics", pg.Name);
        Assert.True(catalog.TryGetServer("PG_ANALYTICS", out ForeignServerDefinition? found));
        Assert.NotNull(found);
        Assert.Equal("require", found.Options["SSLMODE"]);

        Assert.Throws<InvalidOperationException>(() =>
            catalog.RegisterServer("pg_analytics", ForeignWrapperType.Postgres, "postgresql://other/db"));
        Assert.Throws<ArgumentException>(() =>
            catalog.RegisterServer("bad_http", ForeignWrapperType.HttpApi, "ftp://example.com/data"));
        Assert.Throws<ArgumentException>(() =>
            catalog.RegisterServer("bad_pg", ForeignWrapperType.Postgres, "https://example.com/db"));

        ForeignServerDefinition updated = catalog.UpdateServerOptions(
            "pg_analytics",
            new Dictionary<string, string> { ["timeout"] = "30", ["pool"] = "8" });
        Assert.Equal("30", updated.Options["timeout"]);
        Assert.Equal("require", updated.Options["sslmode"]);

        IReadOnlyList<ForeignServerDefinition> enabledOnly = catalog.ListServers(onlyEnabled: true);
        Assert.Single(enabledOnly);
        Assert.Single(catalog.ListServers(filterType: ForeignWrapperType.Csv));

        catalog.SetServerEnabled("csv_drop", true);
        Assert.Equal(2, catalog.ListServers(onlyEnabled: true).Count);
    }

    [Fact]
    public void ForeignServerCatalog_UserMappingsMergeAndCascadeOnRemove()
    {
        ForeignServerCatalog catalog = new();
        catalog.RegisterServer(
            "api_srv",
            ForeignWrapperType.HttpApi,
            "https://api.example.com/v1",
            new Dictionary<string, string> { ["timeout"] = "15", ["region"] = "us-east" });

        catalog.RegisterUserMapping(
            "api_srv",
            "etl_reader",
            new Dictionary<string, string> { ["api_key"] = "secret-123", ["timeout"] = "60" });

        IReadOnlyDictionary<string, string> effective = catalog.GetEffectiveOptions("api_srv", "ETL_READER");
        Assert.Equal("60", effective["timeout"]);
        Assert.Equal("us-east", effective["region"]);
        Assert.Equal("secret-123", effective["api_key"]);

        Assert.True(catalog.TryGetUserMapping("api_srv", "etl_reader", out UserMappingEntry? mapping));
        Assert.NotNull(mapping);
        Assert.True(catalog.RemoveServer("api_srv"));
        Assert.False(catalog.TryGetUserMapping("api_srv", "etl_reader", out _));
        Assert.Throws<KeyNotFoundException>(() => catalog.GetServer("api_srv"));
    }

    [Fact]
    public void ForeignTableSchemaMap_CoercesTypesValidatesRowsAndReverses()
    {
        ForeignTableSchemaMap map = CreateOrdersSchemaMap();

        Assert.Equal(new[] { "order_id", "total_amount", "is_paid" },
            map.TranslateProjection(["id", "amount", "paid"]));
        Assert.Throws<KeyNotFoundException>(() => map.TranslateProjection(["missing_col"]));

        Assert.Equal(42L, map.CoerceValue("id", "42"));
        Assert.Equal(19.95m, map.CoerceValue("amount", "19.95"));
        Assert.Equal(true, map.CoerceValue("paid", "yes"));
        Assert.Equal(new DateOnly(2026, 3, 15), map.CoerceValue("order_date", "2026-03-15"));
        Assert.Null(map.CoerceValue("note", "NULL"));
        Assert.Equal("guest", map.CoerceValue("tag", ""));
        Assert.Equal(new byte[] { 1, 2, 3 }, (byte[]?)map.CoerceValue("payload", Convert.ToBase64String(new byte[] { 1, 2, 3 })));
        Assert.Throws<FormatException>(() => map.CoerceValue("id", "NULL"));
        Assert.Throws<FormatException>(() => map.CoerceValue("amount", "not-a-number"));

        IReadOnlyList<string> errors = map.ValidateRow(new Dictionary<string, string?>
        {
            ["total_amount"] = "bad",
            ["is_paid"] = "true"
        });
        Assert.Equal(2, errors.Count);

        IReadOnlyDictionary<string, string?> remote = map.ToRemoteDictionary(new Dictionary<string, object?>
        {
            ["id"] = 7L,
            ["order_date"] = new DateOnly(2026, 12, 26),
            ["payload"] = new byte[] { 4, 5 }
        });
        Assert.Equal("7", remote["order_id"]);
        Assert.Equal("2026-12-26", remote["ord_dt"]);
        Assert.Equal(Convert.ToBase64String(new byte[] { 4, 5 }), remote["raw_blob"]);
    }

    [Fact]
    public void PushdownFilterTranslator_HandlesPostgresHttpAndCsvRules()
    {
        ForeignTableSchemaMap map = CreateOrdersSchemaMap();
        PushdownFilterTranslator translator = new();

        PushdownPredicate predicate = new LogicalPredicate(
            LogicalCombinator.And,
            [
                new ComparisonPredicate("amount", PushdownOperator.GreaterOrEqual, 100.5),
                new ComparisonPredicate("tag", PushdownOperator.In, null, ["vip", "o'brien"]),
                new ComparisonPredicate("unmapped", PushdownOperator.Equal, 1)
            ]);

        PushdownTranslationResult pgResult = translator.Translate(predicate, ForeignWrapperType.Postgres, map);
        Assert.Equal(2, pgResult.PushedPredicates.Count);
        Assert.Single(pgResult.ResidualPredicates);
        Assert.Contains("\"total_amount\" >= 100.5", pgResult.RemoteFilterExpression);
        Assert.Contains("'o''brien'", pgResult.RemoteFilterExpression);

        PushdownTranslationResult httpResult = translator.Translate(predicate, ForeignWrapperType.HttpApi, map);
        Assert.Equal("100.5", httpResult.QueryParameters["total_amount__gte"]);
        Assert.Equal("vip,o'brien", httpResult.QueryParameters["customer_tag__in"]);
        Assert.Single(httpResult.ResidualPredicates);

        PushdownTranslationResult csvResult = translator.Translate(predicate, ForeignWrapperType.Csv, map);
        Assert.Null(csvResult.RemoteFilterExpression);
        Assert.Empty(csvResult.PushedPredicates);
        Assert.Equal(3, csvResult.ResidualPredicates.Count);
    }

    [Fact]
    public void ExternalCostEstimator_ComparesPushdownPruningAndSelectivity()
    {
        ExternalCostEstimator estimator = new();
        ExternalTableStats stats = new(
            EstimatedRows: 100_000,
            AverageRowBytes: 256,
            NetworkLatencyMs: 20.0,
            BandwidthMbps: 100.0,
            CacheHitRatio: 0.2);

        PushdownPlanComparison comparison = estimator.ComparePlans(
            ForeignWrapperType.Parquet, stats, projectedColumns: 2, totalColumns: 10,
            pushdownSelectivity: 0.1, residualSelectivity: 0.5);

        Assert.True(comparison.WithPushdown.TotalCost < comparison.WithoutPushdown.TotalCost);
        Assert.True(comparison.SavingsPercent > 50.0);
        Assert.Equal(5_000, comparison.WithPushdown.ExpectedOutputRows);

        ExternalCostBreakdown parquetNarrow = estimator.Estimate(ForeignWrapperType.Parquet, stats, 2, 10, 1.0, 1.0);
        ExternalCostBreakdown parquetWide = estimator.Estimate(ForeignWrapperType.Parquet, stats, 10, 10, 1.0, 1.0);
        Assert.True(parquetNarrow.TransferCost < parquetWide.TransferCost);

        double selectivity = estimator.EstimateSelectivity(
            new LogicalPredicate(
                LogicalCombinator.And,
                [
                    new ComparisonPredicate("id", PushdownOperator.Equal, 1),
                    new ComparisonPredicate("amount", PushdownOperator.GreaterThan, 10)
                ]),
            stats);
        Assert.InRange(selectivity, 0.01, 0.02);
        Assert.Throws<ArgumentOutOfRangeException>(() => estimator.Estimate(ForeignWrapperType.Csv, stats, 0, 5, 1.0, 1.0));
    }

    [Fact]
    public void CredentialMaskerHelper_MasksSecretsOptionsConnectionStringsAndUris()
    {
        CredentialMaskerHelper masker = new(["custom_pin"]);
        Assert.True(masker.IsSensitiveKey("api_key"));
        Assert.True(masker.IsSensitiveKey("CUSTOM-PIN"));
        Assert.False(masker.IsSensitiveKey("timeout"));

        Assert.Equal("***", masker.MaskSecret("short"));
        Assert.Equal("ab***yz", masker.MaskSecret("ab123456yz", visiblePrefix: 2, visibleSuffix: 2));

        IReadOnlyDictionary<string, string> maskedOptions = masker.MaskOptions(
            new Dictionary<string, string> { ["host"] = "db", ["password"] = "hunter2" });
        Assert.Equal("db", maskedOptions["host"]);
        Assert.Equal("***", maskedOptions["password"]);

        string conn = masker.MaskConnectionString("Host=db;Password='semi;colon';User Id=app");
        Assert.Contains("Password='***'", conn);
        Assert.Contains("Host=db", conn);

        string uri = masker.MaskUri("https://user:s3cr3t@api.example.com/items?page=2&api_key=abc999");
        Assert.Contains(":***@", uri);
        Assert.Contains("page=2", uri);
        Assert.Contains("api_key=***", uri);

        string log = masker.SanitizeLogMessage("Authorization: Bearer eyJhbGciOiJIUzI1NiJ9 password=\"topsecret\" host=db1");
        Assert.Contains("Bearer ***", log);
        Assert.Contains("password=\"***\"", log);
        Assert.Contains("host=db1", log);
    }

    private static ForeignTableSchemaMap CreateOrdersSchemaMap()
    {
        ForeignTableSchemaMap map = new("orders", "pg_analytics");
        map.AddColumn(new ForeignColumnMapping("id", "order_id", ExternalColumnType.Int64, 0, IsNullable: false));
        map.AddColumn(new ForeignColumnMapping("amount", "total_amount", ExternalColumnType.Decimal, 1, IsNullable: false));
        map.AddColumn(new ForeignColumnMapping("paid", "is_paid", ExternalColumnType.Boolean, 2, IsNullable: true));
        map.AddColumn(new ForeignColumnMapping("order_date", "ord_dt", ExternalColumnType.DateOnly, 3, IsNullable: true, FormatPattern: "yyyy-MM-dd"));
        map.AddColumn(new ForeignColumnMapping("note", "order_note", ExternalColumnType.String, 4, IsNullable: true));
        map.AddColumn(new ForeignColumnMapping("tag", "customer_tag", ExternalColumnType.String, 5, IsNullable: true, DefaultValue: "guest"));
        map.AddColumn(new ForeignColumnMapping("payload", "raw_blob", ExternalColumnType.Binary, 6, IsNullable: true));
        return map;
    }
}
