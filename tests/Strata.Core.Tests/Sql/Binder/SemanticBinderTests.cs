using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Sql.Binder;
using Xunit;

namespace Strata.Core.Tests.Sql.Binder;

public sealed class SemanticBinderTests
{
    [Fact]
    public void ScopeAliasResolver_HandlesNestedScopesAndShadowing()
    {
        var resolver = new ScopeAliasResolver();
        resolver.RegisterAlias("u", "dbo.users", new[] { "id", "name", "email" });
        resolver.RegisterAlias("o", "dbo.orders", new[] { "id", "user_id", "total" });

        var innerDepth = resolver.PushScope(ScopeKind.Subquery, "sub1");
        Assert.Equal(1, innerDepth);
        resolver.RegisterAlias("u", "dbo.archived_users", new[] { "id", "name" });

        Assert.True(resolver.IsShadowed("u"));
        Assert.False(resolver.IsShadowed("o"));
        Assert.Equal("dbo.archived_users", resolver.Resolve("u").SourceName);
        Assert.Equal("dbo.orders", resolver.Resolve("o").SourceName);
        Assert.Equal(2, resolver.GetScopeChain("u").Count);
        Assert.Equal(2, resolver.GetVisibleAliases().Count);

        resolver.PopScope();
        Assert.Equal("dbo.users", resolver.Resolve("u").SourceName);
        Assert.Throws<InvalidOperationException>(() => resolver.PopScope());
    }

    [Fact]
    public void ScopeAliasResolver_RejectsDuplicateAliasAndRespectsVisibility()
    {
        var resolver = new ScopeAliasResolver();
        resolver.RegisterAlias("t", "public.items", new[] { "id", "sku" }, isVisibleToOuter: false);
        Assert.Throws<InvalidOperationException>(() =>
            resolver.RegisterAlias("T", "public.other", new[] { "id" }));

        resolver.PushScope(ScopeKind.Subquery);
        Assert.False(resolver.TryResolve("t", out _));
        Assert.Throws<KeyNotFoundException>(() => resolver.Resolve("t"));
        Assert.Equal("users", ScopeAliasResolver.GetEffectiveAlias(null, "analytics.users"));
        Assert.Equal("u", ScopeAliasResolver.GetEffectiveAlias(" u ", "analytics.users"));
    }

    [Fact]
    public void ColumnAmbiguityChecker_DetectsAmbiguityAndCoalescedJoins()
    {
        var checker = new ColumnAmbiguityChecker();
        checker.AddSource("u", new[] { "id", "name", "org_id" });
        checker.AddSource("o", new[] { "id", "org_id", "amount" });

        var ambiguous = checker.CheckReference("id");
        Assert.False(ambiguous.IsResolved);
        Assert.True(ambiguous.IsAmbiguous);
        Assert.Equal(new[] { "o", "u" }, ambiguous.CandidateQualifiers);
        Assert.Equal(new[] { "id", "org_id" }, checker.GetAmbiguousColumns());
        Assert.Equal(new[] { "o.id", "u.id" }, checker.SuggestQualifiedNames("id"));

        var qualified = checker.CheckReference("u.id");
        Assert.True(qualified.IsResolved);
        Assert.Equal("u", qualified.ResolvedQualifier);

        checker.RegisterUsingColumns(new[] { "org_id" });
        var usingResult = checker.CheckReference("org_id");
        Assert.True(usingResult.IsResolved);
        Assert.Equal(new[] { "id" }, checker.GetAmbiguousColumns());
    }

    [Fact]
    public void ColumnAmbiguityChecker_HandlesNaturalJoinAndErrorPaths()
    {
        var checker = new ColumnAmbiguityChecker();
        checker.AddSource("a", new[] { "k1", "k2", "val_a" });
        checker.AddSource("b", new[] { "k2", "val_b" });

        var shared = checker.RegisterNaturalJoin("a", "b");
        Assert.Equal(new[] { "k2" }, shared);
        Assert.True(checker.ValidateOrThrow("k2").IsResolved);
        Assert.Throws<InvalidOperationException>(() => checker.ValidateOrThrow("a.b.c"));
        Assert.Throws<InvalidOperationException>(() => checker.ValidateOrThrow("missing_col"));
        Assert.Throws<InvalidOperationException>(() => checker.RegisterUsingColumns(new[] { "val_a" }));

        var wrongSource = checker.CheckReference("a.val_b");
        Assert.False(wrongSource.IsResolved);
        Assert.Contains("b.val_b", wrongSource.DiagnosticMessage);
        Assert.True(checker.RemoveSource("b"));
        Assert.Equal(1, checker.SourceCount);
    }

    [Fact]
    public void AggregateGroupingValidator_ValidatesGroupedAndForbiddenClauses()
    {
        var validator = new AggregateGroupingValidator();
        Assert.True(AggregateGroupingValidator.IsAggregateFunction("json_arrayagg"));
        Assert.False(AggregateGroupingValidator.IsAggregateFunction("lower"));

        var selectValid = new[]
        {
            BoundExpression.Column("dept", "e"),
            BoundExpression.Aggregate("COUNT", BoundExpression.Column("id", "e"))
        };
        var groupByValid = new[] { BoundExpression.Column("dept", "e") };
        var havingValid = new[] { BoundExpression.Aggregate("SUM", BoundExpression.Column("salary", "e")) };

        Assert.Empty(validator.ValidateQuery(selectValid, groupByValid, havingList: havingValid));

        var selectInvalid = new[]
        {
            BoundExpression.Column("dept", "e"),
            BoundExpression.Column("salary", "e"),
            BoundExpression.Aggregate("SUM", BoundExpression.Aggregate("COUNT", BoundExpression.Column("id", "e")))
        };
        var whereInvalid = new[] { BoundExpression.Aggregate("COUNT", BoundExpression.Literal("*")) };
        var groupByInvalid = new[] { BoundExpression.Window("ROW_NUMBER") };
        var havingInvalid = new[] { BoundExpression.Window("RANK") };

        var issues = validator.ValidateQuery(selectInvalid, groupByInvalid, whereInvalid, havingInvalid);
        var codes = issues.Select(static i => i.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.Contains("AGG_IN_WHERE", codes);
        Assert.Contains("WINDOW_IN_GROUP_BY", codes);
        Assert.Contains("WINDOW_IN_HAVING", codes);
        Assert.Contains("NESTED_AGGREGATE", codes);
        Assert.Contains("UNGROUPED_COLUMN", codes);
    }

    [Fact]
    public void TypeCompatibilityBinder_BindsOperatorsCaseSetOpsAndJsonFunctions()
    {
        var binder = new TypeCompatibilityBinder();

        Assert.True(binder.CanImplicitlyCast(SqlTypeKind.Int32, SqlTypeKind.Decimal));
        Assert.False(binder.CanImplicitlyCast(SqlTypeKind.Float64, SqlTypeKind.Int32));
        Assert.Equal(SqlTypeKind.Timestamp, binder.GetCommonType(SqlTypeKind.Date, SqlTypeKind.Timestamp));
        Assert.Null(binder.GetCommonType(SqlTypeKind.Boolean, SqlTypeKind.Text));

        var divResult = binder.BindBinaryOperator(BinaryOpKind.Divide, SqlTypeKind.Int32, SqlTypeKind.Int64);
        Assert.True(divResult.IsCompatible);
        Assert.Equal(SqlTypeKind.Float64, divResult.ResultType);

        var jsonResult = binder.BindBinaryOperator(BinaryOpKind.JsonExtractText, SqlTypeKind.Json, SqlTypeKind.Text);
        Assert.True(jsonResult.IsCompatible);
        Assert.Equal(SqlTypeKind.Text, jsonResult.ResultType);

        var badConcat = binder.BindBinaryOperator(BinaryOpKind.Concat, SqlTypeKind.Text, SqlTypeKind.Int32);
        Assert.False(badConcat.IsCompatible);

        var caseResult = binder.BindCaseExpression(new[] { SqlTypeKind.Null, SqlTypeKind.Int32, SqlTypeKind.Decimal });
        Assert.True(caseResult.IsCompatible);
        Assert.Equal(SqlTypeKind.Decimal, caseResult.ResultType);

        var unionResult = binder.BindSetOperation(
            "UNION",
            new[] { SqlTypeKind.Int32, SqlTypeKind.Text },
            new[] { SqlTypeKind.Int64, SqlTypeKind.Null });
        Assert.Equal(2, unionResult.Count);
        Assert.All(unionResult, static r => Assert.True(r.IsCompatible));
        Assert.Equal(SqlTypeKind.Int64, unionResult[0].ResultType);
        Assert.Throws<InvalidOperationException>(() =>
            binder.BindSetOperation("INTERSECT", new[] { SqlTypeKind.Int32 }, new[] { SqlTypeKind.Int32, SqlTypeKind.Text }));

        var jsonObj = binder.BindFunctionCall("JSON_OBJECT", new[] { SqlTypeKind.Text, SqlTypeKind.Int32 });
        Assert.True(jsonObj.IsCompatible);
        Assert.Equal(SqlTypeKind.Json, jsonObj.ResultType);
    }

    [Fact]
    public void SubqueryCorrelationBinder_DetectsCorrelationRulesAndCycles()
    {
        var resolver = new ScopeAliasResolver();
        resolver.RegisterAlias("c", "customers", new[] { "id", "region" });
        var midDepth = resolver.PushScope(ScopeKind.Subquery, "mid");
        resolver.RegisterAlias("o", "orders", new[] { "id", "customer_id", "total" });
        var deepDepth = resolver.PushScope(ScopeKind.Subquery, "deep");

        var binder = new SubqueryCorrelationBinder(resolver, maxCorrelationDepth: 4);

        var multiLevel = binder.BindSubquery(
            "sq_deep",
            SubqueryKind.Exists,
            deepDepth,
            new[] { "p.id", "o.total", "c.region" },
            new[] { "p" },
            new[] { "id" });

        Assert.True(multiLevel.IsCorrelated);
        Assert.Equal("MultiLevelCorrelated", multiLevel.CorrelationLevel);
        Assert.Empty(multiLevel.Errors);
        Assert.Equal(2, binder.GetOuterDependencies("sq_deep").Count);

        var illegalDerived = binder.BindSubquery(
            "sq_derived",
            SubqueryKind.DerivedTable,
            midDepth,
            new[] { "c.id" },
            Array.Empty<string>());
        Assert.NotEmpty(illegalDerived.Errors);

        var lateralAllowed = binder.BindSubquery(
            "sq_lateral",
            SubqueryKind.Lateral,
            midDepth,
            new[] { "c.id" },
            Array.Empty<string>());
        Assert.Empty(lateralAllowed.Errors);
        Assert.True(lateralAllowed.References[0].IsLateralAllowed);

        binder.RegisterDependency("sq_root", "sq_mid");
        binder.RegisterDependency("sq_mid", "sq_leaf");
        Assert.False(binder.HasCyclicDependency());
        var order = binder.BuildExecutionOrder().ToList();
        Assert.True(order.IndexOf("sq_leaf") < order.IndexOf("sq_mid"));
        Assert.True(order.IndexOf("sq_mid") < order.IndexOf("sq_root"));

        binder.RegisterDependency("sq_leaf", "sq_root");
        Assert.True(binder.HasCyclicDependency());
        Assert.Throws<InvalidOperationException>(() => binder.BuildExecutionOrder());
    }
}
