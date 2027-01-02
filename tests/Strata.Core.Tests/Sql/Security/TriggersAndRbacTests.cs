using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Sql.Security;
using Xunit;

namespace Strata.Core.Tests.Sql.Security
{
    public sealed class TriggersAndRbacTests
    {
        [Fact]
        public void TriggerStore_RegistersOrdersAndFiltersUpdateColumns()
        {
            TriggerDefinitionStore store = new TriggerDefinitionStore();
            store.Register(new TriggerDefinition(
                "trg_b", "Orders", TriggerTiming.Before, TriggerEvent.Update, TriggerScope.ForEachRow, 20, "SET b = 1", true, new[] { "status" }));
            store.Register(new TriggerDefinition(
                "trg_a", "Orders", TriggerTiming.Before, TriggerEvent.Update, TriggerScope.ForEachRow, 10, "SET a = 1", true, new[] { "total", "discount" }));

            IReadOnlyList<TriggerDefinition> statusMatches =
                store.GetMatchingTriggers("orders", TriggerTiming.Before, TriggerEvent.Update, new[] { "status" });
            Assert.Single(statusMatches);
            Assert.Equal("trg_b", statusMatches[0].Name);

            IReadOnlyList<TriggerDefinition> allMatches =
                store.GetMatchingTriggers("orders", TriggerTiming.Before, TriggerEvent.Update, new[] { "status", "total" });
            Assert.Equal(new[] { "trg_a", "trg_b" }, allMatches.Select(t => t.Name).ToArray());

            store.SetEnabled("trg_a", false);
            Assert.Single(store.GetMatchingTriggers("orders", TriggerTiming.Before, TriggerEvent.Update));
            Assert.Equal(2, store.ListForTable("orders").Count);
        }

        [Fact]
        public void TriggerStore_ValidatesDuplicatesAndDropErrors()
        {
            TriggerDefinitionStore store = new TriggerDefinitionStore();
            TriggerDefinition def = new TriggerDefinition(
                "trg_ins", "Users", TriggerTiming.After, TriggerEvent.Insert, TriggerScope.ForEachRow, 1, "LOG()");
            store.Register(def);

            Assert.Throws<InvalidOperationException>(() => store.Register(def));
            store.Register(def with { Priority = 5 }, replaceIfExists: true);
            Assert.Equal(5, store.Get("trg_ins").Priority);

            Assert.Throws<ArgumentException>(() => store.Register(new TriggerDefinition(
                "bad", "Users", TriggerTiming.Before, TriggerEvent.Insert, TriggerScope.ForEachRow, 1, "X", true, new[] { "col" })));
            Assert.Throws<KeyNotFoundException>(() => store.Drop("missing"));
            Assert.False(store.Drop("missing", ifExists: true));
            Assert.Equal(1, store.DropAllForTable("Users"));
            Assert.Equal(0, store.Count);
        }

        [Fact]
        public void Dispatcher_MutatesRowAndSupportsCancellation()
        {
            TriggerDefinitionStore store = new TriggerDefinitionStore();
            store.Register(new TriggerDefinition("t_norm", "Accounts", TriggerTiming.Before, TriggerEvent.Insert, TriggerScope.ForEachRow, 1, "NORMALIZE"));
            store.Register(new TriggerDefinition("t_guard", "Accounts", TriggerTiming.Before, TriggerEvent.Insert, TriggerScope.ForEachRow, 2, "GUARD"));
            store.Register(new TriggerDefinition("t_after", "Accounts", TriggerTiming.After, TriggerEvent.Insert, TriggerScope.ForEachRow, 1, "AUDIT"));

            bool dmlRan = false;
            bool afterRan = false;
            TriggerBeforeAfterDispatcher dispatcher = new TriggerBeforeAfterDispatcher(store);
            dispatcher.RegisterHandler("t_norm", (_, ctx) =>
            {
                ctx.NewRow!["email"] = ctx.NewRow["email"]?.ToString()?.ToLowerInvariant();
                return TriggerHandlerResult.Continue;
            });
            dispatcher.RegisterHandler("t_guard", (_, ctx) =>
            {
                decimal balance = Convert.ToDecimal(ctx.NewRow!["balance"]);
                return balance < 0 ? TriggerHandlerResult.Abort("Negative balance") : TriggerHandlerResult.Continue;
            });
            dispatcher.RegisterHandler("t_after", (_, _) =>
            {
                afterRan = true;
                return TriggerHandlerResult.Continue;
            });

            Dictionary<string, object?> badRow = new Dictionary<string, object?> { ["email"] = "A@B.COM", ["balance"] = -5m };
            TriggerDispatchResult aborted = dispatcher.DispatchRoundTrip("Accounts", TriggerEvent.Insert, null, badRow, _ => dmlRan = true);
            Assert.True(aborted.Cancelled);
            Assert.Equal("Negative balance", aborted.CancelReason);
            Assert.False(dmlRan);
            Assert.False(afterRan);

            Dictionary<string, object?> goodRow = new Dictionary<string, object?> { ["email"] = "A@B.COM", ["balance"] = 100m };
            TriggerDispatchResult ok = dispatcher.DispatchRoundTrip("Accounts", TriggerEvent.Insert, null, goodRow, _ => dmlRan = true);
            Assert.False(ok.Cancelled);
            Assert.True(dmlRan);
            Assert.True(afterRan);
            Assert.Equal("a@b.com", ok.FinalNewRow!["email"]);
            Assert.Equal(3, ok.Executed.Count);
        }

        [Fact]
        public void Dispatcher_EnforcesRecursionDepthAndHandlesAfterErrors()
        {
            TriggerDefinitionStore store = new TriggerDefinitionStore();
            store.Register(new TriggerDefinition("t_err", "Logs", TriggerTiming.After, TriggerEvent.Insert, TriggerScope.ForEachRow, 1, "FAIL"));
            TriggerBeforeAfterDispatcher dispatcher = new TriggerBeforeAfterDispatcher(store, maxRecursionDepth: 2);
            dispatcher.RegisterHandler("t_err", (_, _) => throw new InvalidOperationException("boom"));

            Assert.Throws<InvalidOperationException>(() =>
                dispatcher.DispatchBefore("Logs", TriggerEvent.Insert, null, null, currentDepth: 2));

            TriggerDispatchResult result = dispatcher.DispatchAfter("Logs", TriggerEvent.Insert, null, null, stopOnError: false);
            Assert.Single(result.Executed);
            Assert.False(result.Executed[0].Succeeded);
            Assert.Equal("boom", result.Executed[0].ErrorMessage);
        }

        [Fact]
        public void AuditInterceptor_RecordsDiffsMasksSecretsAndVerifiesHashChain()
        {
            AuditTrailRowInterceptor audit = new AuditTrailRowInterceptor(
                maskedColumns: new[] { "password", "ssn" },
                excludedTables: new[] { "temp_cache" });

            Assert.Null(audit.RecordInsert("temp_cache", "1", new Dictionary<string, object?> { ["k"] = "v" }, "sys"));

            AuditEntry? ins = audit.RecordInsert(
                "users",
                "u-1",
                new Dictionary<string, object?> { ["name"] = "Alice", ["password"] = "secret1" },
                "admin",
                "corr-1",
                new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            Assert.NotNull(ins);
            Assert.Equal(AuditTrailRowInterceptor.RedactedMarker, ins!.AfterSnapshot!["password"]);

            AuditEntry? upd = audit.RecordUpdate(
                "users",
                "u-1",
                new Dictionary<string, object?> { ["name"] = "Alice", ["password"] = "secret1" },
                new Dictionary<string, object?> { ["name"] = "Alice B", ["password"] = "secret2" },
                "admin",
                "corr-2",
                new DateTimeOffset(2026, 1, 1, 0, 5, 0, TimeSpan.Zero));
            Assert.NotNull(upd);
            Assert.Equal(2, upd!.ChangedColumns.Count);
            Assert.Equal(AuditTrailRowInterceptor.RedactedMarker, upd.ChangedColumns.Single(c => c.ColumnName == "password").NewValue);

            Assert.Null(audit.RecordUpdate(
                "users",
                "u-1",
                new Dictionary<string, object?> { ["name"] = "Alice B" },
                new Dictionary<string, object?> { ["name"] = "Alice B" },
                "admin"));

            AuditEntry? del = audit.RecordDelete(
                "users",
                "u-1",
                new Dictionary<string, object?> { ["name"] = "Alice B" },
                "admin");
            Assert.NotNull(del);
            Assert.Equal(3, audit.Count);
            Assert.True(audit.VerifyIntegrity(out int failedIndex));
            Assert.Equal(-1, failedIndex);
            Assert.Equal(3, audit.GetEntriesForRow("users", "u-1").Count);
        }

        [Fact]
        public void RowLevelPolicy_CombinesRestrictiveAndPermissiveCorrectly()
        {
            RowLevelPolicyEvaluator evaluator = new RowLevelPolicyEvaluator(allowWhenNoPolicies: false);
            SecurityContext alice = new SecurityContext("alice", new[] { "analyst" }, "tenant-a");
            Dictionary<string, object?> ownRow = new Dictionary<string, object?> { ["tenant_id"] = "tenant-a", ["owner"] = "alice" };
            Dictionary<string, object?> otherTenant = new Dictionary<string, object?> { ["tenant_id"] = "tenant-b", ["owner"] = "alice" };
            Dictionary<string, object?> colleagueRow = new Dictionary<string, object?> { ["tenant_id"] = "tenant-a", ["owner"] = "bob" };

            Assert.False(evaluator.EvaluateRow("docs", PolicyOperation.Select, alice, ownRow).Allowed);

            evaluator.AddPolicy(new RowLevelPolicy("tenant_isolation", "docs", PolicyOperation.All, PolicyEffect.Restrictive, RowLevelPolicyEvaluator.TenantMatches("tenant_id")));
            evaluator.AddPolicy(new RowLevelPolicy("owner_access", "docs", PolicyOperation.Select, PolicyEffect.Permissive, RowLevelPolicyEvaluator.OwnerMatches("owner")));
            evaluator.AddPolicy(new RowLevelPolicy("admin_access", "docs", PolicyOperation.Select, PolicyEffect.Permissive, RowLevelPolicyEvaluator.RoleIn("admin")));

            Assert.True(evaluator.EvaluateRow("docs", PolicyOperation.Select, alice, ownRow).Allowed);
            Assert.False(evaluator.EvaluateRow("docs", PolicyOperation.Select, alice, otherTenant).Allowed);
            Assert.False(evaluator.EvaluateRow("docs", PolicyOperation.Select, alice, colleagueRow).Allowed);

            SecurityContext adminInTenantA = new SecurityContext("root", new[] { "admin" }, "tenant-a");
            Assert.Equal(2, evaluator.FilterRows("docs", PolicyOperation.Select, adminInTenantA, new[] { ownRow, otherTenant, colleagueRow }).Count);
            Assert.False(evaluator.EvaluateRow("docs", PolicyOperation.Select, adminInTenantA, otherTenant).Allowed);
        }

        [Fact]
        public void RbacMatrix_SupportsInheritanceWildcardsDenyAndGrantOption()
        {
            RoleBasedPermissionMatrix matrix = new RoleBasedPermissionMatrix();
            matrix.AddRoleInheritance("analyst", "reader");
            matrix.AddRoleInheritance("lead_analyst", "analyst");
            matrix.AssignRoleToUser("carol", "lead_analyst");

            matrix.Grant("reader", "public.*", DatabasePrivilege.Select);
            matrix.Grant("analyst", "public.reports", DatabasePrivilege.Insert | DatabasePrivilege.Update, withGrantOption: true);
            matrix.Deny("lead_analyst", "public.reports", DatabasePrivilege.Update);

            Assert.Throws<InvalidOperationException>(() => matrix.AddRoleInheritance("reader", "lead_analyst"));

            AccessDecision decision = matrix.CheckAccess("carol", "public.reports", DatabasePrivilege.Select | DatabasePrivilege.Insert | DatabasePrivilege.Update);
            Assert.False(decision.Allowed);
            Assert.Equal(DatabasePrivilege.Update, decision.MissingPrivileges);
            Assert.Contains("Explicitly denied", decision.Reason);
            Assert.Equal(DatabasePrivilege.Select | DatabasePrivilege.Insert, decision.EffectivePrivileges);

            Assert.True(matrix.CanGrant("carol", "public.reports", DatabasePrivilege.Insert));
            Assert.False(matrix.CanGrant("carol", "public.reports", DatabasePrivilege.Update));

            matrix.Revoke("analyst", "public.reports", DatabasePrivilege.Insert);
            Assert.Equal(DatabasePrivilege.Select, matrix.GetEffectivePrivileges("carol", "public.reports"));
            Assert.True(matrix.RevokeRoleFromUser("carol", "lead_analyst"));
            Assert.Equal(DatabasePrivilege.None, matrix.GetEffectivePrivileges("carol", "public.reports"));
        }
    }
}
