using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Security.Auth;
using Xunit;

namespace Strata.Core.Tests.Security.Auth;

public sealed class AuthAndRolesTests
{
    private static readonly byte[] TestSecretKey =
        "strata-sql-unit-test-hmac-secret-key-32b"u8.ToArray();

    [Fact]
    public void Pbkdf2_HashAndVerify_RoundTripSucceedsAndRejectsWrongPassword()
    {
        Pbkdf2Options options = new() { DefaultIterations = 12_000, SaltSizeBytes = 16, HashSizeBytes = 32 };
        Pbkdf2PasswordVerifier verifier = new(options);

        string encoded = verifier.HashAndEncode("CorrectHorseBatteryStaple!");
        PasswordVerificationResult ok = verifier.VerifyEncoded("CorrectHorseBatteryStaple!", encoded);
        PasswordVerificationResult bad = verifier.VerifyEncoded("WrongPassword!", encoded);

        Assert.True(ok.IsValid);
        Assert.False(ok.NeedsRehash);
        Assert.False(bad.IsValid);
    }

    [Fact]
    public void Pbkdf2_VerifyEncoded_DetectsRehashUpgradeAndMalformedInputs()
    {
        Pbkdf2PasswordVerifier legacy = new(new Pbkdf2Options
        {
            Algorithm = "PBKDF2-SHA256",
            DefaultIterations = 10_000,
            HashSizeBytes = 32
        });
        Pbkdf2PasswordVerifier modern = new(new Pbkdf2Options
        {
            Algorithm = "PBKDF2-SHA512",
            DefaultIterations = 20_000,
            HashSizeBytes = 32
        });

        string oldHash = legacy.HashAndEncode("S3cureP@ss!");
        PasswordVerificationResult check = modern.VerifyEncoded("S3cureP@ss!", oldHash);

        Assert.True(check.IsValid);
        Assert.True(check.NeedsRehash);

        string? upgraded = modern.RehashIfNeeded("S3cureP@ss!", oldHash);
        Assert.NotNull(upgraded);
        Assert.Null(modern.RehashIfNeeded("S3cureP@ss!", upgraded));

        Assert.False(modern.VerifyEncoded("S3cureP@ss!", "not-a-valid-hash").IsValid);
        Assert.False(modern.VerifyEncoded("", oldHash).IsValid);
    }

    [Fact]
    public void Pbkdf2_InvalidOptionsAndUnsupportedAlgorithm_Throw()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new Pbkdf2PasswordVerifier(new Pbkdf2Options { DefaultIterations = 100 }));
        Assert.Throws<ArgumentException>(() =>
            Pbkdf2PasswordVerifier.ResolveHashAlgorithm("PBKDF2-MD5"));
        Assert.Throws<FormatException>(() =>
            Pbkdf2PasswordVerifier.ParseEncoded("pbkdf2-sha256$10000$aa$bb"));
    }

    [Fact]
    public void RoleHierarchy_ResolvesTransitivePermissionsAndTopologicalOrder()
    {
        RoleHierarchyResolver resolver = new();
        resolver.RegisterRole("viewer", ["select"]);
        resolver.RegisterRole("editor", ["insert", "update"], ["viewer"]);
        resolver.RegisterRole("admin", ["delete", "grant"], ["editor"]);

        RoleResolutionResult resolved = resolver.Resolve("admin");

        Assert.Contains("viewer", resolved.EffectiveRoles);
        Assert.Contains("editor", resolved.EffectiveRoles);
        Assert.Contains("admin", resolved.EffectiveRoles);
        Assert.True(resolver.HasPermission("admin", "SELECT"));
        Assert.True(resolver.InheritsFrom("admin", "viewer"));
        Assert.False(resolver.InheritsFrom("viewer", "admin"));

        IReadOnlyList<string> order = resolver.GetTopologicalOrder();
        Assert.Equal(new[] { "viewer", "editor", "admin" }, order);
    }

    [Fact]
    public void RoleHierarchy_RejectsCyclesAndUnknownRolesAndCleansOnRemove()
    {
        RoleHierarchyResolver resolver = new();
        resolver.RegisterRole("a");
        resolver.RegisterRole("b", parentRoles: ["a"]);
        resolver.RegisterRole("c", parentRoles: ["b"]);

        Assert.Throws<InvalidOperationException>(() => resolver.AddInheritance("a", "a"));
        Assert.Throws<InvalidOperationException>(() => resolver.AddInheritance("a", "c"));
        Assert.Throws<KeyNotFoundException>(() => resolver.Resolve("missing"));

        Assert.True(resolver.TryRemoveRole("a"));
        Assert.False(resolver.TryRemoveRole("a"));
        Assert.Empty(resolver.GetRoleDefinition("b").DirectParents);
    }

    [Fact]
    public void SessionToken_IssueValidateRefreshAndRevokeWorkEndToEnd()
    {
        SessionTokenIssuer issuer = new(new SessionTokenOptions
        {
            SecretKey = TestSecretKey,
            Issuer = "strata-auth",
            Audience = "strata-api",
            DefaultLifetime = TimeSpan.FromMinutes(30),
            ClockSkew = TimeSpan.FromSeconds(30)
        });

        DateTimeOffset t0 = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        string token = issuer.Issue("alice", ["editor", "viewer"], now: t0);

        SessionValidationResult valid = issuer.Validate(token, t0.AddMinutes(10));
        Assert.True(valid.IsValid);
        Assert.NotNull(valid.Claims);
        Assert.Equal("alice", valid.Claims.Subject);
        Assert.Equal(new[] { "editor", "viewer" }, valid.Claims.Roles);

        SessionValidationResult expired = issuer.Validate(token, t0.AddMinutes(40));
        Assert.False(expired.IsValid);

        string refreshed = issuer.Refresh(token, TimeSpan.FromMinutes(30), t0.AddMinutes(15));
        Assert.False(issuer.Validate(token, t0.AddMinutes(15)).IsValid);
        Assert.True(issuer.Validate(refreshed, t0.AddMinutes(20)).IsValid);

        int pruned = issuer.PruneRevokedTokens(t0.AddHours(2));
        Assert.Equal(1, pruned);
    }

    [Fact]
    public void SessionToken_RejectsTamperedTokenAndInvalidOptions()
    {
        SessionTokenIssuer issuer = new(new SessionTokenOptions { SecretKey = TestSecretKey });
        string token = issuer.Issue("bob");
        string tampered = token[..^3] + (token[^3] == 'A' ? 'B' : 'A') + token[^2..];

        Assert.False(issuer.Validate(tampered).IsValid);
        Assert.False(issuer.Validate("no-dot-separator").IsValid);
        Assert.False(issuer.Validate("").IsValid);

        Assert.Throws<ArgumentException>(() =>
            new SessionTokenIssuer(new SessionTokenOptions { SecretKey = [1, 2, 3] }));
        Assert.Throws<InvalidOperationException>(() => issuer.Refresh(tampered));
    }

    [Fact]
    public void FailedLoginThrottle_AppliesBackoffResetsAndPrunes()
    {
        FailedLoginThrottleGuard guard = new(new ThrottleOptions
        {
            MaxAttempts = 3,
            FailureWindow = TimeSpan.FromMinutes(10),
            BaseLockout = TimeSpan.FromMinutes(1),
            MaxLockout = TimeSpan.FromMinutes(5),
            BackoffMultiplier = 2.0
        });

        DateTimeOffset t0 = new(2026, 6, 1, 9, 0, 0, TimeSpan.Zero);
        Assert.True(guard.RecordFailure("user@example.com", t0).IsAllowed);
        Assert.True(guard.RecordFailure("user@example.com", t0.AddSeconds(10)).IsAllowed);

        ThrottleDecision firstLock = guard.RecordFailure("user@example.com", t0.AddSeconds(20));
        Assert.False(firstLock.IsAllowed);
        Assert.Equal(TimeSpan.FromMinutes(1), firstLock.RetryAfter);
        Assert.False(guard.CheckAllowed("user@example.com", t0.AddSeconds(40)).IsAllowed);

        DateTimeOffset afterFirst = t0.AddMinutes(2);
        Assert.True(guard.CheckAllowed("user@example.com", afterFirst).IsAllowed);

        guard.RecordFailure("user@example.com", afterFirst);
        guard.RecordFailure("user@example.com", afterFirst.AddSeconds(1));
        ThrottleDecision secondLock = guard.RecordFailure("user@example.com", afterFirst.AddSeconds(2));
        Assert.False(secondLock.IsAllowed);
        Assert.Equal(TimeSpan.FromMinutes(2), secondLock.RetryAfter);

        Assert.True(guard.Unlock("user@example.com"));
        guard.RecordSuccess("user@example.com");
        Assert.Null(guard.GetSnapshot("user@example.com"));

        guard.RecordFailure("stale-user", t0);
        int pruned = guard.PruneExpired(t0.AddHours(1));
        Assert.Equal(1, pruned);
    }

    [Fact]
    public void LeastPrivilegeAudit_DetectsAllRuleCodesAndComputesRemediation()
    {
        DateTimeOffset now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        PrincipleOfLeastPrivAudit audit = new(
            maxDirectPermissions: 4,
            staleThreshold: TimeSpan.FromDays(30));

        PrincipalPrivilegeAssignment clean = new(
            "reader-svc",
            ["select"],
            ["select"],
            now.AddDays(-1));

        PrincipalPrivilegeAssignment risky = new(
            "legacy-admin",
            ["*", "admin", "select", "insert", "update"],
            ["select"],
            now.AddDays(-90),
            IsServiceAccount: true);

        PrivilegeAuditReport report = audit.Audit([clean, risky], now);

        Assert.Equal(2, report.PrincipalsEvaluated);
        Assert.Equal(1, report.HighPrivilegePrincipalCount);
        Assert.Equal(4, report.TotalUnusedPermissions);

        string[] ruleCodes = report.Findings.Select(f => f.RuleCode).Distinct().ToArray();
        Assert.Contains(PrincipleOfLeastPrivAudit.RuleWildcardPermission, ruleCodes);
        Assert.Contains(PrincipleOfLeastPrivAudit.RuleExcessiveUnusedPermissions, ruleCodes);
        Assert.Contains(PrincipleOfLeastPrivAudit.RuleOverPrivilegedRole, ruleCodes);
        Assert.Contains(PrincipleOfLeastPrivAudit.RuleStalePrincipal, ruleCodes);
        Assert.Contains(PrincipleOfLeastPrivAudit.RuleAdminWithoutObservation, ruleCodes);

        IReadOnlyDictionary<AuditSeverity, int> summary =
            PrincipleOfLeastPrivAudit.SummarizeBySeverity(report);
        Assert.True(summary[AuditSeverity.Critical] >= 3);
        Assert.Equal(new[] { "select" }, PrincipleOfLeastPrivAudit.GetRemediationPermissions(risky));
        Assert.Equal(0.8, PrincipleOfLeastPrivAudit.CalculateExcessRatio(risky), precision: 2);
        Assert.Empty(audit.AuditSingle(clean, now));
    }
}
