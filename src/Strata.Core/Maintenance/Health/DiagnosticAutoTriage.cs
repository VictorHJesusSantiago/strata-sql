using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Strata.Core.Maintenance.Health;

public enum TriageSeverity
{
    Healthy = 0,
    Degraded = 1,
    Critical = 2,
    Emergency = 3
}

public enum RemediationActionKind
{
    NoAction = 0,
    ScheduleOnlineVacuum = 1,
    QuarantineCorruptPages = 2,
    RebuildAffectedIndexes = 3,
    RepairCatalogMetadata = 4,
    TruncateWalToWatermark = 5,
    FenceWritesAndFailover = 6
}

public sealed record TriageFinding(
    string Source,
    string Code,
    TriageSeverity Severity,
    string Summary,
    string AffectedResource);

public sealed record RecommendedAction(
    int Priority,
    RemediationActionKind Kind,
    string Rationale,
    bool RequiresReadOnlyFence);

public sealed record TriageReport(
    TriageSeverity OverallSeverity,
    int HealthScore,
    bool ShouldFenceWrites,
    DateTimeOffset GeneratedAtUtc,
    IReadOnlyList<TriageFinding> Findings,
    IReadOnlyList<RecommendedAction> RecommendedActions);

public sealed class DiagnosticAutoTriage
{
    public TriageReport EvaluateAll(
        PageScanReport pageScan,
        ScrubberProgress scrubber,
        CatalogVerificationResult catalog,
        WalGapAnalysisResult walAnalysis)
    {
        ArgumentNullException.ThrowIfNull(pageScan);
        ArgumentNullException.ThrowIfNull(scrubber);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(walAnalysis);

        return Evaluate(pageScan, scrubber, catalog, walAnalysis);
    }

    public TriageReport Evaluate(
        PageScanReport? pageScan,
        ScrubberProgress? scrubber,
        CatalogVerificationResult? catalog,
        WalGapAnalysisResult? walAnalysis,
        DateTimeOffset? nowUtc = null)
    {
        var findings = new List<TriageFinding>();
        int score = 100;

        if (pageScan is not null)
        {
            score -= IngestPageScanFindings(pageScan, findings);
        }

        if (scrubber is not null)
        {
            score -= IngestScrubberFindings(scrubber, findings);
        }

        if (catalog is not null)
        {
            score -= IngestCatalogFindings(catalog, findings);
        }

        if (walAnalysis is not null)
        {
            score -= IngestWalFindings(walAnalysis, findings);
        }

        score = Math.Clamp(score, 0, 100);
        TriageSeverity overallSeverity = DetermineOverallSeverity(findings, score);
        bool shouldFenceWrites = overallSeverity == TriageSeverity.Emergency
            || findings.Any(static f => f.Source == "WalHoleDetector" && f.Severity >= TriageSeverity.Critical);

        IReadOnlyList<RecommendedAction> actions = BuildRecommendations(findings, overallSeverity, shouldFenceWrites);

        return new TriageReport(
            overallSeverity,
            score,
            shouldFenceWrites,
            nowUtc ?? DateTimeOffset.UtcNow,
            findings,
            actions);
    }

    public string FormatSummary(TriageReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        var sb = new StringBuilder();
        sb.AppendLine($"Severity: {report.OverallSeverity} | Score: {report.HealthScore}/100 | FenceWrites: {report.ShouldFenceWrites}");
        sb.AppendLine($"Findings: {report.Findings.Count} | Actions: {report.RecommendedActions.Count}");

        foreach (RecommendedAction action in report.RecommendedActions)
        {
            sb.AppendLine($"  [P{action.Priority}] {action.Kind}: {action.Rationale}");
        }

        return sb.ToString().TrimEnd();
    }

    private static int IngestPageScanFindings(PageScanReport report, List<TriageFinding> findings)
    {
        if (report.CorruptPages == 0)
        {
            return 0;
        }

        int penalty = 0;
        foreach (PageScanFinding item in report.Findings)
        {
            TriageSeverity severity = item.Kind switch
            {
                CorruptionKind.TornWrite or CorruptionKind.ChecksumMismatch or CorruptionKind.BadMagic => TriageSeverity.Critical,
                CorruptionKind.PageIdMismatch or CorruptionKind.InvalidLength => TriageSeverity.Emergency,
                CorruptionKind.SlotOverlap or CorruptionKind.FreeSpaceInversion => TriageSeverity.Critical,
                _ => TriageSeverity.Degraded
            };

            findings.Add(new TriageFinding(
                "CorruptionScrubbingScanner",
                $"PAGE_{item.Kind}",
                severity,
                item.Detail,
                $"Page:{item.PageId}"));

            penalty += severity switch
            {
                TriageSeverity.Emergency => 35,
                TriageSeverity.Critical => 20,
                _ => 8
            };
        }

        return Math.Min(penalty, 60);
    }

    private static int IngestScrubberFindings(ScrubberProgress progress, List<TriageFinding> findings)
    {
        int penalty = 0;
        if (progress.State == ScrubberState.Halted)
        {
            findings.Add(new TriageFinding(
                "ChecksumScrubberWorker",
                "SCRUB_HALTED",
                TriageSeverity.Emergency,
                $"Scrubber halted after {progress.ConsecutiveErrorBatches} consecutive failing batches.",
                "StorageEngine"));
            penalty += 35;
        }

        if (progress.MismatchesFound > 0)
        {
            TriageSeverity severity = progress.MismatchesFound >= 5 ? TriageSeverity.Critical : TriageSeverity.Degraded;
            findings.Add(new TriageFinding(
                "ChecksumScrubberWorker",
                "SCRUB_MISMATCH",
                severity,
                $"Detected {progress.MismatchesFound} page checksum mismatch(es) across {progress.PagesScrubbed} scrubbed pages.",
                "ChecksumScrubber"));
            penalty += (int)Math.Min(progress.MismatchesFound * 8, 30);
        }

        return penalty;
    }

    private static int IngestCatalogFindings(CatalogVerificationResult catalog, List<TriageFinding> findings)
    {
        if (catalog.Issues.Count == 0)
        {
            return 0;
        }

        int penalty = 0;
        foreach (CatalogIssue issue in catalog.Issues)
        {
            TriageSeverity severity = issue.Severity == CatalogIssueSeverity.Error
                ? TriageSeverity.Critical
                : TriageSeverity.Degraded;

            findings.Add(new TriageFinding(
                "CatalogConsistencyVerifier",
                issue.Code,
                severity,
                issue.Message,
                issue.ObjectName));

            penalty += severity == TriageSeverity.Critical ? 15 : 5;
        }

        return Math.Min(penalty, 45);
    }

    private static int IngestWalFindings(WalGapAnalysisResult wal, List<TriageFinding> findings)
    {
        int penalty = 0;
        foreach (WalHole hole in wal.Holes)
        {
            findings.Add(new TriageFinding(
                "WalHoleDetector",
                "WAL_HOLE",
                TriageSeverity.Emergency,
                hole.Reason,
                $"LSN:{hole.ExpectedStartLsn}..{hole.ActualNextLsn}"));
            penalty += 40;
        }

        foreach (WalAnomaly anomaly in wal.Anomalies)
        {
            findings.Add(new TriageFinding(
                "WalHoleDetector",
                anomaly.Code,
                TriageSeverity.Critical,
                anomaly.Description,
                $"LSN:{anomaly.Lsn}"));
            penalty += 15;
        }

        return Math.Min(penalty, 60);
    }

    private static TriageSeverity DetermineOverallSeverity(List<TriageFinding> findings, int score)
    {
        if (findings.Count == 0)
        {
            return TriageSeverity.Healthy;
        }

        TriageSeverity maxFinding = findings.Max(static f => f.Severity);
        if (score <= 25)
        {
            return TriageSeverity.Emergency;
        }

        return maxFinding;
    }

    private static IReadOnlyList<RecommendedAction> BuildRecommendations(
        List<TriageFinding> findings,
        TriageSeverity overallSeverity,
        bool shouldFenceWrites)
    {
        if (overallSeverity == TriageSeverity.Healthy)
        {
            return new[]
            {
                new RecommendedAction(1, RemediationActionKind.NoAction, "All health checks passed without findings.", false)
            };
        }

        var actions = new List<RecommendedAction>();
        int priority = 1;

        if (shouldFenceWrites)
        {
            actions.Add(new RecommendedAction(
                priority++,
                RemediationActionKind.FenceWritesAndFailover,
                "Critical WAL or storage integrity risk requires write fencing and replica failover evaluation.",
                true));
        }

        if (findings.Any(static f => f.Code == "WAL_HOLE"))
        {
            actions.Add(new RecommendedAction(
                priority++,
                RemediationActionKind.TruncateWalToWatermark,
                "Truncate or archive orphaned WAL segments beyond the contiguous recovery watermark.",
                true));
        }

        if (findings.Any(static f => f.Source is "CorruptionScrubbingScanner" or "ChecksumScrubberWorker"))
        {
            actions.Add(new RecommendedAction(
                priority++,
                RemediationActionKind.QuarantineCorruptPages,
                "Quarantine corrupt pages and schedule block-level restore from clean backup or replica.",
                false));
        }

        if (findings.Any(static f => f.Source == "CatalogConsistencyVerifier" && f.Code.StartsWith("CAT02", StringComparison.Ordinal)))
        {
            actions.Add(new RecommendedAction(
                priority++,
                RemediationActionKind.RebuildAffectedIndexes,
                "Rebuild catalog indexes with missing or duplicate definitions.",
                false));
        }

        if (findings.Any(static f => f.Source == "CatalogConsistencyVerifier" && !f.Code.StartsWith("CAT02", StringComparison.Ordinal)))
        {
            actions.Add(new RecommendedAction(
                priority++,
                RemediationActionKind.RepairCatalogMetadata,
                "Reconcile table, column, and foreign-key metadata inconsistencies in the system catalog.",
                false));
        }

        if (overallSeverity == TriageSeverity.Degraded)
        {
            actions.Add(new RecommendedAction(
                priority,
                RemediationActionKind.ScheduleOnlineVacuum,
                "Schedule a maintenance vacuum pass to reclaim space and re-verify page health.",
                false));
        }

        return actions;
    }
}
