using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Strata.Cli.Scripting;

public enum AssertionKind
{
    RowCount,
    ColumnCount,
    Contains,
    NotContains,
    ExpectError,
    ExpectNoError,
    ElapsedMs,
    CellEquals
}

public sealed record AssertionDirective(
    AssertionKind Kind,
    int LineNumber,
    string RawText,
    string Operator = "==",
    string ExpectedValue = "",
    int RowIndex = -1,
    int ColumnIndex = -1);

public sealed record ExecutionSnapshot(
    int RowCount,
    int ColumnCount,
    string OutputText,
    double ElapsedMilliseconds,
    string? ErrorMessage = null,
    IReadOnlyList<IReadOnlyList<string?>>? Rows = null);

public sealed record AssertionCheckResult(
    AssertionDirective Directive,
    bool Passed,
    string ActualValue,
    string? FailureReason);

public sealed record AssertionReport(IReadOnlyList<AssertionCheckResult> Results)
{
    public int PassedCount => Results.Count(r => r.Passed);
    public int FailedCount => Results.Count(r => !r.Passed);
    public bool AllPassed => FailedCount == 0;
}

public sealed class AssertionDirectiveChecker
{
    private const string Prefix = "@assert";

    private static readonly Regex NumericDirectiveRegex = new Regex(
        @"^(rows|columns|elapsed_ms)\s*(==|!=|>=|<=|>|<)\s*(-?\d+(?:\.\d+)?)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex TextDirectiveRegex = new Regex(
        @"^(contains|not_contains)\s+""((?:\\.|[^""])*)""$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex CellDirectiveRegex = new Regex(
        @"^cell\s*\[\s*(\d+)\s*,\s*(\d+)\s*\]\s*==\s*""((?:\\.|[^""])*)""$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public IReadOnlyList<AssertionDirective> ParseDirectives(string scriptText)
    {
        ArgumentNullException.ThrowIfNull(scriptText);

        List<AssertionDirective> directives = new List<AssertionDirective>();
        string[] lines = scriptText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

        for (int i = 0; i < lines.Length; i++)
        {
            string trimmed = lines[i].Trim();
            if (!trimmed.StartsWith("--", StringComparison.Ordinal))
            {
                continue;
            }

            string commentBody = trimmed.Substring(2).Trim();
            if (!commentBody.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string expression = commentBody.Substring(Prefix.Length).Trim();
            if (expression.Length == 0)
            {
                throw new FormatException($"Empty @assert directive on line {i + 1}.");
            }

            directives.Add(ParseSingleDirective(expression, i + 1, trimmed));
        }

        return directives;
    }

    public AssertionReport Evaluate(
        IReadOnlyList<AssertionDirective> directives,
        ExecutionSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(directives);
        ArgumentNullException.ThrowIfNull(snapshot);

        List<AssertionCheckResult> results = new List<AssertionCheckResult>(directives.Count);
        foreach (AssertionDirective directive in directives)
        {
            results.Add(EvaluateSingle(directive, snapshot));
        }

        return new AssertionReport(results);
    }

    public AssertionReport ParseAndEvaluate(string scriptText, ExecutionSnapshot snapshot)
    {
        IReadOnlyList<AssertionDirective> directives = ParseDirectives(scriptText);
        return Evaluate(directives, snapshot);
    }

    private static AssertionDirective ParseSingleDirective(string expression, int lineNumber, string raw)
    {
        if (expression.Equals("error", StringComparison.OrdinalIgnoreCase))
        {
            return new AssertionDirective(AssertionKind.ExpectError, lineNumber, raw);
        }

        if (expression.Equals("no_error", StringComparison.OrdinalIgnoreCase))
        {
            return new AssertionDirective(AssertionKind.ExpectNoError, lineNumber, raw);
        }

        Match numericMatch = NumericDirectiveRegex.Match(expression);
        if (numericMatch.Success)
        {
            string metric = numericMatch.Groups[1].Value.ToLowerInvariant();
            AssertionKind kind = metric switch
            {
                "rows" => AssertionKind.RowCount,
                "columns" => AssertionKind.ColumnCount,
                "elapsed_ms" => AssertionKind.ElapsedMs,
                _ => throw new FormatException($"Unknown metric '{metric}' on line {lineNumber}.")
            };

            return new AssertionDirective(
                kind,
                lineNumber,
                raw,
                numericMatch.Groups[2].Value,
                numericMatch.Groups[3].Value);
        }

        Match textMatch = TextDirectiveRegex.Match(expression);
        if (textMatch.Success)
        {
            string keyword = textMatch.Groups[1].Value.ToLowerInvariant();
            AssertionKind kind = keyword == "contains" ? AssertionKind.Contains : AssertionKind.NotContains;
            string expected = Unescape(textMatch.Groups[2].Value);
            return new AssertionDirective(kind, lineNumber, raw, "==", expected);
        }

        Match cellMatch = CellDirectiveRegex.Match(expression);
        if (cellMatch.Success)
        {
            int row = int.Parse(cellMatch.Groups[1].Value, CultureInfo.InvariantCulture);
            int col = int.Parse(cellMatch.Groups[2].Value, CultureInfo.InvariantCulture);
            string expected = Unescape(cellMatch.Groups[3].Value);
            return new AssertionDirective(AssertionKind.CellEquals, lineNumber, raw, "==", expected, row, col);
        }

        throw new FormatException($"Invalid @assert directive on line {lineNumber}: '{expression}'.");
    }

    private static AssertionCheckResult EvaluateSingle(AssertionDirective directive, ExecutionSnapshot snapshot)
    {
        return directive.Kind switch
        {
            AssertionKind.ExpectError => EvaluateExpectError(directive, snapshot),
            AssertionKind.ExpectNoError => EvaluateExpectNoError(directive, snapshot),
            AssertionKind.RowCount => EvaluateNumeric(directive, snapshot.RowCount),
            AssertionKind.ColumnCount => EvaluateNumeric(directive, snapshot.ColumnCount),
            AssertionKind.ElapsedMs => EvaluateNumeric(directive, snapshot.ElapsedMilliseconds),
            AssertionKind.Contains => EvaluateContains(directive, snapshot.OutputText, expectPresent: true),
            AssertionKind.NotContains => EvaluateContains(directive, snapshot.OutputText, expectPresent: false),
            AssertionKind.CellEquals => EvaluateCell(directive, snapshot),
            _ => new AssertionCheckResult(directive, false, "unknown", "Unsupported assertion kind.")
        };
    }

    private static AssertionCheckResult EvaluateExpectError(AssertionDirective d, ExecutionSnapshot s)
    {
        bool hasError = !string.IsNullOrEmpty(s.ErrorMessage);
        return hasError
            ? new AssertionCheckResult(d, true, s.ErrorMessage!, null)
            : new AssertionCheckResult(d, false, "no error", "Expected execution error, but none occurred.");
    }

    private static AssertionCheckResult EvaluateExpectNoError(AssertionDirective d, ExecutionSnapshot s)
    {
        bool hasError = !string.IsNullOrEmpty(s.ErrorMessage);
        return !hasError
            ? new AssertionCheckResult(d, true, "no error", null)
            : new AssertionCheckResult(d, false, s.ErrorMessage!, $"Unexpected error: {s.ErrorMessage}");
    }

    private static AssertionCheckResult EvaluateNumeric(AssertionDirective d, double actual)
    {
        double expected = double.Parse(d.ExpectedValue, CultureInfo.InvariantCulture);
        bool passed = d.Operator switch
        {
            "==" => Math.Abs(actual - expected) < 1e-9,
            "!=" => Math.Abs(actual - expected) >= 1e-9,
            ">" => actual > expected,
            ">=" => actual >= expected,
            "<" => actual < expected,
            "<=" => actual <= expected,
            _ => false
        };

        string actualText = actual.ToString(CultureInfo.InvariantCulture);
        string? reason = passed ? null : $"Expected {actualText} {d.Operator} {d.ExpectedValue}.";
        return new AssertionCheckResult(d, passed, actualText, reason);
    }

    private static AssertionCheckResult EvaluateContains(AssertionDirective d, string text, bool expectPresent)
    {
        bool found = text.Contains(d.ExpectedValue, StringComparison.Ordinal);
        bool passed = expectPresent ? found : !found;
        string? reason = passed
            ? null
            : expectPresent
                ? $"Output did not contain '{d.ExpectedValue}'."
                : $"Output unexpectedly contained '{d.ExpectedValue}'.";
        return new AssertionCheckResult(d, passed, found ? "found" : "not found", reason);
    }

    private static AssertionCheckResult EvaluateCell(AssertionDirective d, ExecutionSnapshot s)
    {
        if (s.Rows is null || d.RowIndex < 0 || d.RowIndex >= s.Rows.Count)
        {
            return new AssertionCheckResult(d, false, "<out of range>", $"Row index {d.RowIndex} is out of range.");
        }

        IReadOnlyList<string?> row = s.Rows[d.RowIndex];
        if (d.ColumnIndex < 0 || d.ColumnIndex >= row.Count)
        {
            return new AssertionCheckResult(d, false, "<out of range>", $"Column index {d.ColumnIndex} is out of range.");
        }

        string actual = row[d.ColumnIndex] ?? "NULL";
        bool passed = string.Equals(actual, d.ExpectedValue, StringComparison.Ordinal);
        string? reason = passed ? null : $"Expected cell [{d.RowIndex},{d.ColumnIndex}] to be '{d.ExpectedValue}', got '{actual}'.";
        return new AssertionCheckResult(d, passed, actual, reason);
    }

    private static string Unescape(string raw) =>
        raw.Replace("\\\"", "\"", StringComparison.Ordinal)
           .Replace("\\n", "\n", StringComparison.Ordinal)
           .Replace("\\t", "\t", StringComparison.Ordinal)
           .Replace("\\\\", "\\", StringComparison.Ordinal);
}
