using System;
using System.Collections.Generic;
using System.IO;
using Strata.Core.Tenancy.Isolation;
using Xunit;

namespace Strata.Core.Tests.Tenancy.Isolation;

public sealed class TenantIsolationTests
{
    [Fact]
    public void CatalogNamespace_IsolatesSameObjectNamesAcrossTenants()
    {
        var catalog = new TenantCatalogNamespace();
        Assert.True(catalog.RegisterTenant("alpha"));
        Assert.False(catalog.RegisterTenant("ALPHA"));
        Assert.True(catalog.RegisterTenant("beta"));

        var alphaOrders = catalog.RegisterObject("alpha", "public", "orders", CatalogObjectKind.Table);
        var betaOrders = catalog.RegisterObject("beta", "public", "orders", CatalogObjectKind.Table);

        Assert.NotEqual(alphaOrders.QualifiedName, betaOrders.QualifiedName);
        Assert.Equal("t_alpha.public.orders", alphaOrders.QualifiedName);
        Assert.Equal("t_beta.public.orders", betaOrders.QualifiedName);
        Assert.True(catalog.TryParseQualifiedName(alphaOrders.QualifiedName, out var t, out var s, out var o));
        Assert.Equal("alpha", t);
        Assert.Equal("public", s);
        Assert.Equal("orders", o);
    }

    [Fact]
    public void CatalogNamespace_RenameDropAndUnregisterGuardWork()
    {
        var catalog = new TenantCatalogNamespace();
        catalog.RegisterTenant("acme");
        catalog.RegisterObject("acme", "sales", "invoices", CatalogObjectKind.Table);

        Assert.Throws<InvalidOperationException>(() => catalog.UnregisterTenant("acme"));

        var renamed = catalog.RenameObject("acme", "sales", "invoices", "invoices_v2");
        Assert.Equal("t_acme.sales.invoices_v2", renamed.QualifiedName);
        Assert.False(catalog.ObjectExistsInTenant("acme", "sales", "invoices"));
        Assert.True(catalog.ObjectExistsInTenant("acme", "sales", "invoices_v2"));
        Assert.Single(catalog.ListObjects("acme", "sales", CatalogObjectKind.Table));

        Assert.True(catalog.DropObject("acme", "sales", "invoices_v2"));
        Assert.True(catalog.UnregisterTenant("acme"));
    }

    [Fact]
    public void CatalogNamespace_RejectsInvalidIdentifiersAndMissingTenant()
    {
        var catalog = new TenantCatalogNamespace();
        Assert.Throws<ArgumentException>(() => catalog.RegisterTenant("123bad"));
        Assert.Throws<ArgumentException>(() => catalog.QualifyName("acme", "pub lic", "t"));
        Assert.Throws<KeyNotFoundException>(() => catalog.RegisterObject("ghost", "public", "users", CatalogObjectKind.Table));
        Assert.False(catalog.TryParseQualifiedName("invalid.name", out _, out _, out _));
    }

    [Fact]
    public void QuotaEnforcer_EnforcesSoftHardAndBurstLimits()
    {
        var enforcer = new PerTenantQuotaEnforcer();
        enforcer.SetDefaultQuota(QuotaResource.StorageBytes, new QuotaLimit(100, SoftWarningRatio: 0.8, BurstRatio: 0.2));

        var first = enforcer.Consume("tenantA", QuotaResource.StorageBytes, 70);
        Assert.True(first.Allowed);
        Assert.False(first.SoftLimitExceeded);

        var second = enforcer.Consume("tenantA", QuotaResource.StorageBytes, 15);
        Assert.True(second.Allowed);
        Assert.True(second.SoftLimitExceeded);

        var burst = enforcer.Consume("tenantA", QuotaResource.StorageBytes, 30);
        Assert.True(burst.Allowed);
        Assert.Equal(120, burst.EffectiveLimit);

        Assert.False(enforcer.TryConsume("tenantA", QuotaResource.StorageBytes, 10, out var rejected));
        Assert.False(rejected.Allowed);
        Assert.Throws<InvalidOperationException>(() => enforcer.Consume("tenantA", QuotaResource.StorageBytes, 10));

        var snapshot = enforcer.GetSnapshot("tenantA");
        Assert.Equal(115, snapshot.Usage[QuotaResource.StorageBytes]);
        Assert.Contains(QuotaResource.StorageBytes, snapshot.SoftWarnings);
    }

    [Fact]
    public void QuotaEnforcer_ReleaseResetAndOverrideWork()
    {
        var enforcer = new PerTenantQuotaEnforcer();
        enforcer.SetQuota("t1", QuotaResource.ActiveConnections, new QuotaLimit(5));
        enforcer.Consume("t1", QuotaResource.ActiveConnections, 4);
        Assert.Equal(2, enforcer.Release("t1", QuotaResource.ActiveConnections, 2));
        Assert.Equal(0, enforcer.Release("t1", QuotaResource.ActiveConnections, 10));
        enforcer.ResetUsage("t1", QuotaResource.ActiveConnections);
        Assert.Equal(0, enforcer.GetCurrentUsage("t1", QuotaResource.ActiveConnections));
        Assert.Throws<ArgumentOutOfRangeException>(() => enforcer.SetQuota("t1", QuotaResource.TableCount, new QuotaLimit(-1)));
    }

    [Fact]
    public void AccessBarrier_BlocksCrossTenantUnlessGrantedAndAudits()
    {
        var barrier = new CrossTenantAccessBarrier();
        var now = new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);

        Assert.True(barrier.EvaluateAccess("a", "a", "sales.orders", AccessPermission.Write, now).IsAllowed);
        Assert.False(barrier.EvaluateAccess("a", "b", "sales.orders", AccessPermission.Read, now).IsAllowed);
        Assert.Throws<UnauthorizedAccessException>(() =>
            barrier.EnforceAccess("a", "b", "sales.orders", AccessPermission.Read, now));

        var grant = barrier.GrantAccess("a", "b", "sales.*", AccessPermission.Read, now.AddHours(1));
        Assert.True(barrier.EvaluateAccess("a", "b", "sales.orders", AccessPermission.Read, now).IsAllowed);
        Assert.False(barrier.EvaluateAccess("a", "b", "sales.orders", AccessPermission.Write, now).IsAllowed);
        Assert.False(barrier.EvaluateAccess("a", "b", "hr.salaries", AccessPermission.Read, now).IsAllowed);

        barrier.AddDenyRule("a", "b");
        Assert.False(barrier.EvaluateAccess("a", "b", "sales.orders", AccessPermission.Read, now).IsAllowed);
        barrier.RemoveDenyRule("a", "b");

        Assert.Equal(1, barrier.PruneExpiredGrants(now.AddHours(2)));
        Assert.False(barrier.RevokeGrant(grant.GrantId));
        Assert.NotEmpty(barrier.GetAuditLog("a", deniedOnly: true));
    }

    [Fact]
    public void MetricAttribution_ComputesSummaryTopTenantsAndChargeback()
    {
        var metrics = new TenantMetricAttribution();
        var baseTime = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);

        metrics.RecordBatch(
        [
            new MetricSample("alpha", TenantMetricKind.CpuMillis, 1000, baseTime),
            new MetricSample("alpha", TenantMetricKind.CpuMillis, 2000, baseTime.AddMinutes(1)),
            new MetricSample("alpha", TenantMetricKind.BytesRead, 2 * 1024 * 1024, baseTime),
            new MetricSample("alpha", TenantMetricKind.BytesWritten, 1024 * 1024, baseTime),
            new MetricSample("alpha", TenantMetricKind.QueryCount, 10, baseTime),
            new MetricSample("beta", TenantMetricKind.CpuMillis, 5000, baseTime)
        ]);

        var summary = metrics.GetSummary("alpha", TenantMetricKind.CpuMillis);
        Assert.Equal(3000, summary.Total);
        Assert.Equal(1500, summary.Average);
        Assert.Equal(1950, summary.P95);

        var top = metrics.GetTopTenants(TenantMetricKind.CpuMillis, 2);
        Assert.Equal("beta", top[0].TenantId);
        Assert.Equal("alpha", top[1].TenantId);

        var report = metrics.ComputeChargeback("alpha", cpuRatePerSecond: 1.0, readRatePerMb: 0.5, writeRatePerMb: 1.0, queryBaseRate: 0.1);
        Assert.Equal(6.0, report.EstimatedCostUnits);
        Assert.Equal(1, metrics.PurgeOlderThan(baseTime.AddSeconds(30)) > 0 ? 1 : 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => metrics.Record("alpha", TenantMetricKind.CpuMillis, -5));
    }

    [Fact]
    public void SnapshotExporter_RoundTripsRedactsDiffsAndDetectsTampering()
    {
        var exporter = new TenantSnapshotExporter();
        var redacted = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "secret" };

        var v1 = exporter.CreateSnapshot(
            "acme",
            [
                new SnapshotObjectPayload(
                    "public",
                    "users",
                    "table",
                    [new Dictionary<string, string?> { ["id"] = "1", ["secret"] = "s3cr3t" }])
            ],
            redactedColumns: redacted);

        Assert.Equal("[REDACTED]", v1.Payloads[0].Rows[0]["secret"]);
        Assert.True(exporter.VerifySnapshot(v1, "acme"));
        Assert.False(exporter.VerifySnapshot(v1, "other"));

        var json = exporter.SerializeToJson(v1);
        var restored = exporter.DeserializeFromJson(json, "acme");
        Assert.Equal(v1.Manifest.SnapshotId, restored.Manifest.SnapshotId);
        Assert.Throws<UnauthorizedAccessException>(() => exporter.DeserializeFromJson(json, "intruder"));

        var tamperedJson = json.Replace("[REDACTED]", "LEAKED", StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => exporter.DeserializeFromJson(tamperedJson, "acme"));

        var v2 = exporter.CreateSnapshot(
            "acme",
            [
                new SnapshotObjectPayload(
                    "public",
                    "users",
                    "table",
                    [new Dictionary<string, string?> { ["id"] = "1", ["secret"] = "new" }]),
                new SnapshotObjectPayload(
                    "public",
                    "audit",
                    "table",
                    [new Dictionary<string, string?> { ["event"] = "login" }])
            ],
            redactedColumns: redacted,
            baseSnapshotId: v1.Manifest.SnapshotId);

        var diff = exporter.DiffSnapshots(v1, v2);
        Assert.Equal(new[] { "public.audit" }, diff.AddedObjects);
        Assert.Empty(diff.RemovedObjects);
        Assert.Empty(diff.ModifiedObjects);
        Assert.Equal(2, exporter.GetSnapshotHistory("acme").Count);
    }
}
