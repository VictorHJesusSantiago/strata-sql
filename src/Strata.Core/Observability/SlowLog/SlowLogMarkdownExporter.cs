using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Strata.Core.Observability.SlowLog;

public sealed record MarkdownExportOptions(
    string Title = "Slow Query Observability Report",
    int MaxSlowQueries = 20,
    int MaxTopQueries = 10,
    int MaxRegressions = 15,
    int MaxPlanFlips = 15,
    int MaxSqlLength = 120,
    bool IncludeSummarySection = true,
    bool IncludeTimestamps = true,
    TopNMetric RankingMetric = TopNMetric.TotalDuration)
{
    public void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Title);

        if (MaxSlowQueries < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxSlowQueries), "Limit cannot be negative.");
        }

        if (MaxTopQueries < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxTopQueries), "Limit cannot be negative.");
        }

        if (MaxRegressions < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxRegressions), "Limit cannot be negative.");
        }

        if (MaxPlanFlips < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxPlanFlips), "Limit cannot be negative.");
        }

        if (MaxSqlLength < 10)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxSqlLength), "Max SQL length must be at least 10 characters.");
        }
    }
}

public sealed class SlowLogMarkdownExporter
{
    private readonly MarkdownExportOptions _options;

    public SlowLogMarkdownExporter(MarkdownExportOptions? options = null)
    {
        _options = options ?? new MarkdownExportOptions();
        _options.Validate();
    }

    public MarkdownExportOptions Options => _options;

    public string ExportFromComponents(
        SlowQueryRingBuffer buffer,
        TopNQueryAggregator? aggregator = null,
        ExecutionRegressionDetector? detector = null,
        PlanFlipAlertMonitor? flipMonitor = null,
        DateTimeOffset? generatedAt = null)
    {
        ArgumentNullException.ThrowIfNull(buffer);

        IReadOnlyList<SlowQueryEntry> slowEntries = buffer.GetLatest(_options.MaxSlowQueries);
        IReadOnlyList<QueryAggregateSummary>? topQueries = aggregator?.GetTopN(_options.MaxTopQueries, _options.RankingMetric);
        IReadOnlyList<RegressionReport>? regressions = detector?.GetRecentRegressions(_options.MaxRegressions);
        IReadOnlyList<PlanFlipAlert>? planFlips = flipMonitor?.GetAlerts(maxCount: _options.MaxPlanFlips);

        return ExportReport(slowEntries, topQueries, regressions, planFlips, generatedAt);
    }

    public string ExportReport(
        IReadOnlyList<SlowQueryEntry> slowQueries,
        IReadOnlyList<QueryAggregateSummary>? topQueries = null,
        IReadOnlyList<RegressionReport>? regressions = null,
        IReadOnlyList<PlanFlipAlert>? planFlips = null,
        DateTimeOffset? generatedAt = null)
    {
        ArgumentNullException.ThrowIfNull(slowQueries);

        var sb = new StringBuilder();
        sb.Append("# ").AppendLine(_options.Title);
        sb.AppendLine();

        if (_options.IncludeTimestamps)
        {
            DateTimeOffset ts = generatedAt ?? DateTimeOffset.UtcNow;
            sb.Append("_Generated: ").Append(ts.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture)).AppendLine("_");
            sb.AppendLine();
        }

        if (_options.IncludeSummarySection)
        {
            AppendSummary(sb, slowQueries, topQueries, regressions, planFlips);
        }

        AppendSlowQueriesSection(sb, slowQueries);

        if (topQueries is not null && topQueries.Count > 0 && _options.MaxTopQueries > 0)
        {
            AppendTopQueriesSection(sb, topQueries);
        }

        if (regressions is not null && regressions.Count > 0 && _options.MaxRegressions > 0)
        {
            AppendRegressionsSection(sb, regressions);
        }

        if (planFlips is not null && planFlips.Count > 0 && _options.MaxPlanFlips > 0)
        {
            AppendPlanFlipsSection(sb, planFlips);
        }

        return sb.ToString();
    }

    private static void AppendSummary(
        StringBuilder sb,
        IReadOnlyList<SlowQueryEntry> slowQueries,
        IReadOnlyList<QueryAggregateSummary>? topQueries,
        IReadOnlyList<RegressionReport>? regressions,
        IReadOnlyList<PlanFlipAlert>? planFlips)
    {
        double maxDuration = slowQueries.Count > 0 ? slowQueries.Max(q => q.DurationMs) : 0.0;
        long totalBytes = slowQueries.Sum(q => q.BytesScanned);
        int criticalRegressions = regressions?.Count(r => r.Severity == RegressionSeverity.Critical) ?? 0;
        int oscillatingFlips = planFlips?.Count(f => f.IsOscillating) ?? 0;

        sb.AppendLine("## Summary");
        sb.AppendLine();
        sb.Append("- **Slow Query Samples:** ").AppendLine(slowQueries.Count.ToString(CultureInfo.InvariantCulture));
        sb.Append("- **Peak Duration:** ").AppendLine(FormatDuration(maxDuration));
        sb.Append("- **Total Bytes Scanned (Window):** ").AppendLine(FormatBytes(totalBytes));
        sb.Append("- **Top-N Fingerprints Included:** ").AppendLine((topQueries?.Count ?? 0).ToString(CultureInfo.InvariantCulture));
        sb.Append("- **Regressions:** ")
            .Append((regressions?.Count ?? 0).ToString(CultureInfo.InvariantCulture))
            .Append(" (")
            .Append(criticalRegressions.ToString(CultureInfo.InvariantCulture))
            .AppendLine(" critical)");
        sb.Append("- **Plan Flip Alerts:** ")
            .Append((planFlips?.Count ?? 0).ToString(CultureInfo.InvariantCulture))
            .Append(" (")
            .Append(oscillatingFlips.ToString(CultureInfo.InvariantCulture))
            .AppendLine(" oscillating)");
        sb.AppendLine();
    }

    private void AppendSlowQueriesSection(StringBuilder sb, IReadOnlyList<SlowQueryEntry> slowQueries)
    {
        sb.AppendLine("## Recent Slow Queries");
        sb.AppendLine();

        if (slowQueries.Count == 0)
        {
            sb.AppendLine("_No slow queries recorded._");
            sb.AppendLine();
            return;
        }

        sb.AppendLine("| Seq | Query ID | Fingerprint | Plan | Duration | Rows | Scanned | SQL |");
        sb.AppendLine("|---:|---|---|---|---:|---:|---:|---|");

        foreach (SlowQueryEntry entry in slowQueries.Take(_options.MaxSlowQueries))
        {
            sb.Append("| ")
                .Append(entry.SequenceId.ToString(CultureInfo.InvariantCulture))
                .Append(" | ")
                .Append(EscapeCell(entry.QueryId))
                .Append(" | ")
                .Append(EscapeCell(entry.Fingerprint))
                .Append(" | `")
                .Append(EscapeCell(entry.PlanHash))
                .Append("` | ")
                .Append(FormatDuration(entry.DurationMs))
                .Append(" | ")
                .Append(entry.RowsReturned.ToString(CultureInfo.InvariantCulture))
                .Append(" | ")
                .Append(FormatBytes(entry.BytesScanned))
                .Append(" | `")
                .Append(EscapeCell(TruncateSql(entry.NormalizedSql)))
                .AppendLine("` |");
        }

        sb.AppendLine();
    }

    private void AppendTopQueriesSection(StringBuilder sb, IReadOnlyList<QueryAggregateSummary> topQueries)
    {
        sb.Append("## Top Queries (by ").Append(_options.RankingMetric).AppendLine(")");
        sb.AppendLine();
        sb.AppendLine("| Fingerprint | Execs | Total | Avg | P95 | Max | Dominant Plan | Sample SQL |");
        sb.AppendLine("|---|---:|---:|---:|---:|---:|---|---|");

        foreach (QueryAggregateSummary item in topQueries.Take(_options.MaxTopQueries))
        {
            sb.Append("| ")
                .Append(EscapeCell(item.Fingerprint))
                .Append(" | ")
                .Append(item.ExecutionCount.ToString(CultureInfo.InvariantCulture))
                .Append(" | ")
                .Append(FormatDuration(item.TotalDurationMs))
                .Append(" | ")
                .Append(FormatDuration(item.AverageDurationMs))
                .Append(" | ")
                .Append(FormatDuration(item.P95DurationMs))
                .Append(" | ")
                .Append(FormatDuration(item.MaxDurationMs))
                .Append(" | `")
                .Append(EscapeCell(item.DominantPlanHash))
                .Append("` | `")
                .Append(EscapeCell(TruncateSql(item.SampleSql)))
                .AppendLine("` |");
        }

        sb.AppendLine();
    }

    private void AppendRegressionsSection(StringBuilder sb, IReadOnlyList<RegressionReport> regressions)
    {
        sb.AppendLine("## Execution Regressions");
        sb.AppendLine();
        sb.AppendLine("| Severity | Fingerprint | Observed | Baseline | Ratio | Reason |");
        sb.AppendLine("|---|---|---:|---:|---:|---|");

        foreach (RegressionReport report in regressions.Take(_options.MaxRegressions))
        {
            sb.Append("| ")
                .Append(report.Severity)
                .Append(" | ")
                .Append(EscapeCell(report.Fingerprint))
                .Append(" | ")
                .Append(FormatDuration(report.ObservedDurationMs))
                .Append(" | ")
                .Append(FormatDuration(report.BaselineEwmaMs))
                .Append(" | ")
                .Append(report.RatioToBaseline.ToString("F2", CultureInfo.InvariantCulture))
                .Append("x | ")
                .Append(EscapeCell(report.Reason))
                .AppendLine(" |");
        }

        sb.AppendLine();
    }

    private void AppendPlanFlipsSection(StringBuilder sb, IReadOnlyList<PlanFlipAlert> planFlips)
    {
        sb.AppendLine("## Plan Flip Alerts");
        sb.AppendLine();
        sb.AppendLine("| Severity | Fingerprint | Transition | Ratio | Flips | Summary |");
        sb.AppendLine("|---|---|---|---:|---:|---|");

        foreach (PlanFlipAlert alert in planFlips.Take(_options.MaxPlanFlips))
        {
            string transition = $"`{EscapeCell(alert.PreviousPlanHash)}` -> `{EscapeCell(alert.NewPlanHash)}`";
            sb.Append("| ")
                .Append(alert.Severity)
                .Append(" | ")
                .Append(EscapeCell(alert.Fingerprint))
                .Append(" | ")
                .Append(transition)
                .Append(" | ")
                .Append(alert.DurationDeltaRatio.ToString("F2", CultureInfo.InvariantCulture))
                .Append("x | ")
                .Append(alert.FlipsInWindow.ToString(CultureInfo.InvariantCulture))
                .Append(" | ")
                .Append(EscapeCell(alert.Summary))
                .AppendLine(" |");
        }

        sb.AppendLine();
    }

    private string TruncateSql(string sql)
    {
        string singleLine = sql.Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Trim();

        if (singleLine.Length <= _options.MaxSqlLength)
        {
            return singleLine;
        }

        return string.Concat(singleLine.AsSpan(0, _options.MaxSqlLength - 3), "...");
    }

    private static string EscapeCell(string text)
    {
        return text
            .Replace("|", "\\|", StringComparison.Ordinal)
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal);
    }

    public static string FormatDuration(double durationMs)
    {
        if (durationMs >= 1000.0)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0:F2} s", durationMs / 1000.0);
        }

        return string.Format(CultureInfo.InvariantCulture, "{0:F2} ms", durationMs);
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes >= 1L << 30)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0:F2} GiB", bytes / (double)(1L << 30));
        }

        if (bytes >= 1L << 20)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0:F2} MiB", bytes / (double)(1L << 20));
        }

        if (bytes >= 1L << 10)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0:F2} KiB", bytes / (double)(1L << 10));
        }

        return string.Format(CultureInfo.InvariantCulture, "{0} B", bytes);
    }
}
