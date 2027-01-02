using System;
using System.Collections.Generic;
using Strata.Core.Sql.Prepared;
using Xunit;

namespace Strata.Core.Tests.Sql.Prepared;

public sealed class PreparedAndGuardTests
{
    [Fact]
    public void Cache_PrepareGetExecuteAndLruEviction_Works()
    {
        PreparedStatementCache cache = new(capacity: 2);
        PreparedStatementEntry first = cache.Prepare("s1", "SELECT  id  FROM users WHERE id = @id; -- comment");
        Assert.Equal("SELECT id FROM users WHERE id = @id", first.NormalizedSql);
        Assert.Equal(new[] { "@id" }, first.ParameterNames);

        cache.Prepare("s2", "SELECT name FROM users WHERE id = $1");
        Assert.True(cache.TryGet("s1", out _));
        cache.Prepare("s3", "SELECT email FROM users WHERE id = ?");

        Assert.False(cache.TryGet("s2", out _));
        Assert.NotNull(cache.RecordExecution("s1"));
        Assert.Equal(1, cache.Get("s1").ExecutionCount);

        PreparedCacheStats stats = cache.GetStats();
        Assert.Equal(2, stats.Count);
        Assert.Equal(1, stats.Evictions);
        Assert.Equal(1, stats.Misses);
    }

    [Fact]
    public void Cache_DuplicateAndSchemaInvalidationAndDeallocate_Works()
    {
        PreparedStatementCache cache = new(capacity: 4);
        cache.Prepare("old_q", "SELECT * FROM items", schemaVersion: 1);
        Assert.Throws<InvalidOperationException>(() => cache.Prepare("old_q", "SELECT 1"));

        cache.PrepareOrReplace("old_q", "SELECT id FROM items", schemaVersion: 2);
        cache.Prepare("new_q", "SELECT id FROM orders", schemaVersion: 5);

        int invalidated = cache.InvalidateBySchemaVersion(3);
        Assert.Equal(1, invalidated);
        Assert.Equal(new[] { "new_q" }, cache.ListNames());
        Assert.NotNull(cache.FindByNormalizedSql("select id from orders;"));
        Assert.True(cache.Deallocate("new_q"));
        Assert.False(cache.Deallocate("missing"));
        Assert.Throws<KeyNotFoundException>(() => cache.Get("new_q"));
    }

    [Fact]
    public void Binder_NamedParameters_EscapesAndIgnoresQuotedLiterals()
    {
        ParameterBinderEngine binder = new();
        string sql = "SELECT '@ignored', name FROM users WHERE name = @name AND active = :active AND id = @id";
        Dictionary<string, object?> args = new()
        {
            ["name"] = "O'Brien",
            ["active"] = true,
            ["id"] = 42
        };

        ParameterBindResult result = binder.Bind(sql, args, strictUnused: true);
        Assert.Equal(ParameterBindingMode.Named, result.Mode);
        Assert.Contains("'@ignored'", result.Sql);
        Assert.Contains("'O''Brien'", result.Sql);
        Assert.Contains("TRUE", result.Sql);
        Assert.Contains("42", result.Sql);
        Assert.Equal(3, result.BoundParameters.Count);
    }

    [Fact]
    public void Binder_PositionalAndAutoAndTypes_Works()
    {
        ParameterBinderEngine binder = new();
        Guid guid = Guid.Parse("11111111-2222-3333-4444-555555555555");
        byte[] payload = new byte[] { 0xDE, 0xAD };
        ParameterBindResult pos = binder.BindPositional(
            "INSERT INTO t VALUES (?, ?, ?, $4, $2)",
            new object?[] { null, guid, payload, 12.5m });

        Assert.Contains("NULL", pos.Sql);
        Assert.Contains("'11111111-2222-3333-4444-555555555555'", pos.Sql);
        Assert.Contains("X'DEAD'", pos.Sql);
        Assert.Contains("12.5", pos.Sql);

        ParameterBindResult auto = binder.BindAuto("SELECT * FROM t WHERE x = ?", positionalParameters: new object?[] { 7 });
        Assert.Equal("SELECT * FROM t WHERE x = 7", auto.Sql);
        Assert.Throws<ArgumentException>(() => binder.BindAuto("SELECT * FROM t WHERE a = @a AND b = ?"));
        Assert.Throws<ArgumentException>(() => ParameterBinderEngine.FormatLiteral(double.NaN));
        Assert.Throws<ArgumentException>(() => binder.Bind("SELECT @missing", new Dictionary<string, object?>()));
    }

    [Fact]
    public void Guard_DetectsInjectionsAndAllowsSafeQueries()
    {
        SqlInjectionPatternGuard guard = new();
        InjectionScanResult safe = guard.Scan("SELECT id, name FROM users WHERE name = 'OR 1=1'");
        Assert.True(safe.IsSafe);
        Assert.Equal(InjectionRiskLevel.None, safe.HighestRisk);

        Assert.False(guard.Scan("SELECT * FROM users; DROP TABLE users").IsSafe);
        Assert.False(guard.Scan("SELECT * FROM users WHERE 1=1 OR 1=1").IsSafe);
        Assert.False(guard.Scan("SELECT id FROM users UNION SELECT password FROM admin").IsSafe);
        Assert.False(guard.Scan("SELECT SLEEP(5)").IsSafe);
        Assert.False(guard.Scan("SELECT 0x61646d696e").IsSafe);
        Assert.False(guard.Scan("SELECT CHAR(65, 66, 67)").IsSafe);
        Assert.Throws<InvalidOperationException>(() => guard.AssertSafe("SELECT * FROM users -- drop"));

        SqlInjectionPatternGuard permissive = new(new SqlInjectionGuardOptions(AllowUnionSelect: true, AllowComments: true));
        Assert.True(permissive.Scan("SELECT id FROM a UNION SELECT id FROM b -- ok").IsSafe);
    }

    [Fact]
    public void Guard_ScanInputValue_CatchesPayloads()
    {
        SqlInjectionPatternGuard guard = new();
        Assert.True(guard.ScanInputValue("username", "alice_123").IsSafe);
        Assert.False(guard.ScanInputValue("username", "admin'--").IsSafe);
        Assert.False(guard.ScanInputValue("filter", "a' OR '1'='1").IsSafe);
        Assert.False(guard.ScanInputValue("q", "x\0y").IsSafe);
    }

    [Fact]
    public void PrettyPrinter_FormatsMinifiesAndChecksParentheses()
    {
        SqlFormattingPrettyPrinter printer = new(new SqlFormatOptions(IndentSize: 2, MaxInlineColumns: 2, TrailingSemicolon: true));
        string raw = "select a, b, c from users inner join orders on users.id = orders.user_id where a = 1 and b in (select x from t) order by a desc";
        string formatted = printer.Format(raw);

        Assert.Contains("SELECT a,\n  b,\n  c", formatted);
        Assert.Contains("\nFROM users", formatted);
        Assert.Contains("\nINNER JOIN orders", formatted);
        Assert.Contains("\nWHERE a = 1\n  AND b IN (\n  SELECT x", formatted);
        Assert.EndsWith(";", formatted);

        Assert.Equal("select a from users", printer.Minify("select   a\n  from users; -- trailing"));
        Assert.True(SqlFormattingPrettyPrinter.HasBalancedParentheses("SELECT (1 + (2 * 3))"));
        Assert.False(SqlFormattingPrettyPrinter.HasBalancedParentheses("SELECT (1 + 2"));
        Assert.Throws<ArgumentException>(() => printer.Format("   "));
    }

    [Fact]
    public void MultiRowInsertExpander_ParsesExpandsAndBuilds()
    {
        MultiRowInsertExpander expander = new();
        string sql = "INSERT INTO public.users (id, name, note) VALUES (1, 'Alice', 'a, b'), (2, COALESCE(NULL, 'Bob'), 'hi'), (3, 'O''Connor', 'ok') ON CONFLICT (id) DO NOTHING RETURNING id";

        ParsedMultiRowInsert parsed = expander.Parse(sql);
        Assert.Equal("public.users", parsed.TableName);
        Assert.Equal(3, parsed.Columns.Count);
        Assert.Equal(3, parsed.Rows.Count);
        Assert.Equal("ON CONFLICT (id) DO NOTHING", parsed.ConflictClause);
        Assert.Equal("RETURNING id", parsed.ReturningClause);

        IReadOnlyList<string> singles = expander.ExpandToSingleRowInserts(sql);
        Assert.Equal(3, singles.Count);
        Assert.Contains("VALUES (1, 'Alice', 'a, b')", singles[0]);

        ExpandedInsertBatch batch = expander.ExpandToBatches(sql, maxRowsPerBatch: 2);
        Assert.Equal(2, batch.BatchCount);
        Assert.Equal(3, batch.RowCount);

        string parameterized = expander.BuildParameterizedInsert("users", new[] { "id", "name" }, 2, useNumberedPlaceholders: true);
        Assert.Equal("INSERT INTO users (id, name) VALUES ($1, $2), ($3, $4)", parameterized);

        Assert.Throws<FormatException>(() => expander.Parse("INSERT INTO t (a, b) VALUES (1)"));
        Assert.Throws<ArgumentOutOfRangeException>(() => expander.ExpandToBatches(sql, 0));
    }
}
