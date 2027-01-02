using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Migrations.Compare;
using Xunit;

namespace Strata.Core.Tests.Migrations.Compare;

public sealed class SchemaCompareTests
{
    private static CatalogSnapshot BuildSampleCatalog(string version, DateTimeOffset capturedAt, IReadOnlyList<TableSnapshot> tables)
    {
        return new CatalogSnapshot(version, capturedAt, "postgresql", tables);
    }

    private static TableSnapshot CreateUsersTable(IReadOnlyList<ColumnSnapshot>? extraColumns = null, IReadOnlyList<IndexSnapshot>? indexes = null, IReadOnlyList<ConstraintSnapshot>? constraints = null)
    {
        List<ColumnSnapshot> columns = new()
        {
            new ColumnSnapshot("id", "bigint", false, null, 0, true),
            new ColumnSnapshot("email", "varchar", false, null, 1, false, MaxLength: 255),
            new ColumnSnapshot("display_name", "varchar", true, null, 2, false, MaxLength: 100)
        };
        if (extraColumns is not null)
        {
            columns.AddRange(extraColumns);
        }

        IReadOnlyList<IndexSnapshot> idx = indexes ?? new[]
        {
            new IndexSnapshot("ix_users_email", "users", new[] { "email" }, true)
        };
        IReadOnlyList<ConstraintSnapshot> cst = constraints ?? new[]
        {
            new ConstraintSnapshot("pk_users", "users", "PRIMARY KEY", new[] { "id" })
        };

        return new TableSnapshot("public", "users", columns, idx, cst);
    }

    [Fact]
    public void Serializer_RoundTrip_AndFingerprintIgnoresTimestamp()
    {
        CatalogSnapshotSerializer serializer = new();
        CatalogSnapshot first = BuildSampleCatalog("1.0.0", new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), new[] { CreateUsersTable() });
        CatalogSnapshot second = BuildSampleCatalog("1.0.0", new DateTimeOffset(2026, 6, 15, 12, 30, 0, TimeSpan.Zero), new[] { CreateUsersTable() });

        string json = serializer.Serialize(first);
        CatalogSnapshot restored = serializer.Deserialize(json);
        CatalogSummary summary = serializer.ExtractSummary(restored);

        Assert.Equal("1.0.0", restored.Version);
        Assert.Equal(1, summary.TableCount);
        Assert.Equal(3, summary.ColumnCount);
        Assert.Equal(1, summary.IndexCount);
        Assert.Equal(1, summary.ConstraintCount);
        Assert.True(serializer.AreStructurallyEqual(first, second));
        Assert.Equal(serializer.ComputeFingerprint(first), serializer.ComputeFingerprint(second));
    }

    [Fact]
    public void Serializer_Validation_ThrowsOnEmptyJsonOrDuplicateColumn()
    {
        CatalogSnapshotSerializer serializer = new();
        Assert.Throws<ArgumentException>(() => serializer.Deserialize("   "));

        TableSnapshot badTable = new(
            "public",
            "orders",
            new[]
            {
                new ColumnSnapshot("id", "int", false, null, 0, true),
                new ColumnSnapshot("ID", "int", false, null, 1, false)
            },
            Array.Empty<IndexSnapshot>(),
            Array.Empty<ConstraintSnapshot>());
        CatalogSnapshot badCatalog = BuildSampleCatalog("1.0.0", DateTimeOffset.UtcNow, new[] { badTable });

        Assert.Throws<ArgumentException>(() => serializer.Serialize(badCatalog));
    }

    [Fact]
    public void BreakingChangeDetector_FlagsDropsNarrowingAndTightening()
    {
        TableSnapshot baseTable = CreateUsersTable();
        TableSnapshot targetTable = new(
            "public",
            "users",
            new[]
            {
                new ColumnSnapshot("id", "bigint", false, null, 0, true),
                new ColumnSnapshot("email", "varchar", false, null, 1, false, MaxLength: 100),
                new ColumnSnapshot("display_name", "varchar", false, null, 2, false, MaxLength: 100),
                new ColumnSnapshot("tenant_id", "bigint", false, null, 3, false)
            },
            Array.Empty<IndexSnapshot>(),
            new[] { new ConstraintSnapshot("pk_users", "users", "PRIMARY KEY", new[] { "id" }) });

        BreakingChangeDetector detector = new();
        BreakingChangeReport report = detector.Analyze(
            BuildSampleCatalog("1.0.0", DateTimeOffset.UtcNow, new[] { baseTable }),
            BuildSampleCatalog("2.0.0", DateTimeOffset.UtcNow, new[] { targetTable }));

        Assert.True(report.HasBreakingChanges);
        Assert.Equal(3, report.BreakingCount);
        Assert.Equal(1, report.WarningCount);
        Assert.Contains(report.Findings, f => f.Category == "ColumnType" && f.Severity == ChangeSeverity.Breaking);
        Assert.Contains(report.Findings, f => f.Category == "ColumnNullability" && f.Severity == ChangeSeverity.Breaking);
        Assert.Contains(report.Findings, f => f.Category == "Column" && f.Severity == ChangeSeverity.Breaking);
        Assert.Contains(report.Findings, f => f.Category == "Index" && f.Severity == ChangeSeverity.Warning);
    }

    [Fact]
    public void ColumnRenameHeuristic_DetectsProbableRenameAndRejectsInvalidThreshold()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ColumnRenameHeuristic(1.5));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ColumnRenameHeuristic(-0.1));

        TableSnapshot oldTable = CreateUsersTable();
        TableSnapshot newTable = new(
            "public",
            "users",
            new[]
            {
                new ColumnSnapshot("id", "bigint", false, null, 0, true),
                new ColumnSnapshot("email_address", "varchar", false, null, 1, false, MaxLength: 255),
                new ColumnSnapshot("display_name", "varchar", true, null, 2, false, MaxLength: 100)
            },
            oldTable.Indexes,
            oldTable.Constraints);

        ColumnRenameHeuristic heuristic = new(0.55);
        IReadOnlyList<RenameCandidate> renames = heuristic.DetectRenames(oldTable, newTable);

        Assert.Single(renames);
        Assert.Equal("email", renames[0].OldColumnName);
        Assert.Equal("email_address", renames[0].NewColumnName);
        Assert.True(renames[0].Confidence >= 0.55);
        Assert.Equal(3, ColumnRenameHeuristic.ComputeLevenshteinDistance("kitten", "sitting"));
    }

    [Fact]
    public void IndexDiffScriptGenerator_GeneratesDialectSpecificUpAndDownScripts()
    {
        TableSnapshot oldTable = CreateUsersTable();
        TableSnapshot newTable = CreateUsersTable(indexes: new[]
        {
            new IndexSnapshot("ix_users_email", "users", new[] { "email", "display_name" }, true),
            new IndexSnapshot("ix_users_name", "users", new[] { "display_name" }, false, FilterExpression: "display_name IS NOT NULL")
        });

        IndexDiffScriptGenerator generator = new();
        IndexDiffPlan pgPlan = generator.GeneratePlan(
            BuildSampleCatalog("1.0", DateTimeOffset.UtcNow, new[] { oldTable }),
            BuildSampleCatalog("2.0", DateTimeOffset.UtcNow, new[] { newTable }),
            SqlDialect.PostgreSql,
            useConcurrentWhenSupported: true);

        Assert.True(pgPlan.HasChanges);
        Assert.Equal(2, pgPlan.Operations.Count);
        string upSql = pgPlan.BuildUpScript();
        string downSql = pgPlan.BuildDownScript();
        Assert.Contains("CREATE UNIQUE INDEX CONCURRENTLY \"ix_users_email\"", upSql, StringComparison.Ordinal);
        Assert.Contains("WHERE display_name IS NOT NULL;", upSql, StringComparison.Ordinal);
        Assert.Contains("DROP INDEX CONCURRENTLY IF EXISTS \"public\".\"ix_users_name\";", downSql, StringComparison.Ordinal);

        IndexDiffPlan sqlServerPlan = generator.GeneratePlan(
            BuildSampleCatalog("1.0", DateTimeOffset.UtcNow, new[] { oldTable }),
            BuildSampleCatalog("2.0", DateTimeOffset.UtcNow, new[] { newTable }),
            SqlDialect.SqlServer);
        Assert.Contains("DROP INDEX IF EXISTS [ix_users_email] ON [public].[users];", sqlServerPlan.BuildUpScript(), StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => IndexDiffScriptGenerator.QuoteIdentifier("  ", SqlDialect.Sqlite));
    }

    [Fact]
    public void ConstraintCompatibilityAudit_DetectsOrphanFkAndUnchangedConstraint()
    {
        TableSnapshot users = CreateUsersTable();
        TableSnapshot orders = new(
            "public",
            "orders",
            new[]
            {
                new ColumnSnapshot("id", "bigint", false, null, 0, true),
                new ColumnSnapshot("user_id", "bigint", false, null, 1, false)
            },
            Array.Empty<IndexSnapshot>(),
            new[]
            {
                new ConstraintSnapshot("pk_orders", "orders", "PRIMARY KEY", new[] { "id" }),
                new ConstraintSnapshot("fk_orders_missing", "orders", "FOREIGN KEY", new[] { "user_id" }, ReferencedTable: "public.accounts", ReferencedColumns: new[] { "id" })
            });

        ConstraintCompatibilityAudit audit = new();
        ConstraintAuditResult result = audit.Audit(
            BuildSampleCatalog("1.0", DateTimeOffset.UtcNow, new[] { users }),
            BuildSampleCatalog("2.0", DateTimeOffset.UtcNow, new[] { users, orders }));

        Assert.Equal(AuditStatus.Incompatible, result.OverallStatus);
        Assert.False(result.IsFullyCompatible);
        Assert.Contains(result.Findings, f => f.IssueCode == "FK_ORPHAN_TABLE");
        Assert.Contains(result.Findings, f => f.IssueCode == "UNCHANGED" && f.ConstraintName == "pk_users");
        Assert.Throws<ArgumentNullException>(() => audit.Audit(null!, BuildSampleCatalog("1.0", DateTimeOffset.UtcNow, new[] { users })));
    }
}
