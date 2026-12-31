using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Strata.Core.Migrations.Engine;

public enum DriftIssueKind
{
    ChecksumMismatch,
    MissingFromManifest,
    OutOfOrderApplied,
    MissingDownScript
}

public enum DriftSeverity
{
    Warning,
    Error
}

public sealed record DriftIssue(
    DriftIssueKind Kind,
    DriftSeverity Severity,
    string Version,
    string Message,
    string? ExpectedChecksum,
    string? ActualChecksum);

public sealed record DriftReport(
    bool IsClean,
    int ErrorCount,
    int WarningCount,
    IReadOnlyList<DriftIssue> Issues);

public sealed class ChecksumDriftDetector
{
    public DriftReport Detect(
        MigrationScriptManifest manifest,
        VersionLockTableManager lockManager,
        bool checkMissingDownScripts = false,
        bool checkOutOfOrder = true)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(lockManager);

        var issues = new List<DriftIssue>();
        IReadOnlyList<AppliedMigrationRecord> history = lockManager.GetAppliedHistory();
        string? currentVersion = history.Count > 0 ? history[^1].Version : null;

        foreach (AppliedMigrationRecord applied in history)
        {
            if (!manifest.TryGetByVersion(applied.Version, out MigrationScriptEntry? entry) || entry is null)
            {
                issues.Add(new DriftIssue(
                    DriftIssueKind.MissingFromManifest,
                    DriftSeverity.Error,
                    applied.Version,
                    $"Applied migration '{applied.Version}' ({applied.Name}) is missing from the manifest.",
                    null,
                    applied.ChecksumSha256));
                continue;
            }

            if (!string.Equals(entry.ChecksumSha256, applied.ChecksumSha256, StringComparison.OrdinalIgnoreCase))
            {
                issues.Add(new DriftIssue(
                    DriftIssueKind.ChecksumMismatch,
                    DriftSeverity.Error,
                    applied.Version,
                    $"Checksum mismatch for migration '{applied.Version}': manifest has '{entry.ChecksumSha256}', database recorded '{applied.ChecksumSha256}'.",
                    entry.ChecksumSha256,
                    applied.ChecksumSha256));
            }
        }

        IReadOnlyList<MigrationScriptEntry> ordered = manifest.GetOrdered();
        foreach (MigrationScriptEntry entry in ordered)
        {
            if (checkOutOfOrder &&
                currentVersion is not null &&
                !lockManager.IsApplied(entry.Version) &&
                MigrationScriptManifest.CompareVersions(entry.Version, currentVersion) < 0)
            {
                issues.Add(new DriftIssue(
                    DriftIssueKind.OutOfOrderApplied,
                    DriftSeverity.Warning,
                    entry.Version,
                    $"Unapplied migration '{entry.Version}' precedes current applied version '{currentVersion}'.",
                    entry.ChecksumSha256,
                    null));
            }

            if (checkMissingDownScripts && string.IsNullOrWhiteSpace(entry.DownSql))
            {
                issues.Add(new DriftIssue(
                    DriftIssueKind.MissingDownScript,
                    DriftSeverity.Warning,
                    entry.Version,
                    $"Migration '{entry.Version}' ({entry.Name}) has no down script defined.",
                    entry.ChecksumSha256,
                    null));
            }
        }

        int errorCount = issues.Count(i => i.Severity == DriftSeverity.Error);
        int warningCount = issues.Count(i => i.Severity == DriftSeverity.Warning);
        return new DriftReport(errorCount == 0, errorCount, warningCount, issues);
    }

    public bool HasBlockingDrift(MigrationScriptManifest manifest, VersionLockTableManager lockManager)
    {
        return !Detect(manifest, lockManager, checkMissingDownScripts: false, checkOutOfOrder: false).IsClean;
    }

    public bool VerifyScriptIntegrity(MigrationScriptEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        string recomputed = MigrationScriptManifest.ComputeChecksum(entry.UpSql, entry.DownSql ?? string.Empty);
        return string.Equals(recomputed, entry.ChecksumSha256, StringComparison.OrdinalIgnoreCase);
    }

    public void ThrowIfDrifted(MigrationScriptManifest manifest, VersionLockTableManager lockManager)
    {
        DriftReport report = Detect(manifest, lockManager);
        if (!report.IsClean)
        {
            throw new InvalidOperationException(FormatReport(report));
        }
    }

    public string FormatReport(DriftReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (report.Issues.Count == 0)
        {
            return "No migration drift detected.";
        }

        var builder = new StringBuilder();
        builder.Append("Migration drift report: ")
               .Append(report.ErrorCount)
               .Append(" error(s), ")
               .Append(report.WarningCount)
               .AppendLine(" warning(s).");

        foreach (DriftIssue issue in report.Issues)
        {
            builder.Append('[').Append(issue.Severity).Append("] ")
                   .Append(issue.Kind).Append(" (").Append(issue.Version).Append("): ")
                   .AppendLine(issue.Message);
        }

        return builder.ToString().TrimEnd();
    }
}
