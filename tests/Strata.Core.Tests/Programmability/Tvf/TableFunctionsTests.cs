using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Strata.Core.Programmability.Tvf;
using Xunit;

namespace Strata.Core.Tests.Programmability.Tvf;

public sealed class TableFunctionsTests
{
    [Fact]
    public void GenerateSeriesInt64_ForwardBackwardAndEmpty()
    {
        GenerateSeriesTvf tvf = new();

        List<SeriesRow<long>> forward = tvf.GenerateInt64(1, 7, 2).ToList();
        Assert.Equal(new[] { 1L, 3L, 5L, 7L }, forward.Select(r => r.Value));
        Assert.Equal(new[] { 1L, 2L, 3L, 4L }, forward.Select(r => r.Ordinal));

        List<SeriesRow<long>> backward = tvf.GenerateInt64(10, 4, -3).ToList();
        Assert.Equal(new[] { 10L, 7L, 4L }, backward.Select(r => r.Value));

        Assert.Empty(tvf.GenerateInt64(10, 1, 1));
        Assert.Empty(tvf.GenerateInt64(1, 10, -1));
    }

    [Fact]
    public void GenerateSeriesInt64_SliceAndOverflowSafeEstimate()
    {
        GenerateSeriesTvf tvf = new();

        long fullSpan = tvf.EstimateRowCountInt64(long.MinValue, long.MaxValue, long.MaxValue);
        Assert.Equal(3L, fullSpan);

        SeriesDescriptor desc = tvf.DescribeInt64(0, 100, 10);
        Assert.Equal("value", desc.ColumnName);
        Assert.Equal("INT64", desc.ValueType);
        Assert.Equal(11L, desc.EstimatedRows);
        Assert.True(desc.IsAscending);

        List<SeriesRow<long>> slice = tvf.SliceInt64(0, 100, 10, 3, 4).ToList();
        Assert.Equal(new[] { 30L, 40L, 50L, 60L }, slice.Select(r => r.Value));
        Assert.Equal(new[] { 4L, 5L, 6L, 7L }, slice.Select(r => r.Ordinal));
    }

    [Fact]
    public void GenerateSeries_DoubleTimestampDateAndErrors()
    {
        GenerateSeriesTvf tvf = new();

        List<SeriesRow<double>> doubles = tvf.GenerateDouble(0.0, 0.3, 0.1).ToList();
        Assert.Equal(4, doubles.Count);
        Assert.Equal(0.3, doubles[^1].Value, 10);

        DateTimeOffset start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        List<SeriesRow<DateTimeOffset>> timestamps = tvf.GenerateTimestamp(
            start,
            start.AddHours(3),
            TimeSpan.FromHours(1)).ToList();
        Assert.Equal(4, timestamps.Count);

        List<SeriesRow<DateOnly>> dates = tvf.GenerateDate(
            new DateOnly(2026, 5, 1),
            new DateOnly(2026, 5, 5),
            2).ToList();
        Assert.Equal(new[] { new DateOnly(2026, 5, 1), new DateOnly(2026, 5, 3), new DateOnly(2026, 5, 5) }, dates.Select(r => r.Value));

        Assert.Throws<ArgumentException>(() => tvf.GenerateInt64(1, 5, 0));
        Assert.Throws<InvalidOperationException>(() => tvf.GenerateInt64(1, 10, 1, maxRows: 5));
        Assert.Throws<ArgumentException>(() => tvf.GenerateDouble(double.NaN, 1.0, 0.5));
        Assert.Throws<ArgumentException>(() => tvf.GenerateTimestamp(start, start.AddHours(1), TimeSpan.Zero));
        Assert.Throws<ArgumentException>(() => tvf.GenerateDate(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 5), 0));
    }

    [Fact]
    public void JsonEach_ExpandObjectTreeAndFlattenLeaves()
    {
        const string json = """
            {
              "user": { "name": "Ada", "active": true },
              "scores": [10, 20.5, null],
              "weird key": "ok"
            }
            """;

        JsonEachTableFunction tvf = new();

        IReadOnlyList<JsonEachRow> top = tvf.Expand(json);
        Assert.Equal(3, top.Count);
        Assert.Contains(top, r => r.Path == "$.user" && r.ValueKind == "object");
        Assert.Contains(top, r => r.Path == "$['weird key']" && Equals(r.TypedValue, "ok"));

        IReadOnlyList<JsonEachRow> scores = tvf.ExpandObject(json, "$.scores");
        Assert.Equal(3, scores.Count);
        Assert.Equal(10L, scores[0].TypedValue);
        Assert.Equal(20.5, scores[1].TypedValue);
        Assert.Null(scores[2].TypedValue);
        Assert.Equal(1, scores[1].ArrayIndex);

        IReadOnlyDictionary<string, object?> leaves = tvf.FlattenScalarLeaves(json);
        Assert.Equal("Ada", leaves["$.user.name"]);
        Assert.Equal(true, leaves["$.user.active"]);
        Assert.Equal(6, leaves.Count);

        Assert.Equal(2, tvf.CountNodes(json, "number", recursive: true));
    }

    [Fact]
    public void JsonEach_ErrorsAndDepthLimit()
    {
        JsonEachTableFunction tvf = new();

        Assert.Throws<ArgumentException>(() => tvf.Expand("   "));
        Assert.ThrowsAny<JsonException>(() => tvf.Expand("{invalid"));
        Assert.Throws<InvalidOperationException>(() => tvf.Expand("{\"a\":{\"b\":1}}", new JsonPathOptions(MaxDepth: 1, Recursive: true)));
        Assert.Throws<FormatException>(() => tvf.ExpandObject("{\"a\":1}", "a"));
        Assert.Throws<KeyNotFoundException>(() => tvf.ExpandObject("{\"a\":1}", "$.missing"));
        Assert.Throws<IndexOutOfRangeException>(() => tvf.ExpandObject("[1,2]", "$[5]"));
    }

    [Fact]
    public void SplitStringToRows_DelimitersQuotesEscapesLinesAndErrors()
    {
        SplitStringToRowsTvf tvf = new();

        IReadOnlyList<SplitRow> basic = tvf.Split("a, ,b,c", ",", new SplitOptions(TrimEntries: true, RemoveEmptyEntries: true));
        Assert.Equal(new[] { "a", "b", "c" }, basic.Select(r => r.Value));
        Assert.Equal(new[] { 1, 2, 3 }, basic.Select(r => r.Ordinal));

        IReadOnlyList<SplitRow> limited = tvf.Split("1:2:3:4", ":", new SplitOptions(MaxSplits: 2));
        Assert.Equal(new[] { "1", "2", "3:4" }, limited.Select(r => r.Value));

        IReadOnlyList<SplitRow> quoted = tvf.SplitByChar(
            "\"a,b\",c\\,d,\"e\"\"f\"",
            ',',
            new SplitOptions(QuoteChar: '"', EscapeChar: '\\'));
        Assert.Equal(new[] { "a,b", "c,d", "e\"f" }, quoted.Select(r => r.Value));

        IReadOnlyList<SplitRow> lines = tvf.SplitLines("one\r\ntwo\n\rthree", removeEmptyLines: true);
        Assert.Equal(new[] { "one", "two", "three" }, lines.Select(r => r.Value));

        IReadOnlyList<SplitRow> fixedRows = tvf.SplitFixedWidth("abcdefg", 3);
        Assert.Equal(new[] { "abc", "def", "g" }, fixedRows.Select(r => r.Value));

        Assert.Empty(tvf.Split(null, ","));
        Assert.Equal(3, tvf.CountTokens("x|y|z", "|"));
        Assert.Throws<ArgumentException>(() => tvf.Split("abc", ""));
        Assert.Throws<FormatException>(() => tvf.SplitByChar("\"unterminated", ',', new SplitOptions(QuoteChar: '"')));
        Assert.Throws<ArgumentOutOfRangeException>(() => tvf.SplitFixedWidth("abc", 0));
    }

    [Fact]
    public void SystemTablesMetadata_FilterLikeColumnsAndSummaries()
    {
        SystemTablesMetadataTvf tvf = new();
        DateTimeOffset now = DateTimeOffset.UtcNow;

        tvf.RegisterTable(new SystemTableInfo(
            "public",
            "orders",
            "BASE TABLE",
            5000,
            65536,
            now,
            null,
            "alice",
            new[]
            {
                new SystemColumnInfo("public", "orders", 1, "id", "BIGINT", false, true),
                new SystemColumnInfo("public", "orders", 2, "customer_id", "BIGINT", false, false),
            }));
        tvf.RegisterTable(new SystemTableInfo(
            "analytics",
            "order_summary",
            "VIEW",
            120,
            4096,
            now,
            null,
            "bob",
            new[]
            {
                new SystemColumnInfo("analytics", "order_summary", 1, "total_amount", "DECIMAL", true, false),
            }));

        IReadOnlyList<SystemTableRow> filtered = tvf.QueryTables("strata", new MetadataFilter(TablePattern: "order%", MinEstimatedRows: 1000));
        Assert.Single(filtered);
        Assert.Equal("orders", filtered[0].TableName);
        Assert.Equal("id", filtered[0].PrimaryKeyColumns);

        IReadOnlyList<SystemColumnRow> cols = tvf.QueryColumns(columnPattern: "%\\_id");
        Assert.Single(cols);
        Assert.Equal("customer_id", cols[0].ColumnName);
        Assert.Equal("NO", cols[0].IsNullable);

        IReadOnlyList<SchemaSummaryRow> summaries = tvf.GetSchemaSummaries();
        Assert.Equal(2, summaries.Count);
        Assert.True(SystemTablesMetadataTvf.MatchesLike("Orders_2026", "orders\\_%"));
        Assert.False(SystemTablesMetadataTvf.MatchesLike("OrdersX2026", "orders\\_%"));
        Assert.True(tvf.RemoveTable("ANALYTICS", "ORDER_SUMMARY"));
        Assert.Null(tvf.GetTable("analytics", "order_summary"));
        Assert.Throws<ArgumentException>(() => tvf.QueryTables(" "));
    }

    [Fact]
    public void ExplainStats_AnalyzeSummaryBottlenecksAndCycleDetection()
    {
        ExplainStatsTableFunction tvf = new();
        List<PlanNodeInput> plan = new()
        {
            new("root", "HashJoin", null, null, 100, 1000, 500.0, 120.0, 90, 10, 0),
            new("left", "SeqScan", "orders", "root", 50, 5000, 300.0, 90.0, 40, 60, 1024),
            new("right", "IndexScan", "customers", "root", 100, 100, 100.0, 10.0, 50, 0, 0),
        };

        IReadOnlyList<ExplainStatRow> rows = tvf.Analyze(plan);
        Assert.Equal(3, rows.Count);
        ExplainStatRow left = rows.Single(r => r.NodeId == "left");
        Assert.Equal(1, left.Depth);
        Assert.Equal("root/left", left.Path);
        Assert.Equal(90.0, left.SelfTimeMs, 6);
        Assert.True(left.IsBottleneck);
        Assert.True(left.HasMisestimate);
        Assert.Equal(100.0, left.RowEstimateErrorFactor, 6);

        ExplainSummary summary = tvf.Summarize(rows);
        Assert.Equal(3, summary.NodeCount);
        Assert.Equal(1, summary.MaxDepth);
        Assert.Equal("left", summary.SlowestNodeId);
        Assert.Equal(1024, summary.TotalSpillBytes);
        Assert.Single(tvf.FindBottlenecks(plan));
        Assert.Equal(2, tvf.FindMisestimates(plan, 10.0).Count);
        Assert.Contains("BOTTLENECK,MISEST", tvf.FormatAsciiTable(rows));

        List<PlanNodeInput> cycle = new()
        {
            new("a", "Sort", null, "b", 10, 10, 10.0, 5.0, 1, 0),
            new("b", "Scan", "t", "a", 10, 10, 5.0, 2.0, 1, 0),
        };
        Assert.Throws<InvalidOperationException>(() => tvf.Analyze(cycle));

        List<PlanNodeInput> duplicate = new()
        {
            new("a", "Sort", null, null, 10, 10, 10.0, 5.0, 1, 0),
            new("a", "Scan", "t", null, 10, 10, 5.0, 2.0, 1, 0),
        };
        Assert.Throws<ArgumentException>(() => tvf.Analyze(duplicate));
    }
}
