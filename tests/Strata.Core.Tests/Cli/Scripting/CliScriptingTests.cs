using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using Strata.Cli.Scripting;
using Xunit;

namespace Strata.Core.Tests.Cli.Scripting;

public sealed class CliScriptingTests
{
    [Fact]
    public void BatchExecutor_SplitsStatementsRespectingQuotesCommentsAndGo()
    {
        BatchSqlFileExecutor executor = new BatchSqlFileExecutor();
        string sql = """
            -- comment with ; semicolon
            SELECT 'a;b' AS s, "c;d" AS q;
            /* nested /* ; */ block */
            SELECT 2
            GO
            SELECT 3;
            """;

        IReadOnlyList<ParsedSqlStatement> statements = executor.SplitStatements(sql);

        Assert.Equal(3, statements.Count);
        Assert.Equal(2, statements[0].StartLine);
        Assert.Contains("'a;b'", statements[0].Text, StringComparison.Ordinal);
        Assert.Contains("SELECT 2", statements[1].Text, StringComparison.Ordinal);
        Assert.Equal("SELECT 3", statements[2].Text);
    }

    [Fact]
    public void BatchExecutor_StopOnErrorSkipsRemainingStatements()
    {
        BatchSqlFileExecutor executor = new BatchSqlFileExecutor(new BatchExecutionOptions(StopOnError: true));
        string sql = "SELECT 1; BAD SQL; SELECT 3;";

        BatchExecutionReport report = executor.ExecuteScript(sql, (stmt, _) =>
            stmt.StartsWith("BAD", StringComparison.Ordinal)
                ? new StatementExecutionOutcome(false, 0, "Syntax error")
                : new StatementExecutionOutcome(true, 1));

        Assert.False(report.AllSucceeded);
        Assert.Equal(1, report.SucceededCount);
        Assert.Equal(1, report.FailedCount);
        Assert.Equal(1, report.SkippedCount);
        Assert.Equal(StatementExecutionStatus.Skipped, report.Entries[2].Status);
    }

    [Fact]
    public void BatchExecutor_ExecutesFileAndThrowsWhenMissing()
    {
        BatchSqlFileExecutor executor = new BatchSqlFileExecutor();
        string tempPath = Path.Combine(Path.GetTempPath(), $"strata_test_{Guid.NewGuid():N}.sql");
        try
        {
            File.WriteAllText(tempPath, "INSERT INTO t VALUES (1); SELECT * FROM t;");
            BatchExecutionReport report = executor.ExecuteFile(
                tempPath,
                (_, _) => new StatementExecutionOutcome(true, 1));

            Assert.True(report.AllSucceeded);
            Assert.Equal(2, report.SucceededCount);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }

        Assert.Throws<FileNotFoundException>(() =>
            executor.ExecuteFile(tempPath, (_, _) => new StatementExecutionOutcome(true)));
    }

    [Fact]
    public void BatchExecutor_RespectsMaxStatementsLimit()
    {
        BatchSqlFileExecutor executor = new BatchSqlFileExecutor(new BatchExecutionOptions(MaxStatements: 2));
        Assert.Throws<InvalidOperationException>(() =>
            executor.SplitStatements("SELECT 1; SELECT 2; SELECT 3;"));
    }

    [Fact]
    public void ParameterEngine_SubstitutesNamedAndDefaultsWhileIgnoringQuotesAndCasts()
    {
        ParameterSubstitutionEngine engine = new ParameterSubstitutionEngine(
            new SubstitutionOptions(QuoteStringValues: true));

        string template = "SELECT '${skip}', :name::text, ${limit:25}, $${literal} -- :ignored";
        Dictionary<string, object?> parameters = new Dictionary<string, object?>
        {
            ["name"] = "O'Reilly"
        };

        SubstitutionResult result = engine.Substitute(template, parameters);

        Assert.Equal("SELECT '${skip}', 'O''Reilly'::text, 25, ${literal} -- :ignored", result.Sql);
        Assert.Equal(2, result.ReplacementCount);
        Assert.Empty(result.UnresolvedParameters);
    }

    [Fact]
    public void ParameterEngine_MissingParameterBehaviorsAndValidation()
    {
        ParameterSubstitutionEngine strict = new ParameterSubstitutionEngine(
            new SubstitutionOptions(MissingParameterBehavior.Throw));
        Assert.Throws<KeyNotFoundException>(() =>
            strict.Substitute("SELECT :missing", new Dictionary<string, object?>()));

        ParameterSubstitutionEngine nullify = new ParameterSubstitutionEngine(
            new SubstitutionOptions(MissingParameterBehavior.ReplaceWithNull));
        SubstitutionResult res = nullify.Substitute(
            "SELECT :missing, ${other}",
            new Dictionary<string, object?>());

        Assert.Equal("SELECT NULL, NULL", res.Sql);
        Assert.Equal(2, res.UnresolvedParameters.Count);
        Assert.Throws<FormatException>(() =>
            strict.Substitute("SELECT ${unclosed", new Dictionary<string, object?>()));
    }

    [Fact]
    public void ParameterEngine_ExtractParameterNamesReturnsDistinctPlaceholders()
    {
        ParameterSubstitutionEngine engine = new ParameterSubstitutionEngine();
        IReadOnlyList<string> names = engine.ExtractParameterNames(
            "SELECT :id, ${name}, :id, '${ignored}' FROM t WHERE x = :code::int");

        Assert.Equal(new[] { "id", "name", "code" }, names);
    }

    [Fact]
    public void TimingRenderer_FormatsDurationsStatusAndSummary()
    {
        TimingStopwatchRenderer renderer = new TimingStopwatchRenderer(10);

        Assert.EndsWith("us", renderer.FormatDuration(TimeSpan.FromTicks(2500)), StringComparison.Ordinal);
        Assert.Equal("12.50 ms", renderer.FormatDuration(TimeSpan.FromMilliseconds(12.5)));
        Assert.Equal("2.50 s", renderer.FormatDuration(TimeSpan.FromSeconds(2.5)));
        Assert.Contains("1m 30.0s", renderer.FormatDuration(TimeSpan.FromSeconds(90)), StringComparison.Ordinal);
        Assert.Contains("OK, 100 rows", renderer.RenderStatusLine(100, TimeSpan.FromMilliseconds(100)), StringComparison.Ordinal);
        Assert.Throws<ArgumentOutOfRangeException>(() => renderer.FormatDuration(TimeSpan.FromSeconds(-1)));

        TimingSample[] samples =
        {
            new TimingSample("q1", TimeSpan.FromMilliseconds(10), 10),
            new TimingSample("q2", TimeSpan.FromMilliseconds(20), 20),
            new TimingSample("q3", TimeSpan.FromMilliseconds(30), 30),
            new TimingSample("q4", TimeSpan.FromMilliseconds(100), 40)
        };

        TimingSummary summary = renderer.ComputeSummary(samples);
        Assert.Equal(4, summary.SampleCount);
        Assert.Equal(100, summary.TotalRows);
        Assert.Equal(TimeSpan.FromMilliseconds(10), summary.Min);
        Assert.Equal(TimeSpan.FromMilliseconds(100), summary.Max);
        Assert.Contains("Total:", renderer.RenderReportTable(samples), StringComparison.Ordinal);
    }

    [Fact]
    public void AssertionChecker_ParsesAndEvaluatesAllDirectiveKinds()
    {
        AssertionDirectiveChecker checker = new AssertionDirectiveChecker();
        string script = """
            -- @assert no_error
            -- @assert rows == 2
            -- @assert columns >= 2
            -- @assert elapsed_ms < 50
            -- @assert contains "Alice"
            -- @assert not_contains "Error"
            -- @assert cell [1,0] == "Bob"
            SELECT name, age FROM users;
            """;

        ExecutionSnapshot snapshot = new ExecutionSnapshot(
            RowCount: 2,
            ColumnCount: 2,
            OutputText: "Alice, 30\nBob, 25",
            ElapsedMilliseconds: 12.4,
            Rows: new[]
            {
                new string?[] { "Alice", "30" },
                new string?[] { "Bob", "25" }
            });

        AssertionReport report = checker.ParseAndEvaluate(script, snapshot);
        Assert.True(report.AllPassed);
        Assert.Equal(7, report.PassedCount);
        Assert.Equal(0, report.FailedCount);
    }

    [Fact]
    public void AssertionChecker_ReportsFailuresAndRejectsMalformedDirective()
    {
        AssertionDirectiveChecker checker = new AssertionDirectiveChecker();
        ExecutionSnapshot snapshot = new ExecutionSnapshot(1, 1, "hello", 10.0, ErrorMessage: "boom");

        AssertionReport report = checker.ParseAndEvaluate(
            "-- @assert no_error\n-- @assert rows == 5\n-- @assert error",
            snapshot);

        Assert.False(report.AllPassed);
        Assert.Equal(1, report.PassedCount);
        Assert.Equal(2, report.FailedCount);
        Assert.Throws<FormatException>(() => checker.ParseDirectives("-- @assert bogus syntax"));
    }

    [Fact]
    public void SnapshotComparator_HandlesNormalizationMaskingAndDiffFormatting()
    {
        SnapshotMaskRule[] masks =
        {
            new SnapshotMaskRule(new Regex(@"\d+\.\d+ ms"), "<TIME>")
        };
        OutputSnapshotComparator comparator = new OutputSnapshotComparator(
            new SnapshotComparisonOptions(
                NormalizeLineEndings: true,
                TrimTrailingWhitespace: true,
                IgnoreBlankLines: true,
                MaskRules: masks));

        SnapshotComparisonResult match = comparator.Compare(
            "row1  \r\n\r\nTime: 12.34 ms",
            "row1\nTime: 99.01 ms");
        Assert.True(match.IsMatch);
        Assert.Equal("Snapshots match.", comparator.FormatDiff(match));

        SnapshotComparisonResult mismatch = comparator.Compare("a\nb\nc\nd", "a\nB\nc\ne");
        Assert.False(mismatch.IsMatch);
        Assert.Equal(2, mismatch.AddedCount);
        Assert.Equal(2, mismatch.RemovedCount);
        Assert.Equal(2, mismatch.FirstMismatchLine);
        string diff = comparator.FormatDiff(mismatch, contextLines: 1);
        Assert.Contains("- b", diff, StringComparison.Ordinal);
        Assert.Contains("+ B", diff, StringComparison.Ordinal);
        Assert.Contains("+ e", diff, StringComparison.Ordinal);
    }
}
