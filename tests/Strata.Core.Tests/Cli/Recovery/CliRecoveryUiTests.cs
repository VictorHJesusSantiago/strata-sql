using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Strata.Cli.Recovery;
using Xunit;

namespace Strata.Core.Tests.Cli.Recovery;

public sealed class CliRecoveryUiTests : IDisposable
{
    private readonly string _tempRoot;

    public CliRecoveryUiTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"strata-cli-recovery-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public void InteractiveRepairWizard_WalksStepsAndExecutesApprovedOnly()
    {
        InteractiveRepairWizard wizard = new(dryRun: false);
        wizard.AddStep(new RepairStep("s1", "Remove lock", "Stale lock file", RepairActionType.RemoveStaleLock, RepairRiskLevel.Safe, "db.lock", "rm db.lock"));
        wizard.AddStep(new RepairStep("s2", "Truncate WAL", "Partial tail frame", RepairActionType.TruncatePartialWal, RepairRiskLevel.Destructive, "db.wal", "wal-trunc"));
        wizard.AddStep(new RepairStep("s3", "Rebuild idx", "Corrupt btree", RepairActionType.RebuildIndex, RepairRiskLevel.Moderate, "idx_users", "reindex"));

        string prompt = wizard.RenderCurrentPrompt();
        Assert.Contains("Step 1/3", prompt);
        Assert.Contains("SAFE", prompt);

        Assert.Contains("Approved", wizard.ApplyInput("y"));
        Assert.Contains("Skipped", wizard.ApplyInput("n"));
        Assert.True(wizard.GoBack());
        Assert.Equal("s2", wizard.CurrentStep?.StepId);
        Assert.Contains("Approved", wizard.ApplyInput("y"));
        Assert.Contains("Skipped", wizard.ApplyInput("n"));
        Assert.True(wizard.IsComplete);

        WizardSummary summary = wizard.BuildSummary();
        Assert.Equal(2, summary.ApprovedCount);
        Assert.Equal(1, summary.SkippedCount);
        Assert.Equal(1, summary.DestructiveApprovedCount);

        List<string> executed = new();
        IReadOnlyList<RepairExecutionResult> results = wizard.ExecuteApproved(step =>
        {
            executed.Add(step.StepId);
            return step.StepId != "s2";
        });

        Assert.Equal(new[] { "s1", "s2" }, executed);
        Assert.True(results.Single(r => r.StepId == "s1").Succeeded);
        Assert.False(results.Single(r => r.StepId == "s2").Succeeded);
        Assert.False(results.Single(r => r.StepId == "s3").Executed);
    }

    [Fact]
    public void InteractiveRepairWizard_DryRunAndErrorPaths()
    {
        InteractiveRepairWizard wizard = new(dryRun: true);
        RepairStep step = new("dup", "Check", "Inspect header", RepairActionType.Inspect, RepairRiskLevel.Safe, "db.bin", "inspect");
        wizard.AddStep(step);

        Assert.Throws<InvalidOperationException>(() => wizard.AddStep(step));
        Assert.False(wizard.GoBack());
        Assert.Contains("Unrecognized", wizard.ApplyInput("xyz"));
        Assert.Contains("Commands:", wizard.ApplyInput("?"));

        wizard.ApplyInput("a");
        Assert.Throws<InvalidOperationException>(() => wizard.ApplyDecision(true));

        IReadOnlyList<RepairExecutionResult> results = wizard.ExecuteApproved(_ => throw new InvalidOperationException("should not run"));
        Assert.Single(results);
        Assert.False(results[0].Executed);
        Assert.Contains("DRY-RUN", results[0].Message);

        InteractiveRepairWizard aborted = new();
        aborted.AddStep(step);
        aborted.Abort("Operator stopped");
        Assert.True(aborted.IsAborted);
        Assert.Throws<InvalidOperationException>(() => aborted.ExecuteApproved(_ => true));
        Assert.Throws<ArgumentException>(() => aborted.Abort("  "));
    }

    [Fact]
    public void CorruptPageQuarantineUi_QuarantineVerifyRestoreAndPurge()
    {
        string qDir = Path.Combine(_tempRoot, "quarantine");
        CorruptPageQuarantineUi ui = new(qDir);

        byte[] payload = Encoding.UTF8.GetBytes("corrupt-page-bytes-0123456789");
        QuarantinedPageEntry entry = ui.QuarantinePage("orders", 42, 4096 * 42, payload, "Checksum mismatch");

        Assert.Equal(QuarantineStatus.Quarantined, entry.Status);
        Assert.True(ui.VerifyEntryIntegrity(entry.QuarantineId));
        Assert.Equal(payload, ui.ReadPayload(entry.QuarantineId));

        string table = ui.RenderTable();
        Assert.Contains("orders", table);
        Assert.Contains("Checksum mismatch", table);

        string detail = ui.RenderEntryDetail(entry.QuarantineId);
        Assert.Contains("Integrity OK:    YES", detail);

        byte[] target = new byte[4096 * 43];
        using (MemoryStream ms = new(target, writable: true))
        {
            QuarantinedPageEntry restored = ui.RestorePage(entry.QuarantineId, ms);
            Assert.Equal(QuarantineStatus.Restored, restored.Status);
        }

        Assert.Equal(payload, target.Skip(4096 * 42).Take(payload.Length).ToArray());

        QuarantinedPageEntry purged = ui.PurgeEntry(entry.QuarantineId);
        Assert.Equal(QuarantineStatus.Purged, purged.Status);
        Assert.False(ui.VerifyEntryIntegrity(entry.QuarantineId));
        Assert.Throws<InvalidOperationException>(() => ui.ReadPayload(entry.QuarantineId));

        QuarantineStats stats = ui.ComputeStats();
        Assert.Equal(1, stats.TotalEntries);
        Assert.Equal(1, stats.PurgedCount);
        Assert.Equal(0, stats.ActiveQuarantinedBytes);
    }

    [Fact]
    public void CorruptPageQuarantineUi_DetectsTamperedPayloadAndValidatesInputs()
    {
        string qDir = Path.Combine(_tempRoot, "quarantine-tamper");
        CorruptPageQuarantineUi ui = new(qDir);

        Assert.Throws<ArgumentException>(() => ui.QuarantinePage("", 1, 0, new byte[] { 1 }, "reason"));
        Assert.Throws<ArgumentOutOfRangeException>(() => ui.QuarantinePage("t", -1, 0, new byte[] { 1 }, "reason"));
        Assert.Throws<ArgumentException>(() => ui.QuarantinePage("t", 1, 0, Array.Empty<byte>(), "reason"));
        Assert.Throws<KeyNotFoundException>(() => ui.VerifyEntryIntegrity("qp-missing"));

        QuarantinedPageEntry entry = ui.QuarantinePage("users", 3, 12288, Encoding.UTF8.GetBytes("abcdef"), "bad magic");
        string payloadFile = Path.Combine(qDir, entry.PayloadFileName);
        File.WriteAllBytes(payloadFile, Encoding.UTF8.GetBytes("Xbcdef"));

        Assert.False(ui.VerifyEntryIntegrity(entry.QuarantineId));
        Assert.Throws<InvalidDataException>(() => ui.ReadPayload(entry.QuarantineId));
    }

    [Fact]
    public void WalInspectionFormatter_BinaryRoundTripAndAnomalyDetection()
    {
        DateTimeOffset now = new(2026, 12, 30, 10, 0, 0, TimeSpan.Zero);
        byte[] payload = Encoding.UTF8.GetBytes("row-data");
        WalRecord raw = new(100, 7, WalRecordType.Insert, 12, payload.Length, 0, now);

        byte[] frame = WalInspectionFormatter.EncodeBinaryFrame(raw, payload);
        (WalRecord decoded, byte[] decodedPayload) = WalInspectionFormatter.ParseBinaryFrame(frame);

        Assert.Equal(100, decoded.Lsn);
        Assert.Equal(7, decoded.TransactionId);
        Assert.Equal(WalRecordType.Insert, decoded.RecordType);
        Assert.Equal(payload, decodedPayload);

        frame[^1] ^= 0xFF;
        Assert.Throws<InvalidDataException>(() => WalInspectionFormatter.ParseBinaryFrame(frame));
        Assert.Throws<InvalidDataException>(() => WalInspectionFormatter.ParseBinaryFrame(new byte[10]));

        WalInspectionFormatter formatter = new();
        List<WalRecord> records = new()
        {
            new(1, 10, WalRecordType.Begin, 0, 0, 0x11, now),
            new(2, 10, WalRecordType.Insert, 5, 100, 0x22, now, "insert users"),
            new(3, 10, WalRecordType.Commit, 0, 0, 0x33, now),
            new(4, 20, WalRecordType.Begin, 0, 0, 0x44, now),
            new(4, 20, WalRecordType.Update, 6, 40, 0x55, now),
            new(5, 30, WalRecordType.Commit, 0, 0, 0x66, now),
            new(6, 0, WalRecordType.Checkpoint, 0, 0, 0x77, now)
        };

        WalInspectionSummary summary = formatter.Analyze(records);
        Assert.Equal(7, summary.RecordCount);
        Assert.Equal(1, summary.CheckpointCount);
        Assert.Equal(140, summary.TotalPayloadBytes);
        Assert.Contains(summary.Anomalies, a => a.Code == "DUPLICATE_LSN");
        Assert.Contains(summary.Anomalies, a => a.Code == "UNCOMMITTED_TX" && a.TransactionId == 20);
        Assert.Contains(summary.Anomalies, a => a.Code == "ORPHAN_COMMIT" && a.TransactionId == 30);

        Assert.Contains("DUPLICATE_LSN", formatter.FormatSummary(summary));
        Assert.Contains("insert users", formatter.FormatTransactionTimeline(records, 10));
        Assert.Contains("additional record(s) omitted", formatter.FormatTable(records, maxRows: 2));
    }

    [Fact]
    public void BackupVerificationCli_DetectsValidCorruptMissingExtraAndStaleBackups()
    {
        string backupDir = Path.Combine(_tempRoot, "backup");
        Directory.CreateDirectory(Path.Combine(backupDir, "sub"));
        string dataFile = Path.Combine(backupDir, "data.db");
        string walFile = Path.Combine(backupDir, "sub", "tail.wal");
        File.WriteAllText(dataFile, "header-and-pages");
        File.WriteAllText(walFile, "wal-records");

        BackupVerificationCli cli = new();
        BackupManifest manifest = cli.CreateManifest(backupDir, "prod_db", "bkp-001");
        Assert.Equal(2, manifest.Files.Count);

        BackupVerificationReport okReport = cli.VerifyBackup(backupDir, maxAge: TimeSpan.FromHours(1));
        Assert.True(okReport.IsValid);
        Assert.Equal(BackupVerificationCli.ExitOk, okReport.ExitCode);
        Assert.Contains("VALID", cli.FormatReport(okReport));

        BackupVerificationReport staleReport = cli.VerifyBackup(backupDir, maxAge: TimeSpan.Zero);
        Assert.False(staleReport.IsValid);
        Assert.Equal(BackupVerificationCli.ExitStaleBackup, staleReport.ExitCode);

        File.WriteAllText(dataFile, "header-and-Xages");
        File.Delete(walFile);
        File.WriteAllText(Path.Combine(backupDir, "rogue.tmp"), "unexpected");

        BackupVerificationReport failed = cli.VerifyBackup(backupDir);
        Assert.False(failed.IsValid);
        Assert.Equal(BackupVerificationCli.ExitIntegrityFailure, failed.ExitCode);
        Assert.Contains(failed.Issues, i => i.IssueKind == "HASH_MISMATCH");
        Assert.Contains(failed.Issues, i => i.IssueKind == "MISSING");
        Assert.Contains(failed.Issues, i => i.IssueKind == "EXTRA_FILE");

        string csv = cli.FormatCsv(failed);
        Assert.Contains("HASH_MISMATCH", csv);
        Assert.Contains("relative_path,issue_kind", csv);

        BackupVerificationReport missingDir = cli.VerifyBackup(Path.Combine(_tempRoot, "does-not-exist"));
        Assert.Equal(BackupVerificationCli.ExitManifestError, missingDir.ExitCode);
    }

    [Fact]
    public void DiagnosticsZipManifestBuilder_BuildsSerializesDiffsAndEnforcesPolicies()
    {
        DiagnosticsZipManifestBuilder baselineBuilder = new DiagnosticsZipManifestBuilder(maxTotalBytes: 1024, ManifestConflictPolicy.Throw)
            .WithManifestId("m-base")
            .WithEnvironment("node-a")
            .WithMetadata("version", "1.0")
            .AddText("logs/app.log", "line1\nline2", DiagnosticCategory.Logs, redacted: true)
            .AddText("schema/tables.sql", "CREATE TABLE t(id INT);", DiagnosticCategory.Schema);

        Assert.Throws<InvalidOperationException>(() =>
            baselineBuilder.AddText("logs/app.log", "dup", DiagnosticCategory.Logs));
        Assert.Throws<InvalidOperationException>(() =>
            baselineBuilder.AddBytes("dump/big.bin", new byte[2048], DiagnosticCategory.CrashDump));
        Assert.Throws<ArgumentException>(() =>
            baselineBuilder.AddText("../escape.txt", "bad", DiagnosticCategory.Config));

        DiagnosticManifestDocument baseline = baselineBuilder.Build();
        string json = DiagnosticsZipManifestBuilder.ToJson(baseline);
        DiagnosticManifestDocument roundTripped = DiagnosticsZipManifestBuilder.FromJson(json);

        Assert.Equal("m-base", roundTripped.ManifestId);
        Assert.Equal(2, roundTripped.Items.Count);
        Assert.Contains("Diagnostics Manifest: m-base", DiagnosticsZipManifestBuilder.FormatSummary(roundTripped));

        DiagnosticsZipManifestBuilder nextBuilder = new DiagnosticsZipManifestBuilder(maxTotalBytes: 1024, ManifestConflictPolicy.Overwrite)
            .WithManifestId("m-next")
            .AddText("logs/app.log", "line1\nline2\nline3", DiagnosticCategory.Logs)
            .AddText("config/settings.json", "{\"mode\":\"safe\"}", DiagnosticCategory.Config);

        DiagnosticManifestDocument next = nextBuilder.Build();
        ManifestDiff diff = DiagnosticsZipManifestBuilder.Diff(baseline, next);

        Assert.Single(diff.Added);
        Assert.Equal("config/settings.json", diff.Added[0].ArchivePath);
        Assert.Single(diff.Removed);
        Assert.Equal("schema/tables.sql", diff.Removed[0].ArchivePath);
        Assert.Single(diff.Modified);
        Assert.Equal("logs/app.log", diff.Modified[0].ArchivePath);
        Assert.True(nextBuilder.Remove("config/settings.json"));
        Assert.False(nextBuilder.Remove("config/settings.json"));
    }
}
