using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Security.Access;
using Xunit;

namespace Strata.Core.Tests.Security.Access;

public sealed class AccessControlTests
{
    [Fact]
    public void ObjectGrantRevokeStore_GrantInheritAndCheckPrivileges()
    {
        ObjectGrantRevokeStore store = new();
        store.RegisterObjectOwner("public.orders", "owner_role");
        store.AssignRole("alice", "analyst");
        store.AssignRole("analyst", "reader");

        store.Grant("owner_role", "reader", "public.orders", ObjectPrivilege.Select);

        Assert.True(store.HasPrivilege("owner_role", "public.orders", ObjectPrivilege.All));
        Assert.True(store.HasPrivilege("alice", "public.orders", ObjectPrivilege.Select));
        Assert.False(store.HasPrivilege("alice", "public.orders", ObjectPrivilege.Delete));
        Assert.Equal(ObjectPrivilege.Select, store.GetEffectivePrivileges("alice", "public.orders"));
        Assert.Contains("reader", store.GetEffectiveRoles("alice"));
    }

    [Fact]
    public void ObjectGrantRevokeStore_RevokeRestrictAndCascade()
    {
        ObjectGrantRevokeStore store = new();
        store.RegisterObjectOwner("public.ledger", "admin");
        store.Grant("admin", "bob", "public.ledger", ObjectPrivilege.Select, withGrantOption: true);
        store.Grant("bob", "carol", "public.ledger", ObjectPrivilege.Select);

        Assert.Throws<InvalidOperationException>(() =>
            store.Revoke("admin", "bob", "public.ledger", ObjectPrivilege.Select, cascade: false));

        int removed = store.Revoke("admin", "bob", "public.ledger", ObjectPrivilege.Select, cascade: true);

        Assert.Equal(2, removed);
        Assert.False(store.HasPrivilege("bob", "public.ledger", ObjectPrivilege.Select));
        Assert.False(store.HasPrivilege("carol", "public.ledger", ObjectPrivilege.Select));
    }

    [Fact]
    public void ObjectGrantRevokeStore_UnauthorizedGrantAndOptionOnlyRevoke()
    {
        ObjectGrantRevokeStore store = new();
        store.RegisterObjectOwner("public.secrets", "admin");
        store.Grant("admin", "bob", "public.secrets", ObjectPrivilege.Select, withGrantOption: false);

        Assert.Throws<UnauthorizedAccessException>(() =>
            store.Grant("bob", "eve", "public.secrets", ObjectPrivilege.Select));

        store.Grant("admin", "bob", "public.secrets", ObjectPrivilege.Select, withGrantOption: true);
        int affected = store.Revoke("admin", "bob", "public.secrets", ObjectPrivilege.Select, grantOptionOnly: true);

        Assert.Equal(1, affected);
        Assert.True(store.HasPrivilege("bob", "public.secrets", ObjectPrivilege.Select));
        Assert.Throws<UnauthorizedAccessException>(() =>
            store.Grant("bob", "eve", "public.secrets", ObjectPrivilege.Select));
    }

    [Fact]
    public void ColumnLevelAclEvaluator_DenyOverridesAllowAndProjectsColumns()
    {
        ColumnLevelAclEvaluator evaluator = new(defaultAllow: false);
        evaluator.AddRule("analyst", "hr.employees", "*", ColumnAccessMode.Read, isDeny: false);
        evaluator.AddRule("analyst", "hr.employees", "ssn", ColumnAccessMode.Read, isDeny: true, reason: "PII restricted");

        ColumnAclDecision decision = evaluator.Evaluate(
            "alice",
            new[] { "analyst" },
            "hr.employees",
            new[] { "id", "name", "ssn" },
            ColumnAccessMode.Read);

        Assert.False(decision.Allowed);
        Assert.Equal(new[] { "id", "name" }, decision.PermittedColumns);
        Assert.Equal(new[] { "ssn" }, decision.DeniedColumns);
        Assert.Equal("PII restricted", decision.Reason);
        Assert.Throws<UnauthorizedAccessException>(() =>
            evaluator.ValidateOrThrow("alice", new[] { "analyst" }, "hr.employees", new[] { "ssn" }, ColumnAccessMode.Read));
    }

    [Fact]
    public void ColumnLevelAclEvaluator_EffectiveMapAndRuleRemoval()
    {
        ColumnLevelAclEvaluator evaluator = new(defaultAllow: false);
        evaluator.AddRule("editor", "app.docs", "title", ColumnAccessMode.Write);
        evaluator.AddRule("editor", "app.docs", "body", ColumnAccessMode.Write);

        IReadOnlyDictionary<string, bool> map = evaluator.GetEffectiveColumnMap(
            "editor",
            null,
            "app.docs",
            new[] { "title", "body", "owner_id" },
            ColumnAccessMode.Write);

        Assert.True(map["title"]);
        Assert.True(map["body"]);
        Assert.False(map["owner_id"]);

        int removed = evaluator.RemoveRules("editor", "app.docs");
        Assert.Equal(2, removed);
        Assert.Equal(0, evaluator.RuleCount);
    }

    [Fact]
    public void RowFilterSecurityPolicy_CombinesPermissiveAndRestrictive()
    {
        RowFilterSecurityPolicy rls = new();
        rls.EnableRls("tenant.invoices");
        rls.AddPolicy(new RowPolicyDefinition(
            "tenant_iso",
            "tenant.invoices",
            RowPolicyCommand.Select,
            RowPolicyCombination.Permissive,
            new[] { "app_user" },
            "tenant_id = @app.tenant_id"));
        rls.AddPolicy(new RowPolicyDefinition(
            "active_only",
            "tenant.invoices",
            RowPolicyCommand.Select,
            RowPolicyCombination.Restrictive,
            new[] { "public" },
            "is_deleted = false"));

        RowPolicyEvaluationResult result = rls.EvaluatePredicate(
            "tenant.invoices",
            "alice",
            new[] { "app_user" },
            RowPolicyCommand.Select);

        Assert.False(result.Bypassed);
        Assert.False(result.DefaultDeny);
        Assert.Contains("tenant_id = @app.tenant_id", result.CombinedPredicate);
        Assert.Contains("is_deleted = false", result.CombinedPredicate);
        Assert.Equal(new[] { "tenant_iso", "active_only" }, result.AppliedPolicyNames);
    }

    [Fact]
    public void RowFilterSecurityPolicy_DefaultDenyBypassAndVariableResolution()
    {
        RowFilterSecurityPolicy rls = new();
        rls.EnableRls("tenant.payroll", forceForOwner: true);

        RowPolicyEvaluationResult denyResult = rls.EvaluatePredicate(
            "tenant.payroll", "owner", null, RowPolicyCommand.Select, isOwner: true);
        Assert.True(denyResult.DefaultDeny);
        Assert.Equal("1 = 0", denyResult.CombinedPredicate);

        RowPolicyEvaluationResult bypassResult = rls.EvaluatePredicate(
            "tenant.payroll", "admin", null, RowPolicyCommand.Select, isBypassRls: true);
        Assert.True(bypassResult.Bypassed);

        IReadOnlyList<string> vars = RowFilterSecurityPolicy.ExtractRequiredSessionVariables("tenant_id = @app.tid AND region = @app.reg");
        Assert.Equal(new[] { "app.tid", "app.reg" }, vars);

        string resolved = RowFilterSecurityPolicy.ResolvePredicate(
            "name = @app.user",
            new Dictionary<string, string> { ["app.user"] = "o'connor" });
        Assert.Equal("name = 'o''connor'", resolved);

        Assert.Throws<InvalidOperationException>(() =>
            RowFilterSecurityPolicy.ResolvePredicate("tenant_id = @missing", new Dictionary<string, string>()));
    }

    [Fact]
    public void SchemaSearchPathGuard_ValidatesAndDetectsUnsafeOrdering()
    {
        SchemaSearchPathGuard guard = new(maxPathLength: 5);
        guard.RegisterSchema("app", isTrusted: true, isPublicWritable: false, owner: "admin");
        guard.RegisterSchema("public", isTrusted: false, isPublicWritable: true, owner: "postgres");

        SearchPathValidationResult badResult = guard.ValidateSearchPath(
            new[] { "public", "pg_temp", "app" },
            "alice");

        Assert.False(badResult.IsSafe);
        Assert.True(badResult.ContainsTempSchema);
        Assert.False(badResult.TempPlacedExplicitlyLast);
        Assert.NotEmpty(badResult.Violations);

        IReadOnlyList<string> sanitized = guard.SanitizeSearchPath(
            new[] { "public", "pg_temp", "app", "invalid;drop" },
            "alice");
        Assert.Equal(new[] { "pg_catalog", "app" }, sanitized);
    }

    [Fact]
    public void SchemaSearchPathGuard_DetectsObjectShadowing()
    {
        SchemaSearchPathGuard guard = new();
        guard.RegisterSchema("app", isTrusted: true, isPublicWritable: false, owner: "admin");
        guard.RegisterSchema("staging", isTrusted: false, isPublicWritable: false, owner: "dev");

        ResolvedObjectResult resolved = guard.ResolveUnqualifiedObject(
            "compute_tax",
            new[] { "staging", "app" },
            (schema, obj) => (schema == "staging" || schema == "app") && obj == "compute_tax");

        Assert.True(resolved.Found);
        Assert.Equal("staging", resolved.ResolvedSchema);
        Assert.True(resolved.IsShadowingDetected);
        Assert.Equal(new[] { "staging", "app" }, resolved.CandidateSchemas);
    }

    [Fact]
    public void PrivilegeEscalationCheck_DetectsReachabilityCyclesAndGrants()
    {
        PrivilegeEscalationCheck check = new();
        check.RegisterPrivilegedRole("superuser");
        check.AddRoleMembership("alice", "dev");
        check.AddRoleMembership("dev", "ops", isAdminOption: true);
        check.AddRoleMembership("ops", "superuser", isAdminOption: true);
        check.AddRoleMembership("cycle_a", "cycle_b");
        check.AddRoleMembership("cycle_b", "cycle_a");
        check.AddObjectGrant("public", "core.audit_log", ObjectPrivilege.Drop);
        check.AddObjectGrant("dev", "core.reset_pwd", ObjectPrivilege.Alter, isSecurityDefiner: true);

        Assert.True(check.CanReachRole("alice", "superuser"));
        Assert.Equal(new[] { "alice", "dev", "ops", "superuser" }, check.FindShortestEscalationPath("alice", "superuser"));

        EscalationReport report = check.Analyze();
        Assert.True(report.HasCritical);
        Assert.True(report.HasHigh);
        Assert.Contains(report.Findings, f => f.Code == "ESC001" && f.Principal == "alice");
        Assert.Contains(report.Findings, f => f.Code == "ESC002");
        Assert.Contains(report.Findings, f => f.Code == "ESC003" && f.Principal == "ops");
        Assert.Contains(report.Findings, f => f.Code == "ESC004" && f.Target == "core.audit_log");
        Assert.Contains(report.Findings, f => f.Code == "ESC005" && f.Target == "core.reset_pwd");
    }
}
