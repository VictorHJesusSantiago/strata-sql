using System;
using System.Collections.Generic;
using Strata.Core.Sql.ForeignKeys;
using Xunit;

namespace Strata.Core.Tests.Sql.ForeignKeys;

public sealed class AlterAndFkTests
{
    [Fact]
    public void AlterPlanner_AddDropRename_ReindexesAndTracksLocks()
    {
        TableSchemaSnapshot schema = new(
            "orders",
            new[]
            {
                new TableColumnSchema("id", "INT", 0, false, null, true),
                new TableColumnSchema("customer_id", "INT", 1, false, null, false),
                new TableColumnSchema("notes", "TEXT", 2, true, null, false)
            },
            new[] { "customer_id" },
            new[] { "customer_id" },
            new[] { "order_items" });

        AlterTableAddDropPlanner planner = new();
        AlterTablePlan plan = planner.Plan(
            schema,
            new[]
            {
                new AlterColumnOperation(AlterActionKind.AddColumn, "status", "VARCHAR(20)", false, "'NEW'"),
                new AlterColumnOperation(AlterActionKind.RenameColumn, "notes", NewColumnName: "memo"),
                new AlterColumnOperation(AlterActionKind.DropColumn, "customer_id", Cascade: true)
            });

        Assert.Equal(3, plan.ResultingColumns.Count);
        Assert.Equal("memo", plan.ResultingColumns[1].Name);
        Assert.Equal("status", plan.ResultingColumns[2].Name);
        Assert.Equal(2, plan.ResultingColumns[2].Ordinal);
        Assert.Equal(AlterColumnLockLevel.AccessExclusive, plan.HighestLockLevel);
        Assert.False(AlterTableAddDropPlanner.CanExecuteOnline(plan));
        Assert.Contains("INDEX(customer_id)", plan.DroppedDependencies);
        Assert.Contains("FOREIGN_KEY(customer_id)", plan.DroppedDependencies);
    }

    [Fact]
    public void AlterPlanner_RejectsInvalidNotNullAndLastColumnDrop()
    {
        TableSchemaSnapshot single = new(
            "tiny",
            new[] { new TableColumnSchema("id", "INT", 0, false, null, true) },
            Array.Empty<string>(),
            Array.Empty<string>(),
            Array.Empty<string>());

        AlterTableAddDropPlanner planner = new();

        Assert.Throws<InvalidOperationException>(() =>
            planner.Plan(single, new[] { new AlterColumnOperation(AlterActionKind.AddColumn, "code", "INT", false) }));

        Assert.Throws<InvalidOperationException>(() =>
            planner.Plan(single, new[] { new AlterColumnOperation(AlterActionKind.DropColumn, "id", Cascade: true) }));

        AlterTablePlan rewritePlan = planner.Plan(
            single,
            new[] { new AlterColumnOperation(AlterActionKind.AddColumn, "token", "UUID", false, "GEN_RANDOM_UUID()") });
        Assert.True(rewritePlan.RequiresTableRewrite);
    }

    [Fact]
    public void CascadeGraph_OrdersTablesAndDetectsConflictsAndCycles()
    {
        ForeignKeyCascadeGraph graph = new();
        graph.AddForeignKey(new ForeignKeyEdge("fk_orders_cust", "orders", new[] { "cust_id" }, "customers", new[] { "id" }, ReferentialAction.Cascade, ReferentialAction.NoAction));
        graph.AddForeignKey(new ForeignKeyEdge("fk_items_orders", "order_items", new[] { "order_id" }, "orders", new[] { "id" }, ReferentialAction.Cascade, ReferentialAction.NoAction));
        graph.AddForeignKey(new ForeignKeyEdge("fk_items_cust", "order_items", new[] { "cust_id" }, "customers", new[] { "id" }, ReferentialAction.SetNull, ReferentialAction.NoAction));

        Assert.False(graph.HasCycle());
        IReadOnlyList<string> insertOrder = graph.GetTopologicalInsertOrder();
        Assert.Equal("customers", insertOrder[0]);
        Assert.Equal("orders", insertOrder[1]);
        Assert.Equal("order_items", insertOrder[2]);

        IReadOnlyList<string> deleteOrder = graph.GetTopologicalDeleteOrder();
        Assert.Equal("order_items", deleteOrder[0]);

        IReadOnlyList<string> conflicts = graph.DetectCascadeConflicts("customers");
        Assert.Single(conflicts);
        Assert.Contains("order_items", conflicts[0]);

        graph.AddForeignKey(new ForeignKeyEdge("fk_cycle", "customers", new[] { "fav_item" }, "order_items", new[] { "id" }, ReferentialAction.Cascade, ReferentialAction.NoAction));
        Assert.True(graph.HasCycle());
        Assert.Throws<InvalidOperationException>(() => graph.GetTopologicalInsertOrder());
        Assert.Throws<InvalidOperationException>(() => graph.PlanDeleteCascade("customers"));
    }

    [Fact]
    public void ReferentialIntegrityChecker_HandlesMatchModesAndParentDelete()
    {
        ReferentialIntegrityChecker checker = new();
        IReadOnlyList<IReadOnlyDictionary<string, object?>> parents = new[]
        {
            new Dictionary<string, object?> { ["tenant_id"] = 1, ["user_id"] = 10L },
            new Dictionary<string, object?> { ["tenant_id"] = 1, ["user_id"] = 20L }
        };

        ForeignKeyDefinition fkSimple = new("fk_s", "docs", new[] { "t", "u" }, "users", new[] { "tenant_id", "user_id" }, MatchMode.Simple);
        ForeignKeyDefinition fkFull = fkSimple with { MatchMode = MatchMode.Full };
        ForeignKeyDefinition fkPartial = fkSimple with { MatchMode = MatchMode.Partial };

        Dictionary<string, object?> partialRow = new() { ["t"] = 1, ["u"] = null };
        Assert.Null(checker.CheckChildRow(fkSimple, partialRow, parents));
        Assert.NotNull(checker.CheckChildRow(fkFull, partialRow, parents));
        Assert.Null(checker.CheckChildRow(fkPartial, partialRow, parents));

        Dictionary<string, object?> goodRow = new() { ["t"] = 1, ["u"] = 10 };
        Assert.Null(checker.CheckChildRow(fkFull, goodRow, parents));

        IReadOnlyList<IntegrityViolation> deleteViolations = checker.CheckParentDelete(fkSimple, parents[0], new[] { goodRow });
        Assert.Single(deleteViolations);

        Assert.True(checker.AreParentKeysUnique(new[] { "tenant_id", "user_id" }, parents, out _));
        Assert.NotEqual(
            ReferentialIntegrityChecker.BuildCompositeKey(new object?[] { null }),
            ReferentialIntegrityChecker.BuildCompositeKey(new object?[] { string.Empty }));
    }

    [Fact]
    public void DomainRegistry_ValidatesInheritanceDefaultsAndCascadeDrop()
    {
        DomainConstraintRegistry registry = new();
        registry.CreateDomain(
            "percentage",
            "DECIMAL",
            isNullable: false,
            defaultValue: 0m,
            rules: new[] { DomainConstraintRegistry.CreateRangeRule("range_0_100", 0m, 100m) });
        registry.CreateDomain(
            "passing_score",
            "DECIMAL",
            isNullable: false,
            parentDomainName: "percentage",
            rules: new[] { DomainConstraintRegistry.CreateRangeRule("min_60", 60m, 100m) });
        registry.RegisterColumnUsage("passing_score", "exams.score");

        Assert.False(registry.ValidateValue("passing_score", null).IsValid);
        Assert.False(registry.ValidateValue("passing_score", 50m).IsValid);
        Assert.True(registry.ValidateValue("passing_score", 85m).IsValid);
        Assert.Equal(0m, registry.ResolveDefaultValue("passing_score"));

        Assert.Throws<InvalidOperationException>(() => registry.DropDomain("percentage", cascade: false));
        IReadOnlyList<string> dropped = registry.DropDomain("percentage", cascade: true);
        Assert.Equal(2, dropped.Count);
        Assert.Equal(0, registry.Count);
    }

    [Fact]
    public void DeferrableQueue_SupportsSavepointsAndTimingTransitions()
    {
        DeferrableConstraintQueue queue = new();
        queue.RegisterConstraint(new DeferrableConstraintConfig("fk_deferred", true, ConstraintTiming.Deferred));
        queue.RegisterConstraint(new DeferrableConstraintConfig("fk_strict", false, ConstraintTiming.Immediate));

        Assert.Throws<InvalidOperationException>(() =>
            queue.SetConstraintTiming("fk_strict", ConstraintTiming.Deferred));

        bool rowExists = false;
        Assert.Null(queue.EnqueueOrVerify("fk_deferred", "nodes", "r1", () => rowExists ? null : "missing parent"));
        queue.CreateSavepoint("sp1");
        Assert.Null(queue.EnqueueOrVerify("fk_deferred", "nodes", "r2", () => "bad row"));
        Assert.Equal(2, queue.PendingCount);

        queue.RollbackToSavepoint("sp1");
        Assert.Equal(1, queue.PendingCount);

        rowExists = true;
        IReadOnlyList<DeferredCheckFailure> failures = queue.SetConstraintTiming("fk_deferred", ConstraintTiming.Immediate);
        Assert.Empty(failures);
        Assert.Equal(0, queue.PendingCount);

        DeferredCheckFailure? immediateFail = queue.EnqueueOrVerify("fk_strict", "edges", "e1", () => "broken");
        Assert.NotNull(immediateFail);
    }
}
