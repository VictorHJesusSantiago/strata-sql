using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Strata.Cli.BulkIo;
using Xunit;

namespace Strata.Core.Tests.Cli.BulkIo;

public sealed class BulkImportExportTests
{
    [Fact]
    public void CsvBulkImporter_ParsesQuotedFieldsEscapesNewlinesAndNulls()
    {
        string csv =
            "id,name,bio,score\r\n" +
            "1,\"Alice \"\"A\"\"\",\"Line1\nLine2\",98.5\r\n" +
            "2,Bob,\\N,42\r\n" +
            "\r\n";

        var importer = new CsvBulkImporter();
        CsvImportResult result = importer.Import(csv);

        Assert.False(result.HasErrors);
        Assert.Equal(4, result.Headers.Count);
        Assert.Equal(2, result.Rows.Count);
        Assert.Equal(1, result.EmptyLinesSkipped);
        Assert.Equal("Alice \"A\"", result.Rows[0][1]);
        Assert.Equal("Line1\nLine2", result.Rows[0][2]);
        Assert.Null(result.Rows[1][2]);

        IReadOnlyDictionary<string, string> inferred = importer.InferColumnTypes(result);
        Assert.Equal("INT", inferred["id"]);
        Assert.Equal("TEXT", inferred["name"]);
        Assert.Equal("DOUBLE", inferred["score"]);
    }

    [Fact]
    public void CsvBulkImporter_ReportsRaggedRowsAndUnclosedQuotesAndInvalidOptions()
    {
        var importer = new CsvBulkImporter();
        CsvImportResult ragged = importer.Import("a,b\n1\n2,3,4\n");
        Assert.True(ragged.HasErrors);
        Assert.Equal(2, ragged.Errors.Count);
        Assert.Empty(ragged.Rows);

        CsvImportResult padded = importer.Import("a,b\n1\n", new CsvImportOptions { AllowRaggedRows = true });
        Assert.False(padded.HasErrors);
        Assert.Single(padded.Rows);
        Assert.Null(padded.Rows[0][1]);

        CsvImportResult unclosed = importer.Import("a,b\n\"unterminated,2");
        Assert.True(unclosed.HasErrors);

        Assert.Throws<ArgumentException>(() =>
            importer.Import("a,b", new CsvImportOptions { Delimiter = ',', QuoteChar = ',' }));
    }

    [Fact]
    public void JsonLinesBulkImporter_FlattensObjectsInfersTypesAndEnforcesStrictSchema()
    {
        string ndjson =
            "{\"id\":1,\"meta\":{\"role\":\"admin\"},\"active\":true}\n" +
            "\n" +
            "{\"id\":2,\"meta\":{\"role\":\"user\"},\"active\":false}\n";

        var importer = new JsonLinesBulkImporter();
        JsonLinesImportResult result = importer.Import(ndjson);

        Assert.False(result.HasErrors);
        Assert.Equal(2, result.RecordsProcessed);
        Assert.Equal(1, result.BlankLinesSkipped);
        Assert.Contains("meta.role", result.Columns);
        Assert.Equal("admin", result.Rows[0][result.Columns.ToList().IndexOf("meta.role")]);

        IReadOnlyDictionary<string, string> types = importer.InferColumnTypes(result);
        Assert.Equal("BIGINT", types["id"]);
        Assert.Equal("BOOLEAN", types["active"]);
        Assert.Equal("TEXT", types["meta.role"]);

        string mismatched =
            "{\"id\":1,\"name\":\"a\"}\n" +
            "{\"id\":2,\"extra\":\"b\"}\n";
        JsonLinesImportResult strict = importer.Import(mismatched, new JsonLinesImportOptions { StrictUniformSchema = true });
        Assert.True(strict.HasErrors);
        Assert.Equal(1, strict.RecordsProcessed);
    }

    [Fact]
    public void JsonLinesBulkImporter_RejectsNonObjectsAndBadJson()
    {
        var importer = new JsonLinesBulkImporter();
        string bad = "[1,2,3]\n{broken\n{\"ok\":1}\n";

        JsonLinesImportResult result = importer.Import(bad);
        Assert.Equal(2, result.Errors.Count);
        Assert.Equal(1, result.RecordsProcessed);

        JsonLinesImportResult stopped = importer.Import(bad, new JsonLinesImportOptions { StopOnFirstError = true });
        Assert.Single(stopped.Errors);
        Assert.Equal(0, stopped.RecordsProcessed);
    }

    [Fact]
    public void SqlDumpScriptExporter_GeneratesDialectSpecificDdlAndBatchedInserts()
    {
        var table = new SqlDumpTable(
            "users",
            [
                new SqlDumpColumn("id", "INT", IsNullable: false, IsPrimaryKey: true),
                new SqlDumpColumn("name", "TEXT", IsNullable: false),
                new SqlDumpColumn("active", "BOOLEAN", IsNullable: true),
                new SqlDumpColumn("avatar", "BLOB", IsNullable: true)
            ],
            [
                [1, "O'Brien", true, new byte[] { 0xDE, 0xAD }],
                [2, "Alice", false, null],
                [3, "Bob", true, new byte[] { 0xBE, 0xEF }]
            ]);

        var exporter = new SqlDumpScriptExporter();
        string pgDump = exporter.ExportTable(table, new SqlDumpOptions
        {
            Dialect = SqlDumpDialect.Postgres,
            IncludeDropTable = true,
            SchemaName = "public",
            BatchInsertSize = 2
        });

        Assert.Contains("BEGIN;", pgDump);
        Assert.Contains("DROP TABLE IF EXISTS \"public\".\"users\";", pgDump);
        Assert.Contains("CREATE TABLE \"public\".\"users\"", pgDump);
        Assert.Contains("'O''Brien'", pgDump);
        Assert.Contains("'\\xDEAD'::bytea", pgDump);
        Assert.Contains("COMMIT;", pgDump);

        string mySql = exporter.ExportTable(table, new SqlDumpOptions
        {
            Dialect = SqlDumpDialect.MySql,
            IncludeTransaction = true
        });
        Assert.Contains("START TRANSACTION;", mySql);
        Assert.Contains("`users`", mySql);
        Assert.Contains("'O\\'Brien'", mySql);
    }

    [Fact]
    public void ParquetLiteColumnarWriter_RoundTripsAllTypesWithDictionaryEncodingAndChecksIntegrity()
    {
        var schema = new[]
        {
            new ParquetLiteColumnSchema("id", ParquetLiteColumnType.Int64),
            new ParquetLiteColumnSchema("ratio", ParquetLiteColumnType.Double),
            new ParquetLiteColumnSchema("flag", ParquetLiteColumnType.Bool),
            new ParquetLiteColumnSchema("region", ParquetLiteColumnType.Utf8String),
            new ParquetLiteColumnSchema("payload", ParquetLiteColumnType.Binary)
        };

        var rows = new List<object?[]>
        {
            new object?[] { 1L, 1.5, true, "us-east", new byte[] { 1, 2 } },
            new object?[] { 2L, null, false, "us-east", null },
            new object?[] { 3L, 3.25, true, "eu-west", new byte[] { 3 } },
            new object?[] { 4L, 4.0, null, "us-east", new byte[] { 4, 5, 6 } }
        };

        var writer = new ParquetLiteColumnarWriter();
        using var ms = new MemoryStream();
        ParquetLiteWriteSummary summary = writer.Write(ms, schema, rows, new ParquetLiteWriteOptions { RowGroupSize = 2 });

        Assert.Equal(4, summary.TotalRows);
        Assert.Equal(2, summary.RowGroupCount);
        Assert.True(summary.DictionaryEncodedChunks >= 1);

        ms.Position = 0;
        ParquetLiteFileMetadata meta = writer.ReadMetadata(ms);
        Assert.Equal(4, meta.TotalRows);
        Assert.Equal(5, meta.Schema.Count);

        ms.Position = 0;
        IReadOnlyList<object?[]> loaded = writer.ReadAllRows(ms);
        Assert.Equal(4, loaded.Count);
        Assert.Equal("us-east", loaded[0][3]);
        Assert.Null(loaded[1][1]);
        Assert.Null(loaded[3][2]);
        Assert.Equal(new byte[] { 4, 5, 6 }, (byte[])loaded[3][4]!);

        byte[] corrupted = ms.ToArray();
        corrupted[10] ^= 0xFF;
        using var badStream = new MemoryStream(corrupted);
        Assert.Throws<InvalidDataException>(() => writer.ReadAllRows(badStream));
    }

    [Fact]
    public void MigrationSnapshotComparator_DetectsBreakingAndNonBreakingChangesAndFormatsReport()
    {
        var baseline = new MigrationDatabaseSnapshot("v1", [
            new MigrationTableSnapshot(
                "users",
                [
                    new MigrationColumnSnapshot("id", "INT", IsNullable: false, IsPrimaryKey: true),
                    new MigrationColumnSnapshot("email", "VARCHAR(100)", IsNullable: true),
                    new MigrationColumnSnapshot("legacy", "TEXT", IsNullable: true)
                ],
                [new MigrationIndexSnapshot("ix_users_email", ["email"], IsUnique: false)]),
            new MigrationTableSnapshot(
                "temp_logs",
                [new MigrationColumnSnapshot("id", "INT", IsNullable: false, IsPrimaryKey: true)])
        ]);

        var target = new MigrationDatabaseSnapshot("v2", [
            new MigrationTableSnapshot(
                "users",
                [
                    new MigrationColumnSnapshot("id", "BIGINT", IsNullable: false, IsPrimaryKey: true),
                    new MigrationColumnSnapshot("email", "VARCHAR(100)", IsNullable: false),
                    new MigrationColumnSnapshot("bio", "TEXT", IsNullable: true)
                ],
                [new MigrationIndexSnapshot("ix_users_email", ["email"], IsUnique: true)]),
            new MigrationTableSnapshot(
                "audit",
                [new MigrationColumnSnapshot("id", "INT", IsNullable: false, IsPrimaryKey: true)])
        ]);

        var comparator = new MigrationSnapshotComparator();
        MigrationComparisonReport report = comparator.Compare(baseline, target);

        Assert.True(report.HasChanges);
        Assert.True(report.IsBreaking);
        Assert.Contains(report.Differences, d => d.Kind == SchemaChangeKind.TableAdded && d.TableName == "audit");
        Assert.Contains(report.Differences, d => d.Kind == SchemaChangeKind.TableDropped && d.TableName == "temp_logs");
        Assert.Contains(report.Differences, d => d.Kind == SchemaChangeKind.ColumnDropped && d.ObjectName == "legacy");
        Assert.Contains(report.Differences, d => d.Kind == SchemaChangeKind.ColumnTypeChanged && d.ObjectName == "id");
        Assert.Contains(report.Differences, d => d.Kind == SchemaChangeKind.ColumnNullabilityChanged && d.ObjectName == "email");
        Assert.Contains(report.Differences, d => d.Kind == SchemaChangeKind.IndexDefinitionChanged && d.ObjectName == "ix_users_email");

        string formatted = comparator.FormatReport(report);
        Assert.Contains("Migration Comparison: v1 -> v2", formatted);
        Assert.Contains("[BREAKING]", formatted);
    }
}
