using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Strata.Core.Connectors.Files;
using Xunit;

namespace Strata.Core.Tests.Connectors.Files;

public sealed class FileSourcesTests
{
    [Fact]
    public void DelimitedStreamReader_ParsesQuotedMultilineEscapedAndNullTokens()
    {
        const string csv = "# metadata\nid,name,note\n1,\"Alice, A.\",\"line1\nline2 with \"\"quotes\"\"\"\n\n2,Bob,NULL\n";
        var options = new DelimitedOptions
        {
            HasHeader = true,
            CommentPrefix = '#',
            SkipEmptyLines = true,
            NullTokens = new HashSet<string>(["NULL"], StringComparer.Ordinal)
        };

        using var reader = new DelimitedStreamReader(new StringReader(csv), options);
        IReadOnlyList<DelimitedRecord> rows = reader.ReadAll();

        Assert.Equal(["id", "name", "note"], reader.Headers);
        Assert.Equal(2, rows.Count);
        Assert.Equal(["1", "Alice, A.", "line1\nline2 with \"quotes\""], rows[0].Fields);
        Assert.Equal("2", rows[1].Fields[0]);
        Assert.Equal("Bob", rows[1].Fields[1]);
        Assert.Null(rows[1].Fields[2]);
    }

    [Fact]
    public void DelimitedStreamReader_SupportsCustomDelimiterAndBackslashEscape()
    {
        const string data = "a|b\n1|\"hello\\|world\"\n";
        var options = new DelimitedOptions
        {
            Delimiter = '|',
            Escape = '\\',
            HasHeader = true
        };

        using var reader = new DelimitedStreamReader(new StringReader(data), options);
        Assert.True(reader.ReadNext(out DelimitedRecord? rec));
        Assert.NotNull(rec);
        Assert.Equal("1", rec.Fields[0]);
        Assert.Equal("hello|world", rec.Fields[1]);
        Assert.False(reader.ReadNext(out _));
    }

    [Fact]
    public void DelimitedStreamReader_ThrowsOnInvalidOptionsAndUnterminatedQuote()
    {
        Assert.Throws<ArgumentException>(() => new DelimitedStreamReader(
            new StringReader(string.Empty),
            new DelimitedOptions { Delimiter = ',', Quote = ',' }));

        using var badQuote = new DelimitedStreamReader(
            new StringReader("a,b\n1,\"unterminated"),
            new DelimitedOptions { HasHeader = true });
        Assert.Throws<FormatException>(() => badQuote.ReadAll());

        using var trailingGarbage = new DelimitedStreamReader(
            new StringReader("a,b\n1,\"ok\"xyz\n"),
            new DelimitedOptions { HasHeader = true });
        Assert.Throws<FormatException>(() => trailingGarbage.ReadAll());
    }

    [Fact]
    public void FixedWidthRecordParser_ParsesFormatsAndHandlesAlignment()
    {
        FixedWidthColumn[] cols =
        [
            new("id", 0, 5, FieldAlignment.Right, '0'),
            new("name", 5, 10, FieldAlignment.Left, ' '),
            new("note", 15, 5, FieldAlignment.Left, ' ')
        ];

        var parser = new FixedWidthRecordParser(cols);
        Assert.Equal(20, parser.ExpectedLineLength);

        FixedWidthRecord record = parser.ParseLine("00042Alice          ");
        Assert.Equal("42", record.GetValue("id"));
        Assert.Equal("Alice", record.GetValue("name"));
        Assert.Null(record.GetValue("note"));

        string formatted = parser.FormatRecord(new Dictionary<string, string?>
        {
            ["id"] = "7",
            ["name"] = "Bob",
            ["note"] = null
        });
        Assert.Equal("00007Bob            ", formatted);
    }

    [Fact]
    public void FixedWidthRecordParser_RejectsOverlapShortLongAndOverflow()
    {
        FixedWidthColumn[] overlap =
        [
            new("a", 0, 5),
            new("b", 4, 3)
        ];
        Assert.Throws<ArgumentException>(() => new FixedWidthRecordParser(overlap));

        var strict = new FixedWidthRecordParser([new("a", 0, 4), new("b", 4, 4)]);
        Assert.False(strict.TryParseLine("abc", 1, out _, out string? shortErr));
        Assert.Contains("short", shortErr);
        Assert.False(strict.TryParseLine("abcdefghij", 2, out _, out string? longErr));
        Assert.Contains("long", longErr);

        var lenient = new FixedWidthRecordParser([new("a", 0, 4), new("b", 4, 4)], allowShortLines: true);
        Assert.True(lenient.TryParseLine("xy", 3, out FixedWidthRecord? rec, out _));
        Assert.Equal("xy", rec!.GetValue("a"));
        Assert.Null(rec.GetValue("b"));

        Assert.Throws<FormatException>(() => strict.FormatRecord(new Dictionary<string, string?> { ["a"] = "toolong" }));
    }

    [Fact]
    public void NdjsonStreamIterator_ReadsTypedValuesFlattensAndStripsBom()
    {
        const string ndjson = "\uFEFF{\"id\":1,\"active\":true,\"score\":9.5,\"meta\":{\"city\":\"NY\"}}\n\n{\"id\":2,\"active\":false,\"tags\":[\"a\",\"b\"]}\n";
        var options = new NdjsonOptions
        {
            FlattenNestedObjects = true,
            RequireObjectRoot = true
        };

        using var iterator = new NdjsonStreamIterator(new StringReader(ndjson), options);
        IReadOnlyList<NdjsonRecord> records = iterator.ReadAll();

        Assert.Equal(2, records.Count);
        Assert.Equal(JsonValueKind.Object, records[0].RootKind);
        Assert.Equal(1L, records[0].Fields["id"]);
        Assert.Equal(true, records[0].Fields["active"]);
        Assert.Equal(9.5d, records[0].Fields["score"]);
        Assert.Equal("NY", records[0].Fields["meta.city"]);

        var tags = Assert.IsType<List<object?>>(records[1].Fields["tags"]);
        Assert.Equal(["a", "b"], tags.Select(t => t?.ToString()));
    }

    [Fact]
    public void NdjsonStreamIterator_ReportsMalformedJsonNonObjectAndMaxLength()
    {
        using var bad = new NdjsonStreamIterator(
            new StringReader("{\"ok\":1}\n{bad json}\n[1,2,3]\n"),
            new NdjsonOptions { RequireObjectRoot = true });

        Assert.True(bad.TryReadNext(out NdjsonRecord? first, out _));
        Assert.NotNull(first);
        Assert.False(bad.TryReadNext(out _, out string? jsonErr));
        Assert.Contains("Invalid JSON", jsonErr);
        Assert.False(bad.TryReadNext(out _, out string? rootErr));
        Assert.Contains("Expected JSON object", rootErr);

        using var tooLong = new NdjsonStreamIterator(
            new StringReader("{\"a\":\"1234567890\"}"),
            new NdjsonOptions { MaxLineLength = 5 });
        Assert.False(tooLong.TryReadNext(out _, out string? lenErr));
        Assert.Contains("maximum allowed length", lenErr);
    }

    [Fact]
    public void SchemaInferenceEngine_InfersAndWidensTypesCorrectly()
    {
        var engine = new SchemaInferenceEngine(sampleLimit: 2);
        string[] headers = ["id", "amount", "zip", "flag", "date", "uid", "mixed"];
        string?[][] rows =
        [
            ["1", "10", "01234", "true", "2026-01-01", "550e8400-e29b-41d4-a716-446655440000", "42"],
            ["2", "12.5", "02138", "false", "2026-01-02T10:30:00Z", "NULL", "abc"]
        ];

        IReadOnlyList<InferredColumnSchema> schema = engine.InferFromRows(headers, rows);
        Assert.Equal(InferredColumnType.Integer, schema[0].DataType);
        Assert.False(schema[0].Nullable);
        Assert.Equal(InferredColumnType.Double, schema[1].DataType);
        Assert.Equal(InferredColumnType.String, schema[2].DataType);
        Assert.Equal(InferredColumnType.Boolean, schema[3].DataType);
        Assert.Equal(InferredColumnType.DateTime, schema[4].DataType);
        Assert.Equal(InferredColumnType.Guid, schema[5].DataType);
        Assert.True(schema[5].Nullable);
        Assert.Equal(InferredColumnType.String, schema[6].DataType);
        Assert.Equal(2, schema[0].SampleValues.Count);
    }

    [Fact]
    public void SchemaInferenceEngine_InfersFromSparseObjects()
    {
        var engine = new SchemaInferenceEngine();
        Dictionary<string, object?>[] objects =
        [
            new() { ["id"] = 1L, ["name"] = "alpha" },
            new() { ["id"] = 2L, ["name"] = "beta", ["created"] = new DateOnly(2026, 5, 1) }
        ];

        IReadOnlyList<InferredColumnSchema> schema = engine.InferFromObjects(objects);
        InferredColumnSchema created = schema.Single(c => c.Name == "created");
        Assert.Equal(InferredColumnType.DateOnly, created.DataType);
        Assert.True(created.Nullable);
        Assert.Equal(1, created.NullCount);
        Assert.Equal(1, created.NonNullCount);
    }

    [Fact]
    public void MalformedRowQuarantine_TracksLimitsAndExportsNdjsonAndCsv()
    {
        var fixedNow = new DateTimeOffset(2026, 12, 26, 15, 0, 0, TimeSpan.Zero);
        var quarantine = new MalformedRowQuarantine(maxRetainedRows: 2, clock: () => fixedNow);

        Assert.True(quarantine.Record(1, "orders.csv", QuarantineReason.ParseError, "bad quote", "1,\"abc"));
        Assert.True(quarantine.RecordException(2, "events.ndjson", new FormatException("bad json"), "{x}"));
        Assert.False(quarantine.Record(3, "orders.csv", QuarantineReason.UnexpectedFieldCount, "expected 3 got 5", "1,2,3,4,5"));

        QuarantineSummary summary = quarantine.GetSummary();
        Assert.Equal(3, summary.TotalCaptured);
        Assert.Equal(1, summary.TotalDropped);
        Assert.True(summary.LimitExceeded);
        Assert.Equal(2, summary.CountsByReason[QuarantineReason.ParseError]);
        Assert.Single(quarantine.GetBySource("events.ndjson"));

        using var ndjsonOut = new StringWriter();
        quarantine.ExportAsNdjson(ndjsonOut);
        string[] ndjsonLines = ndjsonOut.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, ndjsonLines.Length);
        using JsonDocument doc = JsonDocument.Parse(ndjsonLines[0]);
        Assert.Equal(1L, doc.RootElement.GetProperty("lineNumber").GetInt64());

        using var csvOut = new StringWriter();
        quarantine.ExportAsCsv(csvOut);
        Assert.Contains("line_number,source_name,reason,error_message,raw_content,captured_at_utc", csvOut.ToString());
        Assert.Contains("\"1,\"\"abc\"", csvOut.ToString());

        var throwing = new MalformedRowQuarantine(maxRetainedRows: 1, throwOnLimitExceeded: true);
        Assert.True(throwing.Record(1, "a", QuarantineReason.Custom, "err", "raw"));
        Assert.Throws<InvalidOperationException>(() =>
            throwing.Record(2, "a", QuarantineReason.Custom, "err2", "raw2"));
    }
}
