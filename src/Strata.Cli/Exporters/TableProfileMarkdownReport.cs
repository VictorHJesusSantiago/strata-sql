using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Strata.Cli.Exporters
{
    public sealed record ColumnTopValue(string Value, long Count);

    public sealed record ColumnProfile(
        string Name,
        string DataType,
        long NonNullCount,
        long NullCount,
        long DistinctCount,
        string? MinValue = null,
        string? MaxValue = null,
        double? NumericMean = null,
        double? NumericStdDev = null,
        IReadOnlyList<ColumnTopValue>? TopValues = null);

    public sealed record TableProfileData(
        string TableName,
        string? Schema,
        long RowCount,
        long SizeBytes,
        DateTimeOffset CapturedAt,
        IReadOnlyList<ColumnProfile> Columns);

    public sealed record TableProfileReportOptions(
        bool IncludeTopValues = true,
        int MaxTopValues = 5,
        bool IncludeDataQualityWarnings = true,
        double HighNullThresholdPercent = 20.0,
        double LowCardinalityRatio = 0.05,
        long SkewWarningMinRows = 100);

    public sealed record ProfileQualityFinding(string ColumnName, string Severity, string Message);

    public sealed class TableProfileMarkdownReport
    {
        public string Generate(TableProfileData profile, TableProfileReportOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(profile);
            var opts = options ?? new TableProfileReportOptions();
            ValidateProfile(profile, opts);

            var findings = EvaluateFindings(profile, opts);
            var healthScore = ComputeHealthScore(profile, findings);
            var qualifiedName = string.IsNullOrWhiteSpace(profile.Schema)
                ? profile.TableName.Trim()
                : $"{profile.Schema.Trim()}.{profile.TableName.Trim()}";

            var sb = new StringBuilder();
            sb.Append("# Table Profile: `").Append(qualifiedName).AppendLine("`");
            sb.AppendLine();

            AppendSummarySection(sb, profile, healthScore);
            AppendColumnStatsSection(sb, profile);

            if (opts.IncludeTopValues && profile.Columns.Any(c => c.TopValues is { Count: > 0 }))
            {
                AppendTopValuesSection(sb, profile, opts.MaxTopValues);
            }

            if (opts.IncludeDataQualityWarnings)
            {
                AppendFindingsSection(sb, findings);
            }

            return sb.ToString().TrimEnd();
        }

        public IReadOnlyList<ProfileQualityFinding> EvaluateFindings(
            TableProfileData profile,
            TableProfileReportOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(profile);
            var opts = options ?? new TableProfileReportOptions();
            var findings = new List<ProfileQualityFinding>();

            foreach (var col in profile.Columns)
            {
                var total = col.NonNullCount + col.NullCount;
                if (total > 0 && col.NonNullCount == 0)
                {
                    findings.Add(new ProfileQualityFinding(col.Name, "Critical", "Column contains 100% NULL values."));
                    continue;
                }

                if (total > 0)
                {
                    var nullPct = (col.NullCount * 100.0) / total;
                    if (nullPct >= opts.HighNullThresholdPercent)
                    {
                        findings.Add(new ProfileQualityFinding(
                            col.Name,
                            "Warning",
                            $"High NULL rate ({nullPct.ToString("F1", CultureInfo.InvariantCulture)}%)."));
                    }
                }

                if (col.NonNullCount > 1 && col.DistinctCount == 1)
                {
                    findings.Add(new ProfileQualityFinding(
                        col.Name,
                        "Warning",
                        "Column has a single constant non-NULL value across all rows."));
                }
                else if (profile.RowCount > 0 && col.NullCount == 0 && col.DistinctCount == profile.RowCount)
                {
                    findings.Add(new ProfileQualityFinding(
                        col.Name,
                        "Info",
                        "Unique non-NULL column; potential candidate key."));
                }
                else if (col.NonNullCount >= opts.SkewWarningMinRows
                         && ((double)col.DistinctCount / col.NonNullCount) <= opts.LowCardinalityRatio)
                {
                    findings.Add(new ProfileQualityFinding(
                        col.Name,
                        "Info",
                        $"Low cardinality ({col.DistinctCount} distinct of {col.NonNullCount}); good enum/bitmap candidate."));
                }

                if (col.TopValues is { Count: > 0 } && col.NonNullCount >= opts.SkewWarningMinRows)
                {
                    var maxTop = col.TopValues.Max(tv => tv.Count);
                    var share = (maxTop * 100.0) / col.NonNullCount;
                    if (share >= 80.0 && col.DistinctCount > 1)
                    {
                        findings.Add(new ProfileQualityFinding(
                            col.Name,
                            "Warning",
                            $"Data skew detected: single value accounts for {share.ToString("F1", CultureInfo.InvariantCulture)}% of non-NULL rows."));
                    }
                }
            }

            return findings
                .OrderBy(f => SeverityRank(f.Severity))
                .ThenBy(f => f.ColumnName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public int ComputeHealthScore(TableProfileData profile, IReadOnlyList<ProfileQualityFinding> findings)
        {
            ArgumentNullException.ThrowIfNull(profile);
            ArgumentNullException.ThrowIfNull(findings);

            var score = 100;
            foreach (var finding in findings)
            {
                score -= finding.Severity switch
                {
                    "Critical" => 25,
                    "Warning" => 10,
                    _ => 0
                };
            }

            return Math.Clamp(score, 0, 100);
        }

        public static string FormatBytes(long bytes)
        {
            if (bytes < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(bytes), bytes, "Byte count cannot be negative.");
            }

            string[] units = ["B", "KB", "MB", "GB", "TB"];
            var value = (double)bytes;
            var unitIndex = 0;
            while (value >= 1024.0 && unitIndex < units.Length - 1)
            {
                value /= 1024.0;
                unitIndex++;
            }

            return unitIndex == 0
                ? $"{bytes} B"
                : $"{value.ToString("F2", CultureInfo.InvariantCulture)} {units[unitIndex]}";
        }

        private static void ValidateProfile(TableProfileData profile, TableProfileReportOptions opts)
        {
            if (string.IsNullOrWhiteSpace(profile.TableName))
            {
                throw new ArgumentException("TableName cannot be empty.", nameof(profile));
            }

            if (profile.RowCount < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(profile), profile.RowCount, "RowCount cannot be negative.");
            }

            if (profile.SizeBytes < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(profile), profile.SizeBytes, "SizeBytes cannot be negative.");
            }

            if (opts.MaxTopValues < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(opts), opts.MaxTopValues, "MaxTopValues must be at least 1.");
            }

            if (opts.HighNullThresholdPercent < 0.0 || opts.HighNullThresholdPercent > 100.0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(opts),
                    opts.HighNullThresholdPercent,
                    "HighNullThresholdPercent must be between 0 and 100.");
            }

            foreach (var col in profile.Columns)
            {
                ArgumentNullException.ThrowIfNull(col);
                if (string.IsNullOrWhiteSpace(col.Name))
                {
                    throw new ArgumentException("Column name cannot be empty.");
                }

                if (col.NonNullCount < 0 || col.NullCount < 0 || col.DistinctCount < 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(profile), $"Counts for column '{col.Name}' cannot be negative.");
                }
            }
        }

        private static void AppendSummarySection(StringBuilder sb, TableProfileData profile, int healthScore)
        {
            sb.AppendLine("## Summary");
            sb.AppendLine();
            sb.AppendLine("| Metric | Value |");
            sb.AppendLine("| --- | --- |");
            sb.Append("| Rows | ").Append(profile.RowCount.ToString("N0", CultureInfo.InvariantCulture)).AppendLine(" |");
            sb.Append("| Size | ").Append(FormatBytes(profile.SizeBytes)).AppendLine(" |");
            sb.Append("| Columns | ").Append(profile.Columns.Count.ToString(CultureInfo.InvariantCulture)).AppendLine(" |");
            sb.Append("| Health Score | ").Append(healthScore.ToString(CultureInfo.InvariantCulture)).AppendLine(" / 100 |");
            sb.Append("| Captured (UTC) | ").Append(profile.CapturedAt.UtcDateTime.ToString("u", CultureInfo.InvariantCulture)).AppendLine(" |");
            sb.AppendLine();
        }

        private static void AppendColumnStatsSection(StringBuilder sb, TableProfileData profile)
        {
            sb.AppendLine("## Column Statistics");
            sb.AppendLine();
            sb.AppendLine("| Column | Type | Null % | Distinct | Min | Max | Mean | StdDev |");
            sb.AppendLine("| --- | --- | ---: | ---: | --- | --- | ---: | ---: |");

            foreach (var col in profile.Columns)
            {
                var total = col.NonNullCount + col.NullCount;
                var nullPct = total > 0 ? (col.NullCount * 100.0) / total : 0.0;
                var meanStr = col.NumericMean.HasValue
                    ? col.NumericMean.Value.ToString("F2", CultureInfo.InvariantCulture)
                    : "-";
                var stdStr = col.NumericStdDev.HasValue
                    ? col.NumericStdDev.Value.ToString("F2", CultureInfo.InvariantCulture)
                    : "-";

                sb.Append("| `").Append(EscapeCell(col.Name)).Append("` | ")
                  .Append(EscapeCell(col.DataType)).Append(" | ")
                  .Append(nullPct.ToString("F1", CultureInfo.InvariantCulture)).Append("% | ")
                  .Append(col.DistinctCount.ToString("N0", CultureInfo.InvariantCulture)).Append(" | ")
                  .Append(EscapeCell(col.MinValue ?? "-")).Append(" | ")
                  .Append(EscapeCell(col.MaxValue ?? "-")).Append(" | ")
                  .Append(meanStr).Append(" | ")
                  .Append(stdStr).AppendLine(" |");
            }

            sb.AppendLine();
        }

        private static void AppendTopValuesSection(StringBuilder sb, TableProfileData profile, int maxTopValues)
        {
            sb.AppendLine("## Top Values");
            sb.AppendLine();
            foreach (var col in profile.Columns.Where(c => c.TopValues is { Count: > 0 }))
            {
                sb.Append("### `").Append(EscapeCell(col.Name)).AppendLine("`");
                sb.AppendLine();
                sb.AppendLine("| Value | Count | Share |");
                sb.AppendLine("| --- | ---: | ---: |");
                foreach (var tv in col.TopValues!.OrderByDescending(v => v.Count).Take(maxTopValues))
                {
                    var share = col.NonNullCount > 0 ? (tv.Count * 100.0) / col.NonNullCount : 0.0;
                    sb.Append("| ").Append(EscapeCell(tv.Value)).Append(" | ")
                      .Append(tv.Count.ToString("N0", CultureInfo.InvariantCulture)).Append(" | ")
                      .Append(share.ToString("F1", CultureInfo.InvariantCulture)).AppendLine("% |");
                }

                sb.AppendLine();
            }
        }

        private static void AppendFindingsSection(StringBuilder sb, IReadOnlyList<ProfileQualityFinding> findings)
        {
            sb.AppendLine("## Data Quality Findings");
            sb.AppendLine();
            if (findings.Count == 0)
            {
                sb.AppendLine("No data quality issues detected.");
                return;
            }

            sb.AppendLine("| Severity | Column | Message |");
            sb.AppendLine("| --- | --- | --- |");
            foreach (var finding in findings)
            {
                sb.Append("| ").Append(finding.Severity)
                  .Append(" | `").Append(EscapeCell(finding.ColumnName))
                  .Append("` | ").Append(EscapeCell(finding.Message))
                  .AppendLine(" |");
            }
        }

        private static int SeverityRank(string severity) => severity switch
        {
            "Critical" => 0,
            "Warning" => 1,
            _ => 2
        };

        private static string EscapeCell(string value)
        {
            return value
                .Replace("|", "\\|", StringComparison.Ordinal)
                .Replace("\r\n", " ", StringComparison.Ordinal)
                .Replace("\n", " ", StringComparison.Ordinal);
        }
    }
}
