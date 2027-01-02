using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Migrations.Archive;
using Xunit;

namespace Strata.Core.Tests.Migrations.Archive;

public sealed class ArchiveExportTests
{
    [Fact]
    public void PortableDdlEmitter_EmitsMultiDialectBundleWithDeferredForeignKeys()
    {
        var emitter = new PortableDdlEmitter();
        var orders = new PortableTableSpec(
            "public",
            "orders",
            new[]
            {
                new PortableColumnSpec("id", "uuid", Nullable: false, IsPrimaryKey: true),
                new PortableColumnSpec("customer_id", "bigint", Nullable: false),
                new PortableColumnSpec("total", "decimal", Nullable: false, Precision: 12, Scale: 4),
                new PortableColumnSpec("payload", "json", Nullable: true)
            },
            new[]
            {
                new PortableForeignKeySpec("fk_orders_customer", new[] { "customer_id" }, "customers", new[] { "id" }, OnDelete: "cascade")
            },
            new[]
            {
                new PortableIndexSpec("idx_orders_customer", new[] { "customer_id" })
            });

        var pgSql = emitter.EmitBundle(new[] { orders }, PortableSqlDialect.Postgres);
        Assert.Contains("CREATE TABLE \"public\".\"orders\"", pgSql, StringComparison.Ordinal);
        Assert.Contains("\"id\" UUID NOT NULL", pgSql, StringComparison.Ordinal);
        Assert.Contains("DECIMAL(12, 4)", pgSql, StringComparison.Ordinal);
        Assert.Contains("JSONB", pgSql, StringComparison.Ordinal);
        Assert.Contains("ALTER TABLE \"public\".\"orders\" ADD CONSTRAINT \"fk_orders_customer\"", pgSql, StringComparison.Ordinal);
        Assert.Contains("ON DELETE CASCADE", pgSql, StringComparison.Ordinal);

        var sqliteSql = emitter.EmitBundle(new[] { orders }, PortableSqlDialect.Sqlite);
        Assert.DoesNotContain("ALTER TABLE", sqliteSql, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE \"orders\"", sqliteSql, StringComparison.Ordinal);

        var mssqlDrop = emitter.EmitDropTable("dbo", "my]table", PortableSqlDialect.SqlServer);
        Assert.Contains("[dbo].[my]]table]", mssqlDrop, StringComparison.Ordinal);
    }

    [Fact]
    public void PortableDdlEmitter_RejectsInvalidDefinitions()
    {
        var emitter = new PortableDdlEmitter();
        var dupCols = new PortableTableSpec(
            "public",
            "bad",
            new[]
            {
                new PortableColumnSpec("id", "int"),
                new PortableColumnSpec("ID", "bigint")
            });

        Assert.Throws<InvalidOperationException>(() => emitter.EmitTable(dupCols, PortableSqlDialect.AnsiSql));
        Assert.Throws<NotSupportedException>(() => emitter.MapType(new PortableColumnSpec("x", "unknown_type"), PortableSqlDialect.AnsiSql));
        Assert.Throws<ArgumentException>(() => emitter.MapType(new PortableColumnSpec("x", "decimal", Precision: 2, Scale: 5), PortableSqlDialect.AnsiSql));
    }

    [Fact]
    public void DataDumpChunkSplitter_SplitsByRowAndByteBudgetAndComputesChecksums()
    {
        var splitter = new DataDumpChunkSplitter();
        var rows = new[]
        {
            new DumpRow("users", new string?[] { "1", "Alice, \"A\"", null }),
            new DumpRow("users", new string?[] { "2", "Bob", "active" }),
            new DumpRow("orders", new string?[] { "100", "1", "49.99" }),
            new DumpRow("users", new string?[] { "3", "Charlie\nLine2", "pending" })
        };

        var options = new DumpChunkOptions(MaxRowsPerChunk: 2, MaxBytesPerChunk: 1024, FieldSeparator: ",");
        var chunks = splitter.Split(rows, options);

        Assert.Equal(3, chunks.Count);
        Assert.Equal("users", chunks[0].TableName);
        Assert.True(chunks[0].IsFirstForTable);
        Assert.False(chunks[0].IsLastForTable);
        Assert.Equal("users", chunks[1].TableName);
        Assert.False(chunks[1].IsFirstForTable);
        Assert.True(chunks[1].IsLastForTable);
        Assert.Equal("orders", chunks[2].TableName);
        Assert.True(chunks[2].IsFirstForTable);
        Assert.True(chunks[2].IsLastForTable);

        var formatted = splitter.FormatRow(rows[0], ",");
        Assert.Equal("1,\"Alice, \"\"A\"\"\",\\N", formatted);

        var summary = splitter.Summarize(chunks);
        Assert.Equal(3, summary.TotalChunks);
        Assert.Equal(4, summary.TotalRows);
        Assert.Equal(2, summary.ChunksPerTable["users"]);

        var tinyByteChunks = splitter.Split(rows, new DumpChunkOptions(MaxRowsPerChunk: 10, MaxBytesPerChunk: 1));
        Assert.Equal(4, tinyByteChunks.Count);
    }

    [Fact]
    public void DataDumpChunkSplitter_RejectsInvalidOptions()
    {
        var splitter = new DataDumpChunkSplitter();
        var rows = new[] { new DumpRow("t", new string?[] { "1" }) };

        Assert.Throws<ArgumentOutOfRangeException>(() => splitter.Split(rows, new DumpChunkOptions(MaxRowsPerChunk: 0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => splitter.Split(rows, new DumpChunkOptions(MaxBytesPerChunk: 0)));
        Assert.Throws<ArgumentException>(() => splitter.Split(rows, new DumpChunkOptions(FieldSeparator: "\"")));
        Assert.Empty(splitter.Split(Array.Empty<DumpRow>(), new DumpChunkOptions()));
    }

    [Fact]
    public void SchemaDependencyTopoSort_OrdersLayersDropOrderAndDetectsCycles()
    {
        var sorter = new SchemaDependencyTopoSort();
        var nodes = new[]
        {
            new SchemaObjectNode("order_items", "table", new[] { "orders", "products" }),
            new SchemaObjectNode("orders", "table", new[] { "customers" }),
            new SchemaObjectNode("customers", "table", Array.Empty<string>()),
            new SchemaObjectNode("products", "table", Array.Empty<string>())
        };

        var result = sorter.Sort(nodes);
        Assert.True(result.IsAcyclic);
        Assert.Equal(3, result.Layers.Count);
        Assert.Equal(new[] { "customers", "products" }, result.Layers[0]);
        Assert.Equal(new[] { "orders" }, result.Layers[1]);
        Assert.Equal(new[] { "order_items" }, result.Layers[2]);

        var dropOrder = sorter.GetDropOrder(nodes);
        Assert.Equal("order_items", dropOrder[0]);

        var deps = sorter.FindTransitiveDependencies(nodes, "order_items");
        Assert.Equal(new[] { "customers", "orders", "products" }, deps);

        var cyclic = new[]
        {
            new SchemaObjectNode("a", "table", new[] { "b" }),
            new SchemaObjectNode("b", "table", new[] { "a" }),
            new SchemaObjectNode("self", "table", new[] { "self" })
        };

        var cyclicResult = sorter.Sort(cyclic);
        Assert.False(cyclicResult.IsAcyclic);
        Assert.Equal(2, cyclicResult.Cycles.Count);
        Assert.Throws<InvalidOperationException>(() => sorter.GetDropOrder(cyclic));
    }

    [Fact]
    public void CrossVersionFormatAdapter_UpgradesChainAndRejectsDowngrade()
    {
        var adapter = new CrossVersionFormatAdapter();
        var v100 = ArchiveFormatVersion.Parse("1.0.0");
        var v210 = ArchiveFormatVersion.Parse("2.1.0");

        var envelope = new ArchiveEnvelope(
            v100,
            "strata",
            new Dictionary<string, string>
            {
                ["created"] = "2026-01-01T00:00:00Z",
                ["engine_version"] = "0.9",
                ["legacy_flags"] = "compat"
            },
            new[]
            {
                new ArchivePayloadRecord("TABLE", "users", new Dictionary<string, string?> { ["type"] = "varchar" }),
                new ArchivePayloadRecord("DATA", "users:0", new Dictionary<string, string?> { ["rows"] = "10" })
            });

        Assert.True(adapter.CanAdapt(v100, v210));
        Assert.False(adapter.CanAdapt(v210, v100));

        var report = adapter.Adapt(envelope, v210);
        Assert.Equal(3, report.AppliedSteps);
        Assert.Equal(v210, report.Result.Version);
        Assert.Single(report.Warnings);
        Assert.Equal("2026-01-01T00:00:00Z", report.Result.Metadata["created_utc"]);
        Assert.Equal("SHA256", report.Result.Metadata["checksum_algo"]);
        Assert.Equal("0.9", report.Result.Metadata["source_engine_version"]);
        Assert.Equal("varchar", report.Result.Records[0].Fields["logical_type"]);
        Assert.Equal("true", report.Result.Records[0].Fields["nullable"]);
        Assert.Equal("utf-8", report.Result.Records[1].Fields["encoding"]);

        Assert.Throws<NotSupportedException>(() => adapter.Adapt(report.Result, v100));
        Assert.Throws<FormatException>(() => ArchiveFormatVersion.Parse("1.2"));
    }

    [Fact]
    public void RestoreDryRunValidator_ValidatesHealthyAndCorruptedManifests()
    {
        var splitter = new DataDumpChunkSplitter();
        var validator = new RestoreDryRunValidator(splitter);
        var options = new DumpChunkOptions(MaxRowsPerChunk: 5, MaxBytesPerChunk: 4096);

        var rows = new[]
        {
            new DumpRow("users", new string?[] { "1", "Alice" }),
            new DumpRow("users", new string?[] { "2", "Bob" })
        };
        var chunks = splitter.Split(rows, options);
        var entry = new RestoreManifestEntry("users", new[] { "id", "name" }, 2, chunks, Array.Empty<string>());
        var target = new RestoreTargetSnapshot(
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase),
            AvailableDiskBytes: 100_000,
            AllowOverwrite: false);

        var ok = validator.Validate(new[] { entry }, target, options);
        Assert.True(ok.CanRestore);
        Assert.Equal(2, ok.TotalRows);
        Assert.Empty(ok.Issues);

        var tampered = chunks[0] with { ChecksumHex = "DEADBEEF" };
        var badEntry = new RestoreManifestEntry("users", new[] { "id" }, 5, new[] { tampered }, new[] { "missing_ref" });
        var tightTarget = new RestoreTargetSnapshot(
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "users" },
            new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase),
            AvailableDiskBytes: 1,
            AllowOverwrite: false);

        var failed = validator.Validate(new[] { badEntry }, tightTarget, options);
        Assert.False(failed.CanRestore);
        var codes = failed.Issues.Select(i => i.Code).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("CHECKSUM_MISMATCH", codes);
        Assert.Contains("COLUMN_ARITY_MISMATCH", codes);
        Assert.Contains("ROW_COUNT_MISMATCH", codes);
        Assert.Contains("MISSING_REFERENCE", codes);
        Assert.Contains("TABLE_ALREADY_EXISTS", codes);
        Assert.Contains("INSUFFICIENT_DISK_SPACE", codes);
    }
}
