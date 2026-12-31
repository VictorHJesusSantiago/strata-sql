using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Strata.Cli.Scripting;

public enum DiffLineKind
{
    Equal,
    Added,
    Removed
}

public sealed record DiffLine(
    DiffLineKind Kind,
    int? ExpectedLineNumber,
    int? ActualLineNumber,
    string Content);

public sealed record SnapshotMaskRule(Regex Pattern, string Replacement);

public sealed record SnapshotComparisonOptions(
    bool NormalizeLineEndings = true,
    bool TrimTrailingWhitespace = true,
    bool IgnoreBlankLines = false,
    bool IgnoreCase = false,
    IReadOnlyList<SnapshotMaskRule>? MaskRules = null);

public sealed record SnapshotComparisonResult(
    bool IsMatch,
    string NormalizedExpected,
    string NormalizedActual,
    IReadOnlyList<DiffLine> DiffLines,
    int AddedCount,
    int RemovedCount,
    int? FirstMismatchLine);

public sealed class OutputSnapshotComparator
{
    private readonly SnapshotComparisonOptions _options;

    public OutputSnapshotComparator(SnapshotComparisonOptions? options = null)
    {
        _options = options ?? new SnapshotComparisonOptions();
    }

    public SnapshotComparisonResult Compare(string expected, string actual)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(actual);

        string[] expectedLines = NormalizeLines(expected);
        string[] actualLines = NormalizeLines(actual);

        StringComparison comparison = _options.IgnoreCase
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        List<DiffLine> diff = ComputeLcsDiff(expectedLines, actualLines, comparison);
        int added = 0;
        int removed = 0;
        int? firstMismatch = null;

        for (int i = 0; i < diff.Count; i++)
        {
            DiffLine line = diff[i];
            if (line.Kind == DiffLineKind.Added)
            {
                added++;
                firstMismatch ??= line.ActualLineNumber ?? (i + 1);
            }
            else if (line.Kind == DiffLineKind.Removed)
            {
                removed++;
                firstMismatch ??= line.ExpectedLineNumber ?? (i + 1);
            }
        }

        return new SnapshotComparisonResult(
            IsMatch: added == 0 && removed == 0,
            NormalizedExpected: string.Join('\n', expectedLines),
            NormalizedActual: string.Join('\n', actualLines),
            DiffLines: diff,
            AddedCount: added,
            RemovedCount: removed,
            FirstMismatchLine: firstMismatch);
    }

    public string FormatDiff(SnapshotComparisonResult result, int contextLines = 2)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (contextLines < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(contextLines), "Context lines cannot be negative.");
        }

        if (result.IsMatch)
        {
            return "Snapshots match.";
        }

        bool[] include = new bool[result.DiffLines.Count];
        for (int i = 0; i < result.DiffLines.Count; i++)
        {
            if (result.DiffLines[i].Kind == DiffLineKind.Equal)
            {
                continue;
            }

            int start = Math.Max(0, i - contextLines);
            int end = Math.Min(result.DiffLines.Count - 1, i + contextLines);
            for (int j = start; j <= end; j++)
            {
                include[j] = true;
            }
        }

        StringBuilder sb = new StringBuilder();
        sb.AppendLine($"Snapshot mismatch (+{result.AddedCount} -{result.RemovedCount}):");
        bool skipping = false;

        for (int i = 0; i < result.DiffLines.Count; i++)
        {
            if (!include[i])
            {
                if (!skipping)
                {
                    sb.AppendLine("  ...");
                    skipping = true;
                }
                continue;
            }

            skipping = false;
            DiffLine line = result.DiffLines[i];
            char prefix = line.Kind switch
            {
                DiffLineKind.Added => '+',
                DiffLineKind.Removed => '-',
                _ => ' '
            };
            sb.Append(prefix).Append(' ').AppendLine(line.Content);
        }

        return sb.ToString().TrimEnd();
    }

    private string[] NormalizeLines(string text)
    {
        string normalized = _options.NormalizeLineEndings
            ? text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal)
            : text;

        if (_options.MaskRules is not null)
        {
            foreach (SnapshotMaskRule rule in _options.MaskRules)
            {
                normalized = rule.Pattern.Replace(normalized, rule.Replacement);
            }
        }

        IEnumerable<string> lines = normalized.Split('\n');
        if (_options.TrimTrailingWhitespace)
        {
            lines = lines.Select(line => line.TrimEnd(' ', '\t'));
        }

        if (_options.IgnoreBlankLines)
        {
            lines = lines.Where(line => line.Length > 0);
        }

        return lines.ToArray();
    }

    private static List<DiffLine> ComputeLcsDiff(
        string[] expected,
        string[] actual,
        StringComparison comparison)
    {
        int m = expected.Length;
        int n = actual.Length;
        int[,] dp = new int[m + 1, n + 1];

        for (int i = m - 1; i >= 0; i--)
        {
            for (int j = n - 1; j >= 0; j--)
            {
                if (string.Equals(expected[i], actual[j], comparison))
                {
                    dp[i, j] = dp[i + 1, j + 1] + 1;
                }
                else
                {
                    dp[i, j] = Math.Max(dp[i + 1, j], dp[i, j + 1]);
                }
            }
        }

        List<DiffLine> diff = new List<DiffLine>(m + n);
        int ei = 0;
        int ai = 0;

        while (ei < m && ai < n)
        {
            if (string.Equals(expected[ei], actual[ai], comparison))
            {
                diff.Add(new DiffLine(DiffLineKind.Equal, ei + 1, ai + 1, expected[ei]));
                ei++;
                ai++;
            }
            else if (dp[ei + 1, ai] >= dp[ei, ai + 1])
            {
                diff.Add(new DiffLine(DiffLineKind.Removed, ei + 1, null, expected[ei]));
                ei++;
            }
            else
            {
                diff.Add(new DiffLine(DiffLineKind.Added, null, ai + 1, actual[ai]));
                ai++;
            }
        }

        while (ei < m)
        {
            diff.Add(new DiffLine(DiffLineKind.Removed, ei + 1, null, expected[ei]));
            ei++;
        }

        while (ai < n)
        {
            diff.Add(new DiffLine(DiffLineKind.Added, null, ai + 1, actual[ai]));
            ai++;
        }

        return diff;
    }
}
