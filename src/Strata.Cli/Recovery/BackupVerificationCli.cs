using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Strata.Cli.Recovery;

public sealed record BackupFileExpectation(
    string RelativePath,
    long SizeBytes,
    string Sha256Hex);

public sealed record BackupManifest(
    string BackupId,
    DateTimeOffset CreatedUtc,
    string SourceDatabase,
    IReadOnlyList<BackupFileExpectation> Files);

public sealed record BackupFileIssue(
    string RelativePath,
    string IssueKind,
    string Expected,
    string Actual);

public sealed record BackupVerificationReport(
    string BackupId,
    string BackupRoot,
    DateTimeOffset VerifiedUtc,
    bool IsValid,
    int ExitCode,
    int TotalFiles,
    int VerifiedFiles,
    long TotalBytes,
    IReadOnlyList<BackupFileIssue> Issues);

public sealed class BackupVerificationCli
{
    public const string DefaultManifestFileName = "backup-manifest.json";
    public const int ExitOk = 0;
    public const int ExitIntegrityFailure = 1;
    public const int ExitStaleBackup = 2;
    public const int ExitManifestError = 3;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public BackupManifest CreateManifest(string backupDirectory, string sourceDatabase, string? backupId = null)
    {
        if (string.IsNullOrWhiteSpace(backupDirectory))
        {
            throw new ArgumentException("Backup directory cannot be empty.", nameof(backupDirectory));
        }

        if (!Directory.Exists(backupDirectory))
        {
            throw new DirectoryNotFoundException($"Backup directory not found: '{backupDirectory}'.");
        }

        if (string.IsNullOrWhiteSpace(sourceDatabase))
        {
            throw new ArgumentException("Source database name cannot be empty.", nameof(sourceDatabase));
        }

        string rootFull = Path.GetFullPath(backupDirectory);
        List<BackupFileExpectation> files = new();

        foreach (string filePath in Directory.EnumerateFiles(rootFull, "*", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            string fileName = Path.GetFileName(filePath);
            if (string.Equals(fileName, DefaultManifestFileName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string relPath = Path.GetRelativePath(rootFull, filePath).Replace('\\', '/');
            FileInfo info = new(filePath);
            string hash = ComputeSha256Hex(filePath);
            files.Add(new BackupFileExpectation(relPath, info.Length, hash));
        }

        string id = string.IsNullOrWhiteSpace(backupId) ? $"bkp-{Guid.NewGuid():N}" : backupId.Trim();
        BackupManifest manifest = new(id, DateTimeOffset.UtcNow, sourceDatabase.Trim(), files);

        string manifestPath = Path.Combine(rootFull, DefaultManifestFileName);
        string tempPath = $"{manifestPath}.tmp";
        File.WriteAllText(tempPath, JsonSerializer.Serialize(manifest, JsonOptions), Encoding.UTF8);
        File.Move(tempPath, manifestPath, overwrite: true);

        return manifest;
    }

    public BackupManifest LoadManifest(string manifestPath)
    {
        if (string.IsNullOrWhiteSpace(manifestPath))
        {
            throw new ArgumentException("Manifest path cannot be empty.", nameof(manifestPath));
        }

        if (!File.Exists(manifestPath))
        {
            throw new FileNotFoundException($"Backup manifest not found: '{manifestPath}'.", manifestPath);
        }

        string json = File.ReadAllText(manifestPath, Encoding.UTF8);
        BackupManifest manifest = JsonSerializer.Deserialize<BackupManifest>(json, JsonOptions)
            ?? throw new InvalidDataException("Backup manifest deserialized to null.");

        if (string.IsNullOrWhiteSpace(manifest.BackupId) || manifest.Files is null)
        {
            throw new InvalidDataException("Backup manifest is missing required fields.");
        }

        return manifest;
    }

    public BackupVerificationReport VerifyBackup(
        string backupDirectory,
        string? manifestPath = null,
        TimeSpan? maxAge = null)
    {
        if (string.IsNullOrWhiteSpace(backupDirectory))
        {
            throw new ArgumentException("Backup directory cannot be empty.", nameof(backupDirectory));
        }

        string rootFull = Path.GetFullPath(backupDirectory);
        string effectiveManifestPath = string.IsNullOrWhiteSpace(manifestPath)
            ? Path.Combine(rootFull, DefaultManifestFileName)
            : Path.GetFullPath(manifestPath);

        if (!Directory.Exists(rootFull))
        {
            return new BackupVerificationReport(
                "unknown",
                rootFull,
                DateTimeOffset.UtcNow,
                IsValid: false,
                ExitManifestError,
                0,
                0,
                0,
                new[] { new BackupFileIssue(rootFull, "MISSING_DIR", "directory exists", "not found") });
        }

        BackupManifest manifest;
        try
        {
            manifest = LoadManifest(effectiveManifestPath);
        }
        catch (Exception ex) when (ex is FileNotFoundException or InvalidDataException or JsonException)
        {
            return new BackupVerificationReport(
                "unknown",
                rootFull,
                DateTimeOffset.UtcNow,
                IsValid: false,
                ExitManifestError,
                0,
                0,
                0,
                new[] { new BackupFileIssue(effectiveManifestPath, "MANIFEST_ERROR", "valid manifest", ex.Message) });
        }

        List<BackupFileIssue> issues = new();
        HashSet<string> expectedRelPaths = new(StringComparer.OrdinalIgnoreCase);
        int verifiedFiles = 0;
        long totalBytes = 0;

        foreach (BackupFileExpectation expected in manifest.Files)
        {
            string normalizedRel = NormalizeRelativePath(expected.RelativePath);
            expectedRelPaths.Add(normalizedRel);

            string resolvedPath = Path.GetFullPath(Path.Combine(rootFull, normalizedRel.Replace('/', Path.DirectorySeparatorChar)));
            if (!IsUnderRoot(rootFull, resolvedPath))
            {
                issues.Add(new BackupFileIssue(normalizedRel, "PATH_TRAVERSAL", "inside backup root", resolvedPath));
                continue;
            }

            if (!File.Exists(resolvedPath))
            {
                issues.Add(new BackupFileIssue(normalizedRel, "MISSING", $"{expected.SizeBytes} bytes", "missing"));
                continue;
            }

            FileInfo info = new(resolvedPath);
            totalBytes += info.Length;
            if (info.Length != expected.SizeBytes)
            {
                issues.Add(new BackupFileIssue(normalizedRel, "SIZE_MISMATCH", expected.SizeBytes.ToString(), info.Length.ToString()));
                continue;
            }

            string actualHash = ComputeSha256Hex(resolvedPath);
            if (!string.Equals(actualHash, expected.Sha256Hex, StringComparison.OrdinalIgnoreCase))
            {
                issues.Add(new BackupFileIssue(normalizedRel, "HASH_MISMATCH", expected.Sha256Hex, actualHash));
                continue;
            }

            verifiedFiles++;
        }

        string manifestFull = Path.GetFullPath(effectiveManifestPath);
        foreach (string actualPath in Directory.EnumerateFiles(rootFull, "*", SearchOption.AllDirectories))
        {
            if (string.Equals(Path.GetFullPath(actualPath), manifestFull, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string rel = Path.GetRelativePath(rootFull, actualPath).Replace('\\', '/');
            if (!expectedRelPaths.Contains(rel))
            {
                issues.Add(new BackupFileIssue(rel, "EXTRA_FILE", "not present", "present"));
            }
        }

        bool isStale = false;
        if (maxAge.HasValue && DateTimeOffset.UtcNow - manifest.CreatedUtc > maxAge.Value)
        {
            isStale = true;
            issues.Add(new BackupFileIssue(
                DefaultManifestFileName,
                "STALE_BACKUP",
                $"age <= {maxAge.Value.TotalHours:F1}h",
                $"created {manifest.CreatedUtc:O}"));
        }

        bool hasIntegrityIssues = issues.Any(i => i.IssueKind != "STALE_BACKUP");
        int exitCode = hasIntegrityIssues ? ExitIntegrityFailure : isStale ? ExitStaleBackup : ExitOk;

        return new BackupVerificationReport(
            manifest.BackupId,
            rootFull,
            DateTimeOffset.UtcNow,
            exitCode == ExitOk,
            exitCode,
            manifest.Files.Count,
            verifiedFiles,
            totalBytes,
            issues);
    }

    public string FormatReport(BackupVerificationReport report, bool verbose = false)
    {
        ArgumentNullException.ThrowIfNull(report);
        StringBuilder sb = new();
        sb.AppendLine($"Backup Verification: {report.BackupId}");
        sb.AppendLine($"Root:      {report.BackupRoot}");
        sb.AppendLine($"Status:    {(report.IsValid ? "VALID" : "FAILED")} (exit code {report.ExitCode})");
        sb.AppendLine($"Files:     {report.VerifiedFiles}/{report.TotalFiles} verified ({report.TotalBytes} bytes)");

        if (report.Issues.Count > 0)
        {
            sb.AppendLine($"Issues:    {report.Issues.Count}");
            foreach (BackupFileIssue issue in report.Issues)
            {
                sb.AppendLine(verbose
                    ? $"  [{issue.IssueKind}] {issue.RelativePath} (expected: {issue.Expected}, actual: {issue.Actual})"
                    : $"  [{issue.IssueKind}] {issue.RelativePath}");
            }
        }

        return sb.ToString().TrimEnd();
    }

    public string FormatCsv(BackupVerificationReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        StringBuilder sb = new();
        sb.AppendLine("relative_path,issue_kind,expected,actual");
        foreach (BackupFileIssue issue in report.Issues)
        {
            sb.AppendLine(
                $"{EscapeCsv(issue.RelativePath)},{EscapeCsv(issue.IssueKind)},{EscapeCsv(issue.Expected)},{EscapeCsv(issue.Actual)}");
        }

        return sb.ToString().TrimEnd();
    }

    public static string ComputeSha256Hex(string filePath)
    {
        using FileStream fs = new(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        byte[] hash = SHA256.HashData(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string NormalizeRelativePath(string path)
    {
        return (path ?? string.Empty).Trim().Replace('\\', '/');
    }

    private static bool IsUnderRoot(string rootFull, string candidateFull)
    {
        string rootWithSep = rootFull.EndsWith(Path.DirectorySeparatorChar)
            ? rootFull
            : rootFull + Path.DirectorySeparatorChar;
        return candidateFull.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase);
    }

    private static string EscapeCsv(string value)
    {
        if (value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r'))
        {
            return $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
        }

        return value;
    }
}
