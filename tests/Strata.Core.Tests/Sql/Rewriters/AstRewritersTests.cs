using System;
using System.Collections.Generic;
using Strata.Core.Catalog;
using Strata.Core.Sql;
using Strata.Core.Sql.Rewriters;
using Xunit;

namespace Strata.Core.Tests.Sql.Rewriters;

public sealed class AstRewritersTests
{
    private static SchemaCatalog CreateSampleCatalog()
    {
        SchemaCatalog catalog = new();
        catalog.RegisterTable(new TableSchema(
            "users",
            new[]
            {
                new ColumnDefinition("id", ColumnType.Int, IsPrimaryKey: true, IsNullable: false),
                new ColumnDefinition("name", ColumnType.Text, IsPrimaryKey: false, IsNullable: false),
                new ColumnDefinition("active", ColumnType.Bool, IsPrimaryKey: false, IsNullable: false),
                new ColumnDefinition("score", ColumnType.Real, IsPrimaryKey: false, IsNullable: true)
            },
            FirstDataPageId: 1));
        catalog.RegisterTable(new TableSchema(
            "orders",
            new[]
            {
                new ColumnDefinition("id", ColumnType.Int, IsPrimaryKey: true, IsNullable: false),
                new ColumnDefinition("user_id", ColumnType.Int, IsPrimaryKey: false, IsNullable: false),
                new ColumnDefinition("total", ColumnType.Real, IsPrimaryKey: false, IsNullable: false)
            },
            FirstDataPageId: 2));
        return catalog;
    }

    [Fact]
    public void ViewExpansionRewriter_ExpandsNestedViewsAndMergesPredicates()
    {
        ViewExpansionRewriter rewriter = new();
        SelectStmt baseView = new(
            new[] { new SelectItem(new ColumnRefExpr(null, "id"), null), new SelectItem(new ColumnRefExpr(null, "name"), "user_name") },
            "users",
            Array.Empty<JoinClause>(),
            new BinaryExpr(new ColumnRefExpr(null, "active"), "=", new LiteralExpr(true, ColumnType.Bool)),
            Array.Empty<string>(),
            Array.Empty<OrderByItem>(),
            Limit: 100);
        SelectStmt nestedView = new(
            new[] { new SelectItem(new StarExpr(), null) },
            "active_users",
            Array.Empty<JoinClause>(),
            new BinaryExpr(new ColumnRefExpr(null, "id"), ">", new LiteralExpr(10L, ColumnType.Int)),
            Array.Empty<string>(),
            Array.Empty<OrderByItem>(),
            Limit: 50);

        rewriter.RegisterView("active_users", baseView);
        rewriter.RegisterView("recent_active_users", nestedView);

        SelectStmt query = new(
            new[] { new SelectItem(new ColumnRefExpr(null, "user_name"), null) },
            "recent_active_users",
            Array.Empty<JoinClause>(),
            new BinaryExpr(new ColumnRefExpr(null, "user_name"), "=", new LiteralExpr("Ana", ColumnType.Text)),
            Array.Empty<string>(),
            new[] { new OrderByItem("user_name", false) },
            Limit: 10);

        ViewExpansionResult result = rewriter.Rewrite(query);

        Assert.Equal("users", result.Statement.FromTable);
        Assert.Equal(2, result.ExpandedViews.Count);
        Assert.Equal(2, result.MaxDepthReached);
        Assert.Equal(10, result.Statement.Limit);
        Assert.Equal("name", Assert.IsType<ColumnRefExpr>(result.Statement.Columns[0].Expression).ColumnName);
        Assert.Equal("name", result.Statement.OrderBy[0].ColumnName);
        Assert.IsType<BinaryExpr>(result.Statement.WhereClause);
    }

    [Fact]
    public void ViewExpansionRewriter_DetectsCyclesAndDepthLimit()
    {
        ViewExpansionRewriter rewriter = new();
        rewriter.RegisterView("v1", new SelectStmt(new[] { new SelectItem(new StarExpr(), null) }, "v2", Array.Empty<JoinClause>(), null, Array.Empty<string>(), Array.Empty<OrderByItem>(), null));
        rewriter.RegisterView("v2", new SelectStmt(new[] { new SelectItem(new StarExpr(), null) }, "v1", Array.Empty<JoinClause>(), null, Array.Empty<string>(), Array.Empty<OrderByItem>(), null));

        SelectStmt query = new(new[] { new SelectItem(new StarExpr(), null) }, "v1", Array.Empty<JoinClause>(), null, Array.Empty<string>(), Array.Empty<OrderByItem>(), null);
        Assert.Throws<InvalidOperationException>(() => rewriter.Rewrite(query));

        ViewExpansionRewriter shallow = new(maxExpansionDepth: 1);
        shallow.RegisterView("a", new SelectStmt(new[] { new SelectItem(new StarExpr(), null) }, "b", Array.Empty<JoinClause>(), null, Array.Empty<string>(), Array.Empty<OrderByItem>(), null));
        shallow.RegisterView("b", new SelectStmt(new[] { new SelectItem(new StarExpr(), null) }, "users", Array.Empty<JoinClause>(), null, Array.Empty<string>(), Array.Empty<OrderByItem>(), null));
        SelectStmt deepQuery = new(new[] { new SelectItem(new StarExpr(), null) }, "a", Array.Empty<JoinClause>(), null, Array.Empty<string>(), Array.Empty<OrderByItem>(), null);
        Assert.Throws<InvalidOperationException>(() => shallow.Rewrite(deepQuery));
    }

    [Fact]
    public void DefaultConstraintInjector_InjectsMissingAndReplacesNulls()
    {
        SchemaCatalog catalog = CreateSampleCatalog();
        DefaultConstraintInjector injector = new(replaceExplicitNulls: true);
        injector.RegisterDefault("users", "active", new LiteralExpr(true, ColumnType.Bool));
        injector.RegisterDefault("users", "score", new LiteralExpr(1.5d, ColumnType.Real));

        InsertStmt insert = new(
            "users",
            new[] { "id", "name", "score" },
            new SqlExpr[] { new LiteralExpr(1L, ColumnType.Int), new LiteralExpr("Bob", ColumnType.Text), new LiteralExpr(null, ColumnType.Real) });

        DefaultInjectionResult result = injector.Inject(insert, catalog);

        Assert.Contains("active", result.InjectedColumns);
        Assert.Contains("score", result.ReplacedNullColumns);
        Assert.Equal(4, result.Statement.Columns!.Count);
        Assert.Equal(4, result.Statement.Values.Count);
        Assert.Empty(injector.FindMissingRequiredColumns(result.Statement, catalog));
    }

    [Fact]
    public void DefaultConstraintInjector_RejectsMissingRequiredAndDuplicateColumns()
    {
        SchemaCatalog catalog = CreateSampleCatalog();
        DefaultConstraintInjector injector = new();

        InsertStmt missingActive = new(
            "users",
            new[] { "id", "name" },
            new SqlExpr[] { new LiteralExpr(1L, ColumnType.Int), new LiteralExpr("Eve", ColumnType.Text) });
        Assert.Throws<InvalidOperationException>(() => injector.Inject(missingActive, catalog));

        InsertStmt dupCol = new(
            "users",
            new[] { "id", "id" },
            new SqlExpr[] { new LiteralExpr(1L, ColumnType.Int), new LiteralExpr(2L, ColumnType.Int) });
        Assert.Throws<InvalidOperationException>(() => injector.Inject(dupCol, catalog));
    }

    [Fact]
    public void StarWildcardExpander_ExpandsJoinAndPreservesCountStar()
    {
        SchemaCatalog catalog = CreateSampleCatalog();
        StarWildcardExpander expander = new(new StarExpansionOptions(QualifyWithTableWhenJoined: true));

        SelectStmt query = new(
            new[]
            {
                new SelectItem(new StarExpr(), null),
                new SelectItem(new AggregateExpr("COUNT", new StarExpr()), "total_rows")
            },
            "users",
            new[]
            {
                new JoinClause(
                    "orders",
                    new BinaryExpr(new ColumnRefExpr("users", "id"), "=", new ColumnRefExpr("orders", "user_id")))
            },
            null,
            Array.Empty<string>(),
            Array.Empty<OrderByItem>(),
            null);

        Dictionary<string, string> aliases = new(StringComparer.OrdinalIgnoreCase) { ["users"] = "u", ["orders"] = "o" };
        StarExpansionResult result = expander.Expand(query, catalog, aliases);

        Assert.Equal(1, result.ExpandedStarCount);
        Assert.Equal(8, result.Statement.Columns.Count);
        Assert.Contains("u.id", result.ResolvedColumns);
        Assert.Contains("o.total", result.ResolvedColumns);
        AggregateExpr countExpr = Assert.IsType<AggregateExpr>(result.Statement.Columns[7].Expression);
        Assert.IsType<StarExpr>(countExpr.Argument);
    }

    [Fact]
    public void StarWildcardExpander_ThrowsOnUnknownTableOrAliasedStar()
    {
        SchemaCatalog catalog = CreateSampleCatalog();
        StarWildcardExpander expander = new();

        SelectStmt unknown = new(new[] { new SelectItem(new StarExpr(), null) }, "missing_tbl", Array.Empty<JoinClause>(), null, Array.Empty<string>(), Array.Empty<OrderByItem>(), null);
        Assert.Throws<InvalidOperationException>(() => expander.Expand(unknown, catalog));

        SelectStmt aliased = new(new[] { new SelectItem(new StarExpr(), "bad") }, "users", Array.Empty<JoinClause>(), null, Array.Empty<string>(), Array.Empty<OrderByItem>(), null);
        Assert.Throws<InvalidOperationException>(() => expander.Expand(aliased, catalog));
    }

    [Fact]
    public void ImplicitCastRewriter_CoercesInsertAndWhereLiterals()
    {
        SchemaCatalog catalog = CreateSampleCatalog();
        ImplicitCastRewriter rewriter = new();

        InsertStmt insert = new(
            "users",
            new[] { "id", "name", "active", "score" },
            new SqlExpr[]
            {
                new LiteralExpr("42", ColumnType.Text),
                new LiteralExpr(99L, ColumnType.Int),
                new LiteralExpr("true", ColumnType.Text),
                new LiteralExpr(7L, ColumnType.Int)
            });

        CastRewriteReport insertReport = rewriter.Rewrite(insert, catalog);
        InsertStmt rewrittenInsert = Assert.IsType<InsertStmt>(insertReport.Statement);

        Assert.Equal(4, insertReport.CastCount);
        Assert.Equal(42L, Assert.IsType<LiteralExpr>(rewrittenInsert.Values[0]).Value);
        Assert.Equal("99", Assert.IsType<LiteralExpr>(rewrittenInsert.Values[1]).Value);
        Assert.Equal(true, Assert.IsType<LiteralExpr>(rewrittenInsert.Values[2]).Value);
        Assert.Equal(7.0d, Assert.IsType<LiteralExpr>(rewrittenInsert.Values[3]).Value);

        SelectStmt badSelect = new(
            new[] { new SelectItem(new ColumnRefExpr(null, "id"), null) },
            "users",
            Array.Empty<JoinClause>(),
            new BinaryExpr(new ColumnRefExpr(null, "id"), "=", new LiteralExpr("not_a_number", ColumnType.Text)),
            Array.Empty<string>(),
            Array.Empty<OrderByItem>(),
            null);
        Assert.Throws<InvalidOperationException>(() => rewriter.Rewrite(badSelect, catalog));
    }

    [Fact]
    public void OrderByAliasResolver_ResolvesAliasesOrdinalsAndDetectsAmbiguity()
    {
        OrderByAliasResolver resolver = new(preserveTableAlias: true, strictMode: true);
        SelectStmt query = new(
            new[]
            {
                new SelectItem(new ColumnRefExpr("u", "name"), "user_name"),
                new SelectItem(new AggregateExpr("SUM", new ColumnRefExpr("o", "total")), "total_spent")
            },
            "users",
            Array.Empty<JoinClause>(),
            null,
            Array.Empty<string>(),
            new[]
            {
                new OrderByItem("user_name", false),
                new OrderByItem("2", true)
            },
            null);

        OrderByResolutionResult result = resolver.Resolve(query);

        Assert.Equal("u.name", result.Statement.OrderBy[0].ColumnName);
        Assert.Equal(OrderByResolutionKind.AliasToColumn, result.Resolutions[0].Kind);
        Assert.Equal("total_spent", result.Statement.OrderBy[1].ColumnName);
        Assert.Equal(OrderByResolutionKind.OrdinalPosition, result.Resolutions[1].Kind);

        SelectStmt outOfRange = query with { OrderBy = new[] { new OrderByItem("5", false) } };
        Assert.Throws<ArgumentOutOfRangeException>(() => resolver.Resolve(outOfRange));

        SelectStmt ambiguous = new(
            new[]
            {
                new SelectItem(new ColumnRefExpr(null, "a"), "dup"),
                new SelectItem(new ColumnRefExpr(null, "b"), "dup")
            },
            "users",
            Array.Empty<JoinClause>(),
            null,
            Array.Empty<string>(),
            new[] { new OrderByItem("dup", false) },
            null);
        Assert.Throws<InvalidOperationException>(() => resolver.Resolve(ambiguous));
    }
}
