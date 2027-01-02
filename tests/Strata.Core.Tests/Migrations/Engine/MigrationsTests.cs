using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Migrations.Engine;
using Xunit;

namespace Strata.Core.Tests.Migrations.Engine;

public sealed class MigrationsTests
{
    [Fact]
    public void Manifest_OrdersNumericSegmentsAndNormalizesChecksum()
    {
        var manifest = new MigrationScriptManifest();
        MigrationScriptEntry e1 = manifest.Register("1.2.10", "Add index", "CREATE INDEX idx_a ON t(a);\r\n", "DROP INDEX idx_a;");
        manifest.Register("1.2.2", "Create table", "CREATE TABLE t (id INT PRIMARY KEY);", "DROP TABLE t;");
        manifest.Register("1.0.0", "Init", "CREATE SCHEMA app;", "DROP SCHEMA app;");

        IReadOnlyList<MigrationScriptEntry> ordered = manifest.GetOrdered();
        Assert.Equal(["1.0.0", "1.2.2", "1.2.10"], ordered.Select(e => e.Version).ToArray());

        string expectedChecksum = MigrationScriptManifest.ComputeChecksum("CREATE INDEX idx_a ON t(a);\n", "DROP INDEX idx_a;");
        Assert.Equal(expectedChecksum, e1.ChecksumSha256);
    }

    [Fact]
    public void Manifest_ValidatesDuplicatesInvalidVersionTagsAndRanges()
    {
        var manifest = new MigrationScriptManifest();
        manifest.Register("1.0.0", "Init", "CREATE TABLE a (id INT);", tags: ["schema", "core"]);
        manifest.Register("1.1.0", "Seed", "INSERT INTO a VALUES (1);", tags: ["seed"]);
        manifest.Register("2.0.0", "Audit", "CREATE TABLE audit (id INT);", tags: ["Schema"]);

        Assert.Throws<InvalidOperationException>(() => manifest.Register("1.0.0", "Dup", "SELECT 1;"));
        Assert.Throws<ArgumentException>(() => manifest.Register("1.0 bad", "Bad", "SELECT 1;"));
        Assert.Throws<ArgumentException>(() => manifest.GetRange("2.0.0", "1.0.0"));

        Assert.Equal(["1.0.0", "2.0.0"], manifest.FilterByTag("schema").Select(e => e.Version).ToArray());
        Assert.Equal(["1.1.0", "2.0.0"], manifest.GetRange("1.0.0", "2.0.0").Select(e => e.Version).ToArray());
        Assert.Equal("2.0.0", manifest.GetLatestVersion());
        Assert.True(manifest.Remove("2.0.0"));
        Assert.Equal("1.1.0", manifest.GetLatestVersion());
    }

    [Fact]
    public void LockManager_HandlesLeaseLifecycleExpiryAndTakeover()
    {
        DateTimeOffset now = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        var manager = new VersionLockTableManager(() => now);

        MigrationLockLease lease = manager.AcquireLock("worker-1", TimeSpan.FromMinutes(5));
        Assert.True(manager.IsLocked());
        Assert.Throws<InvalidOperationException>(() => manager.AcquireLock("worker-2", TimeSpan.FromMinutes(5)));
        Assert.Throws<InvalidOperationException>(() => manager.RecordApplied("1.0.0", "Init", "abc", 10, "worker-2"));

        MigrationLockLease renewed = manager.RenewLock(lease.Token, TimeSpan.FromMinutes(10));
        Assert.Equal(now.AddMinutes(10), renewed.ExpiresAtUtc);

        AppliedMigrationRecord record = manager.RecordApplied("1.0.0", "Init", "ABC", 12, "worker-1", lease.Token);
        Assert.Equal("abc", record.ChecksumSha256);
        Assert.Throws<InvalidOperationException>(() => manager.RecordApplied("1.0.0", "Dup", "abc", 1, "worker-1", lease.Token));

        now = now.AddMinutes(11);
        Assert.False(manager.IsLocked());
        MigrationLockLease takeover = manager.AcquireLock("worker-2", TimeSpan.FromMinutes(5));
        Assert.Equal("worker-2", takeover.OwnerId);
        Assert.False(manager.ReleaseLock(lease.Token));
        Assert.True(manager.ReleaseLock(takeover.Token));
    }

    [Fact]
    public void Planner_PlansUpDownOutOfOrderAndTargetTransitions()
    {
        var manifest = new MigrationScriptManifest();
        MigrationScriptEntry m1 = manifest.Register("1.0.0", "Create users", "CREATE TABLE users (id INT);", "DROP TABLE users;");
        MigrationScriptEntry m2 = manifest.Register("1.1.0", "Add email", "ALTER TABLE users ADD email TEXT;", "ALTER TABLE users DROP COLUMN email;");
        manifest.Register("1.2.0", "Irreversible", "CREATE TABLE logs (id INT);", downSql: "", transactional: false);

        var manager = new VersionLockTableManager();
        var planner = new UpDownMigrationPlanner();

        MigrationPlan fullUp = planner.PlanUp(manifest, manager);
        Assert.Equal(3, fullUp.Steps.Count);
        Assert.True(fullUp.RequiresNonTransactionalStep);
        Assert.Equal("1.2.0", fullUp.ToVersion);

        manager.RecordApplied(m2.Version, m2.Name, m2.ChecksumSha256, 5, "ci");
        Assert.Throws<InvalidOperationException>(() => planner.PlanUp(manifest, manager));

        MigrationPlan outOfOrderUp = planner.PlanUp(manifest, manager, targetVersion: "1.1.0", allowOutOfOrder: true);
        Assert.Single(outOfOrderUp.Steps);
        Assert.Equal("1.0.0", outOfOrderUp.Steps[0].Version);

        manager.RecordApplied(m1.Version, m1.Name, m1.ChecksumSha256, 4, "ci");
        MigrationPlan downOne = planner.PlanDown(manifest, manager, maxSteps: 1);
        Assert.Single(downOne.Steps);
        Assert.Equal("1.1.0", downOne.Steps[0].Version);
        Assert.Equal("1.0.0", downOne.ToVersion);

        MigrationPlan toTarget = planner.PlanToTarget(manifest, manager, "1.1.0");
        Assert.Empty(toTarget.Steps);
    }

    [Fact]
    public void Planner_RejectsRollbackWithoutDownScript()
    {
        var manifest = new MigrationScriptManifest();
        MigrationScriptEntry m1 = manifest.Register("1.0.0", "NoDown", "CREATE TABLE t (id INT);");
        var manager = new VersionLockTableManager();
        manager.RecordApplied(m1.Version, m1.Name, m1.ChecksumSha256, 3, "ci");

        var planner = new UpDownMigrationPlanner();
        Assert.Throws<InvalidOperationException>(() => planner.PlanDown(manifest, manager));
        Assert.Throws<ArgumentOutOfRangeException>(() => planner.PlanDown(manifest, manager, maxSteps: 0));
    }

    [Fact]
    public void DriftDetector_ReportsCleanMismatchMissingAndWarnings()
    {
        var manifest = new MigrationScriptManifest();
        MigrationScriptEntry m1 = manifest.Register("1.0.0", "Init", "CREATE TABLE t (id INT);", "DROP TABLE t;");
        MigrationScriptEntry m2 = manifest.Register("2.0.0", "Add", "ALTER TABLE t ADD c INT;");
        var manager = new VersionLockTableManager();
        var detector = new ChecksumDriftDetector();

        manager.RecordApplied(m2.Version, m2.Name, m2.ChecksumSha256, 10, "ci");
        DriftReport warnReport = detector.Detect(manifest, manager, checkMissingDownScripts: true, checkOutOfOrder: true);
        Assert.True(warnReport.IsClean);
        Assert.Equal(2, warnReport.WarningCount);
        Assert.False(detector.HasBlockingDrift(manifest, manager));

        manager.RecordApplied(m1.Version, m1.Name, new string('0', 64), 10, "ci");
        manager.RecordApplied("9.9.9", "Ghost", new string('f', 64), 1, "manual");
        DriftReport errReport = detector.Detect(manifest, manager);
        Assert.False(errReport.IsClean);
        Assert.Equal(2, errReport.ErrorCount);
        Assert.True(detector.VerifyScriptIntegrity(m1));
        Assert.Throws<InvalidOperationException>(() => detector.ThrowIfDrifted(manifest, manager));

        string formatted = detector.FormatReport(errReport);
        Assert.Contains("ChecksumMismatch", formatted, StringComparison.Ordinal);
        Assert.Contains("MissingFromManifest", formatted, StringComparison.Ordinal);
    }

    [Fact]
    public void Simulator_SplitsSqlDetectsRiskAndDoesNotMutateLockManager()
    {
        string sql = """
            -- Create table; not a separator
            CREATE TABLE items (id INT, note TEXT DEFAULT 'a;b''c');
            /* block comment ; ignored */
            DELETE FROM items;
            DROP TABLE old_items;
            """;

        IReadOnlyList<string> statements = DryRunPlanSimulator.SplitSqlStatements(sql);
        Assert.Equal(3, statements.Count);

        var manifest = new MigrationScriptManifest();
        manifest.Register("1.0.0", "Safe", "CREATE TABLE items (id INT);", "DROP TABLE items;");
        manifest.Register("1.1.0", "Risky", sql, "SELECT 1;", transactional: false);

        var manager = new VersionLockTableManager();
        var planner = new UpDownMigrationPlanner();
        var simulator = new DryRunPlanSimulator();

        MigrationPlan plan = planner.PlanUp(manifest, manager);
        DryRunSimulationReport report = simulator.Simulate(plan, manager, failOnDestructive: true);

        Assert.False(report.CanExecuteSafely);
        Assert.Equal(SimulationRiskLevel.Critical, report.OverallRisk);
        Assert.Equal(4, report.TotalStatements);
        Assert.Equal("1.1.0", report.ProjectedVersion);
        Assert.Equal(0, manager.AppliedCount);
        Assert.NotEmpty(report.BlockingErrors);
    }
}
