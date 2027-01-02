using System;
using System.Collections.Generic;
using Strata.Core.Sql.Grammar;
using Xunit;

namespace Strata.Core.Tests.Sql.Grammar;

public sealed class ParserExpressionsTests
{
    [Fact]
    public void BetweenParser_ParsesPositiveAndNegatedWithNestedExpressions()
    {
        BetweenPredicate positive = BetweenInLikeParser.ParseBetween("price BETWEEN COALESCE(min_p, 10) AND (max_p + 5)");
        Assert.Equal("price", positive.Subject);
        Assert.Equal("COALESCE(min_p, 10)", positive.Low);
        Assert.Equal("(max_p + 5)", positive.High);
        Assert.False(positive.Negated);

        BetweenPredicate negated = BetweenInLikeParser.ParseBetween("age NOT BETWEEN 18 AND 65");
        Assert.Equal("age", negated.Subject);
        Assert.True(negated.Negated);
        Assert.False(BetweenInLikeParser.TryParseBetween("age BETWEEN 18", out _));
        Assert.Throws<FormatException>(() => BetweenInLikeParser.ParseBetween("BETWEEN 1 AND 2"));
    }

    [Fact]
    public void InParser_HandlesLiteralsSubqueriesAndErrors()
    {
        InPredicate list = BetweenInLikeParser.ParseIn("code NOT IN ('A,B', 'C''D', fn(1, 2))");
        Assert.Equal("code", list.Subject);
        Assert.True(list.Negated);
        Assert.False(list.IsSubquery);
        Assert.Equal(3, list.Items.Count);
        Assert.Equal("'A,B'", list.Items[0]);

        InPredicate sub = BetweenInLikeParser.ParseIn("id IN (SELECT user_id FROM active_users)");
        Assert.True(sub.IsSubquery);
        Assert.Single(sub.Items);

        Assert.False(BetweenInLikeParser.TryParseIn("id IN ()", out _));
        Assert.False(BetweenInLikeParser.TryParseIn("id IN (1, )", out _));
    }

    [Fact]
    public void LikeParserAndMatcher_SupportWildcardsCaseInsensitiveAndEscape()
    {
        LikePredicate like = BetweenInLikeParser.ParseLike("name NOT ILIKE '%10\\%%' ESCAPE '\\'");
        Assert.Equal("name", like.Subject);
        Assert.True(like.Negated);
        Assert.True(like.CaseInsensitive);
        Assert.Equal('\\', like.EscapeChar);
        Assert.Equal("%10\\%%", like.Pattern);

        Assert.True(BetweenInLikeParser.MatchesLikePattern("discount 10% off", like.Pattern, '\\', caseInsensitive: true));
        Assert.False(BetweenInLikeParser.MatchesLikePattern("discount 100 off", like.Pattern, '\\', caseInsensitive: true));
        Assert.True(BetweenInLikeParser.MatchesLikePattern("abc", "a_c"));
        Assert.False(BetweenInLikeParser.MatchesLikePattern("ac", "a_c"));
        Assert.Throws<FormatException>(() => BetweenInLikeParser.MatchesLikePattern("x", "abc\\", '\\'));
        Assert.False(BetweenInLikeParser.TryParseLike("name LIKE 'a%' ESCAPE 'xx'", out _));
    }

    [Fact]
    public void CaseWhenBuilderAndParser_HandleNestedAndValidation()
    {
        CaseExpressionNode built = new CaseWhenAstBuilder()
            .WithInput("status")
            .When("'A'", "'Active'")
            .When("'I'", "'Inactive'")
            .Else("'Unknown'")
            .Build();
        Assert.True(built.IsSimple);
        Assert.Equal("CASE status WHEN 'A' THEN 'Active' WHEN 'I' THEN 'Inactive' ELSE 'Unknown' END", built.ToSql());
        Assert.Equal("'Active'", CaseWhenAstBuilder.EvaluateSimple(built, "'A'"));
        Assert.Equal("'Unknown'", CaseWhenAstBuilder.EvaluateSimple(built, "'X'"));

        const string nestedSql = "CASE WHEN a > 1 THEN CASE WHEN b > 2 THEN 'high' ELSE 'mid' END ELSE 'low' END";
        CaseExpressionNode parsed = CaseWhenAstBuilder.Parse(nestedSql);
        Assert.False(parsed.IsSimple);
        Assert.Single(parsed.Branches);
        Assert.Equal("'low'", parsed.ElseExpression);

        CaseExpressionNode invalid = new CaseWhenAstBuilder()
            .When("TRUE", "1")
            .When("x = 2", "2")
            .Build();
        IReadOnlyList<string> issues = CaseWhenAstBuilder.Validate(invalid);
        Assert.NotEmpty(issues);
        Assert.False(CaseWhenAstBuilder.TryParse("CASE WHEN a THEN 1", out _));
    }

    [Fact]
    public void CastTypeExprParser_ParsesCanonicalTypesShorthandAndWidening()
    {
        SqlTypeSpec dec = CastTypeExprParser.ParseType("decimal(18, 4)[]");
        Assert.Equal("NUMERIC", dec.CanonicalName);
        Assert.Equal(SqlTypeCategory.Decimal, dec.Category);
        Assert.Equal(18, dec.Precision);
        Assert.Equal(4, dec.Scale);
        Assert.True(dec.IsArray);
        Assert.Equal("NUMERIC(18, 4)[]", dec.FormatCanonical());

        CastExpressionNode std = CastTypeExprParser.ParseCast("CAST('42' AS int8)");
        Assert.False(std.UsedShorthand);
        Assert.Equal("CAST('42' AS BIGINT)", std.ToSql());

        CastExpressionNode shortCast = CastTypeExprParser.ParseCast("created_at::timestamptz");
        Assert.True(shortCast.UsedShorthand);
        Assert.True(shortCast.TargetType.WithTimeZone);
        Assert.Equal("created_at::TIMESTAMP WITH TIME ZONE", shortCast.ToSql());

        SqlTypeSpec i32 = CastTypeExprParser.ParseType("INT");
        SqlTypeSpec i64 = CastTypeExprParser.ParseType("BIGINT");
        Assert.True(CastTypeExprParser.IsImplicitlyWidening(i32, i64));
        Assert.False(CastTypeExprParser.IsImplicitlyWidening(i64, i32));
        Assert.False(CastTypeExprParser.TryParseType("NUMERIC(2, 5)", out _));
        Assert.False(CastTypeExprParser.TryParseCast("SELECT 1", out _));
    }

    [Fact]
    public void WindowOverSpecParser_ParsesFullSpecAndValidatesFrameBounds()
    {
        const string over = "OVER (w1 PARTITION BY dept_id, region ORDER BY salary DESC NULLS LAST ROWS BETWEEN 1 PRECEDING AND CURRENT ROW EXCLUDE TIES)";
        WindowOverSpec spec = WindowOverSpecParser.ParseOver(over);
        Assert.Equal("w1", spec.BaseWindowName);
        Assert.Equal(2, spec.PartitionBy.Count);
        Assert.Single(spec.OrderBy);
        Assert.True(spec.OrderBy[0].Descending);
        Assert.Equal(false, spec.OrderBy[0].NullsFirst);
        Assert.NotNull(spec.Frame);
        Assert.Equal(WindowFrameExclusion.Ties, spec.Frame!.Exclusion);
        Assert.Equal(over, spec.ToSql());

        Assert.False(WindowOverSpecParser.TryParseOver("OVER (ROWS BETWEEN UNBOUNDED FOLLOWING AND CURRENT ROW)", out _));
        Assert.False(WindowOverSpecParser.TryParseOver("OVER (ORDER BY a, b RANGE BETWEEN 1 PRECEDING AND 1 FOLLOWING)", out _));
        Assert.True(WindowOverSpecParser.TryParseOver("OVER ()", out WindowOverSpec? empty));
        Assert.Equal("OVER ()", empty!.ToSql());
    }

    [Fact]
    public void CteWithClauseParser_ParsesRecursiveMaterializedAndOrdersDependencies()
    {
        const string sql = """
            WITH RECURSIVE tree (id, parent_id) AS NOT MATERIALIZED (
                SELECT id, parent_id FROM nodes WHERE parent_id IS NULL
                UNION ALL
                SELECT n.id, n.parent_id FROM nodes n JOIN tree t ON n.parent_id = t.id
            ), summary AS MATERIALIZED (
                SELECT COUNT(*) FROM tree
            )
            SELECT * FROM summary
            """;

        WithClauseResult result = CteWithClauseParser.Parse(sql);
        Assert.True(result.IsRecursive);
        Assert.Equal(2, result.Ctes.Count);
        Assert.Equal(CteMaterialization.NotMaterialized, result.Ctes[0].Materialization);
        Assert.Equal(CteMaterialization.Materialized, result.Ctes[1].Materialization);

        IReadOnlyList<string> order = CteWithClauseParser.GetTopologicalOrder(result);
        Assert.Equal(new[] { "tree", "summary" }, order);

        WithClauseResult selfNonRec = CteWithClauseParser.Parse("WITH a AS (SELECT * FROM a) SELECT * FROM a");
        Assert.Throws<FormatException>(() => CteWithClauseParser.GetTopologicalOrder(selfNonRec));
        Assert.False(CteWithClauseParser.TryParse("WITH a AS (SELECT 1), a AS (SELECT 2) SELECT * FROM a", out _));
    }
}
