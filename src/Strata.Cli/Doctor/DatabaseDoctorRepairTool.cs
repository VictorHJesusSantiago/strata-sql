using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Strata.Cli.Doctor;

public enum DoctorSeverity
{
    Info,
    Warning,
    Error,
    Critical
}

public sealed record DoctorFinding(
    string Code,
    DoctorSeverity Severity,
    string Target,
    string Message,
    bool CanAutoRepair,
    bool Repaired = false);

public sealed record DoctorCheckOptions(
    int ExpectedPageSize = 4096,
    string ExpectedMagicHeader = "STRATA01",
    long MaxWalBytes = 64L * 1024 * 1024,
    TimeSpan? StaleLockAge = null);

public sealed record DoctorReport(
    string DatabasePath,
    DateTimeOffset CheckedUtc,
    IReadOnlyList<DoctorFinding> Findings,
    bool RepairsAttempted,
    int RepairedCount)
{
    public bool IsHealthy => !Findings.Any(f =>
        !f.Repaired && (f.Severity == DoctorSeverity.Error || f.Severity == DoctorSeverity.Critical));
}

public sealed class DatabaseDoctorRepairTool
{
    private static readonly TimeSpan DefaultStaleLockAge = TimeSpan.FromMinutes(5);

    public DoctorReport Inspect(string databasePath, DoctorCheckOptions? options = null)
    {
        ValidatePath(databasePath);
        DoctorCheckOptions effective = options ?? new DoctorCheckOptions();
        ValidateOptions(effective);

        List<DoctorFinding> findings = RunChecks(databasePath, effective);
        return new DoctorReport(databasePath, DateTimeOffset.UtcNow, findings, RepairsAttempted: false, RepairedCount: 0);
    }

    public DoctorReport Repair(string databasePath, DoctorCheckOptions? options = null, bool dryRun = false)
    {
        ValidatePath(databasePath);
        DoctorCheckOptions effective = options ?? new DoctorCheckOptions();
        ValidateOptions(effective);

        List<DoctorFinding> findings = RunChecks(databasePath, effective);
        List<DoctorFinding> updated = new(findings.Count);
        int repairedCount = 0;

        foreach (DoctorFinding finding in findings)
        {
            if (!finding.CanAutoRepair || dryRun)
            {
                updated.Add(finding);
                continue;
            }

            bool repaired = TryRepairFinding(finding);
            if (repaired)
            {
                repairedCount++;
                updated.Add(finding with { Repaired = true, Message = $"{finding.Message} [REPAIRED]" });
            }
            else
            {
                updated.Add(finding);
            }
        }

        return new DoctorReport(databasePath, DateTimeOffset.UtcNow, updated, RepairsAttempted: !dryRun, repairedCount);
    }

    public string FormatReport(DoctorReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        StringBuilder sb = new();
        sb.AppendLine($"Database Doctor Report: {report.DatabasePath}");
        sb.AppendLine($"Checked UTC: {report.CheckedUtc:O}");
        sb.AppendLine($"Status: {(report.IsHealthy ? "HEALTHY" : "UNHEALTHY")} | Findings: {report.Findings.Count} | Repaired: {report.RepairedCount}");

        foreach (DoctorFinding finding in report.Findings)
        {
            string tag = finding.Repaired ? "FIXED" : finding.Severity.ToString().ToUpperInvariant();
            sb.AppendLine($"  [{tag}] {finding.Code} ({finding.Target}): {finding.Message}");
        }

        return sb.ToString().TrimEnd();
    }

    private List<DoctorFinding> RunChecks(string databasePath, DoctorCheckOptions options)
    {
        List<DoctorFinding> findings = new();
        TimeSpan staleAge = options.StaleLockAge ?? DefaultStaleLockAge;

        if (!File.Exists(databasePath))
        {
            findings.Add(new DoctorFinding(
                "DB_MISSING",
                DoctorSeverity.Critical,
                databasePath,
                "Database file does not exist.",
                CanAutoRepair: false));
        }
        else
        {
            CheckDatabaseFile(databasePath, options, findings);
        }

        CheckLockFile(databasePath, staleAge, findings);
        CheckWalFile(databasePath, options, findings);
        CheckOrphanTempFiles(databasePath, findings);

        if (findings.Count == 0)
        {
            findings.Add(new DoctorFinding(
                "HEALTH_OK",
                DoctorSeverity.Info,
                databasePath,
                "All structural and companion file checks passed.",
                CanAutoRepair: false));
        }

        return findings;
    }

    private static void CheckDatabaseFile(string databasePath, DoctorCheckOptions options, List<DoctorFinding> findings)
    {
        FileInfo info = new(databasePath);
        if (info.Length == 0)
        {
            findings.Add(new DoctorFinding(
                "DB_EMPTY",
                DoctorSeverity.Error,
                databasePath,
                "Database file is empty (0 bytes).",
                CanAutoRepair: false));
            return;
        }

        byte[] expectedMagic = Encoding.ASCII.GetBytes(options.ExpectedMagicHeader);
        byte[] actualMagic = new byte[expectedMagic.Length];
        int read;
        using (FileStream fs = new(databasePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            read = fs.Read(actualMagic, 0, actualMagic.Length);
        }

        if (read < expectedMagic.Length || !actualMagic.SequenceEqual(expectedMagic))
        {
            findings.Add(new DoctorFinding(
                "DB_BAD_MAGIC",
                DoctorSeverity.Critical,
                databasePath,
                $"Database header magic mismatch. Expected '{options.ExpectedMagicHeader}'.",
                CanAutoRepair: false));
        }

        if (info.Length % options.ExpectedPageSize != 0)
        {
            findings.Add(new DoctorFinding(
                "DB_BAD_ALIGNMENT",
                DoctorSeverity.Error,
                databasePath,
                $"File size {info.Length} is not a multiple of page size {options.ExpectedPageSize}.",
                CanAutoRepair: false));
        }
    }

    private static void CheckLockFile(string databasePath, TimeSpan staleAge, List<DoctorFinding> findings)
    {
        string lockPath = $"{databasePath}.lock";
        if (!File.Exists(lockPath))
        {
            return;
        }

        DateTime lastWriteUtc = File.GetLastWriteTimeUtc(lockPath);
        TimeSpan age = DateTime.UtcNow - lastWriteUtc;
        if (age >= staleAge)
        {
            findings.Add(new DoctorFinding(
                "LOCK_STALE",
                DoctorSeverity.Warning,
                lockPath,
                $"Stale lock file detected (age: {age.TotalMinutes:F1} min).",
                CanAutoRepair: true));
        }
        else
        {
            findings.Add(new DoctorFinding(
                "LOCK_ACTIVE",
                DoctorSeverity.Info,
                lockPath,
                "Active lock file is present.",
                CanAutoRepair: false));
        }
    }

    private static void CheckWalFile(string databasePath, DoctorCheckOptions options, List<DoctorFinding> findings)
    {
        string walPath = $"{databasePath}.wal";
        if (!File.Exists(walPath))
        {
            return;
        }

        FileInfo walInfo = new(walPath);
        if (walInfo.Length > options.MaxWalBytes)
        {
            findings.Add(new DoctorFinding(
                "WAL_OVERSIZED",
                DoctorSeverity.Warning,
                walPath,
                $"WAL file size {walInfo.Length} exceeds threshold {options.MaxWalBytes}.",
                CanAutoRepair: false));
        }

        if (walInfo.Length > 0 && walInfo.Length % options.ExpectedPageSize != 0)
        {
            findings.Add(new DoctorFinding(
                "WAL_UNALIGNED",
                DoctorSeverity.Error,
                walPath,
                $"WAL file size {walInfo.Length} is not aligned to page size {options.ExpectedPageSize}.",
                CanAutoRepair: false));
        }
    }

    private static void CheckOrphanTempFiles(string databasePath, List<DoctorFinding> findings)
    {
        string fullPath = Path.GetFullPath(databasePath);
        string? directory = Path.GetDirectoryName(fullPath);
        string fileName = Path.GetFileName(fullPath);

        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
        {
            return;
        }

        string[] tempFiles = Directory.GetFiles(directory, $"{fileName}*.tmp");
        foreach (string tempFile in tempFiles.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            findings.Add(new DoctorFinding(
                "TEMP_ORPHAN",
                DoctorSeverity.Warning,
                tempFile,
                "Orphan temporary file left behind by an interrupted operation.",
                CanAutoRepair: true));
        }
    }

    private static bool TryRepairFinding(DoctorFinding finding)
    {
        if (finding.Code is "LOCK_STALE" or "TEMP_ORPHAN")
        {
            if (File.Exists(finding.Target))
            {
                File.Delete(finding.Target);
                return true;
            }
        }

        return false;
    }

    private static void ValidatePath(string databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
        {
            throw new ArgumentException("Database path cannot be empty.", nameof(databasePath));
        }
    }

    private static void ValidateOptions(DoctorCheckOptions options)
    {
        if (options.ExpectedPageSize < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "ExpectedPageSize must be at least 1.");
        }

        if (string.IsNullOrEmpty(options.ExpectedMagicHeader))
        {
            throw new ArgumentException("ExpectedMagicHeader cannot be empty.", nameof(options));
        }

        if (options.MaxWalBytes < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxWalBytes must be at least 1.");
        }
    }
}
