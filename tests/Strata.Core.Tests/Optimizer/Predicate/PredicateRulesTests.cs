using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Optimizer.Predicate;
using Xunit;

namespace Strata.Core.Tests.Optimizer.Predicate;

public sealed class PredicateRulesTests
{
    [Fact]
    public void OrToUnion_RewritesDisjointEqualitiesAsUnionAll()
    {
        var rewriter = new OrToUnionIndexRewrite();
        var branches = new[]
        {
            new OrBranchPredicate("status", "=", "OPEN", 0.01),
            new OrBranchPredicate("status", "=", "PENDING", 0.02)
        };
        var indexes = new[]
        {
            new AvailableIndexSpec("idx_status", new[] { "status" }, IsUnique: false)
        };

        var result = rewriter.Evaluate("orders", branches, indexes, fullScanCost: 1500.0, unionDedupCostPerRow: 0.05, estimatedTableRows: 10000);

        Assert.True(result.ShouldRewrite);
        Assert.True(result.UseUnionAll);
        Assert.Equal(2, result.Branches.Count);
        Assert.True(result.CostSavings > 0);
        Assert.Contains("UNION ALL", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void OrToUnion_UsesUnionWithDedupWhenColumnsDiffer()
    {
        var rewriter = new OrToUnionIndexRewrite();
        var branches = new[]
        {
            new OrBranchPredicate("customer_id", "=", "10", 0.005),
            new OrBranchPredicate("region", "=", "US", 0.01)
        };
        var indexes = new[]
        {
            new AvailableIndexSpec("idx_cust", new[] { "customer_id" }, IsUnique: false),
            new AvailableIndexSpec("idx_region", new[] { "region" }, IsUnique: false)
        };

        var result = rewriter.Evaluate("orders", branches, indexes, fullScanCost: 2000.0, unionDedupCostPerRow: 0.02, estimatedTableRows: 5000);

        Assert.True(result.ShouldRewrite);
        Assert.False(result.UseUnionAll);
        Assert.Equal(2, result.Branches.Count);
        Assert.Contains("UNION", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void OrToUnion_RejectsMissingIndexAndNonSargableBranch()
    {
        var rewriter = new OrToUnionIndexRewrite();
        var indexes = new[] { new AvailableIndexSpec("idx_a", new[] { "a" }) };

        var missing = rewriter.Evaluate(
            "t",
            new[] { new OrBranchPredicate("b", "=", "1", 0.01) },
            indexes,
            fullScanCost: 500.0,
            unionDedupCostPerRow: 0.01,
            estimatedTableRows: 1000);
        Assert.False(missing.ShouldRewrite);
        Assert.Contains("No index", missing.Reason, StringComparison.Ordinal);

        var nonSargable = rewriter.Evaluate(
            "t",
            new[] { new OrBranchPredicate("a", "LIKE", "%abc", 0.1) },
            indexes,
            fullScanCost: 500.0,
            unionDedupCostPerRow: 0.01,
            estimatedTableRows: 1000);
        Assert.False(nonSargable.ShouldRewrite);
        Assert.Contains("not index-sargable", nonSargable.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void OrToUnion_ValidatesInvalidArguments()
    {
        var rewriter = new OrToUnionIndexRewrite();
        Assert.Throws<ArgumentException>(() =>
            rewriter.Evaluate("t", Array.Empty<OrBranchPredicate>(), Array.Empty<AvailableIndexSpec>(), 10, 0.1, 100));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            rewriter.Evaluate("t", new[] { new OrBranchPredicate("a", "=", "1", 1.5) }, Array.Empty<AvailableIndexSpec>(), 10, 0.1, 100));
    }

    [Fact]
    public void BetweenToRange_HandlesStandardSymmetricEqualityNegatedAndInverted()
    {
        var converter = new BetweenToRangeConverter();

        var standard = converter.Convert("age", 18, 65);
        Assert.Equal(BetweenConversionStatus.Converted, standard.Status);
        Assert.Equal("age >= 18 AND age <= 65", converter.FormatSql(standard));

        var inverted = converter.Convert("age", 65, 18, isNegated: false, isSymmetric: false);
        Assert.Equal(BetweenConversionStatus.AlwaysFalse, inverted.Status);
        Assert.Equal("FALSE", converter.FormatSql(inverted));

        var symmetric = converter.Convert("age", 65, 18, isNegated: false, isSymmetric: true);
        Assert.Equal(BetweenConversionStatus.Converted, symmetric.Status);
        Assert.Equal("age >= 18 AND age <= 65", converter.FormatSql(symmetric));

        var eq = converter.Convert("age", 21, 21);
        Assert.Equal(BetweenConversionStatus.SimplifiedToEquality, eq.Status);
        Assert.Equal("age = 21", converter.FormatSql(eq));

        var negated = converter.Convert("age", 18, 65, isNegated: true);
        Assert.Equal(BetweenConversionStatus.SplitDisjunction, negated.Status);
        Assert.Equal("age < 18 OR age > 65", converter.FormatSql(negated));
    }

    [Fact]
    public void BetweenToRange_IntersectsNumericIntervalsAndDetectsEmpty()
    {
        var converter = new BetweenToRangeConverter();
        var tightened = converter.IntersectNumeric(new[]
        {
            new NumericRangeInterval("price", 10, true, 50, true),
            new NumericRangeInterval("price", 20, false, 40, true)
        });
        Assert.False(tightened.IsEmpty);
        Assert.Equal(20, tightened.Lower);
        Assert.False(tightened.LowerInclusive);
        Assert.Equal(40, tightened.Upper);
        Assert.True(tightened.UpperInclusive);

        var empty = converter.IntersectNumeric(new[]
        {
            new NumericRangeInterval("price", 10, true, 20, false),
            new NumericRangeInterval("price", 20, true, 30, true)
        });
        Assert.True(empty.IsEmpty);

        Assert.Throws<ArgumentException>(() => converter.IntersectNumeric(new[]
        {
            new NumericRangeInterval("a", 1, true, 2, true),
            new NumericRangeInterval("b", 1, true, 2, true)
        }));
    }

    [Fact]
    public void LikePrefixMatcher_ClassifiesExactPrefixFullMatchAndNonSargable()
    {
        var matcher = new LikePrefixIndexMatcher();

        var exact = matcher.Analyze("strata");
        Assert.Equal(LikeMatchKind.ExactEquality, exact.MatchKind);
        Assert.Equal("name = 'strata'", matcher.FormatIndexPredicate("name", exact));

        var prefix = matcher.Analyze("abc%");
        Assert.Equal(LikeMatchKind.PrefixRange, prefix.MatchKind);
        Assert.Equal("abc", prefix.LiteralPrefix);
        Assert.Equal("abd", prefix.ExclusiveUpperBound);
        Assert.False(prefix.HasResidualFilter);
        Assert.Equal("name >= 'abc' AND name < 'abd'", matcher.FormatIndexPredicate("name", prefix));

        var escaped = matcher.Analyze(@"a\_b\%c%", escapeChar: '\\');
        Assert.Equal(LikeMatchKind.PrefixRange, escaped.MatchKind);
        Assert.Equal("a_b%c", escaped.LiteralPrefix);
        Assert.Equal("a_b%d", escaped.ExclusiveUpperBound);

        var any = matcher.Analyze("%%%");
        Assert.Equal(LikeMatchKind.FullMatchAny, any.MatchKind);
        Assert.Equal(1.0, any.EstimatedSelectivity);

        var leading = matcher.Analyze("%abc");
        Assert.Equal(LikeMatchKind.NonSargable, leading.MatchKind);
        Assert.True(leading.HasResidualFilter);

        var ilike = matcher.Analyze("abc%", caseInsensitive: true);
        Assert.Equal(LikeMatchKind.NonSargable, ilike.MatchKind);
    }

    [Fact]
    public void LikePrefixMatcher_HandlesMaxCharOverflowAndInvalidEscape()
    {
        var maxPrefix = new string(char.MaxValue, 2);
        Assert.Null(LikePrefixIndexMatcher.ComputeExclusiveUpperBound(maxPrefix));

        var matcher = new LikePrefixIndexMatcher();
        Assert.Throws<FormatException>(() => matcher.Analyze(@"abc\", escapeChar: '\\'));
        Assert.Throws<ArgumentException>(() => matcher.Analyze("abc%", escapeChar: '%'));
    }

    [Fact]
    public void CommonSubexpressionDetector_CanonicalizesCommutativeOpsAndRanksSavings()
    {
        var detector = new CommonSubexpressionDetector();
        var expr1 = ExprNode.Binary(
            "+",
            ExprNode.Binary("*", ExprNode.Column("a"), ExprNode.Column("b")),
            ExprNode.Literal("1"));
        var expr2 = ExprNode.Binary(
            "+",
            ExprNode.Literal("2"),
            ExprNode.Binary("*", ExprNode.Column("b"), ExprNode.Column("a")));

        var result = detector.Analyze(new[] { expr1, expr2 }, minOccurrences: 2, minNodeCost: 2);

        Assert.Equal(2, result.TotalExpressionsAnalyzed);
        Assert.NotEmpty(result.Candidates);
        var top = result.Candidates[0];
        Assert.Equal(2, top.OccurrenceCount);
        Assert.Equal(3, top.NodeCost);
        Assert.Equal(3, top.EstimatedSavings);
        Assert.Equal("(a * b)", detector.FormatExpression(top.Representative));
    }

    [Fact]
    public void CommonSubexpressionDetector_ValidatesBounds()
    {
        var detector = new CommonSubexpressionDetector();
        Assert.Throws<ArgumentOutOfRangeException>(() => detector.Analyze(Array.Empty<ExprNode>(), minOccurrences: 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => detector.Analyze(Array.Empty<ExprNode>(), minOccurrences: 2, minNodeCost: 0));
    }

    [Fact]
    public void InListDeduplicator_HandlesEmptyNullsSingleNumericSortAndThreshold()
    {
        var dedup = new InListDeduplicator();

        var emptyIn = dedup.Optimize("id", Array.Empty<string?>(), isNegated: false);
        Assert.Equal(InListConversionKind.EmptyAlwaysFalse, emptyIn.Kind);
        Assert.Equal("FALSE", dedup.FormatSql(emptyIn));

        var emptyNotIn = dedup.Optimize("id", Array.Empty<string?>(), isNegated: true);
        Assert.Equal(InListConversionKind.EmptyAlwaysTrue, emptyNotIn.Kind);
        Assert.Equal("TRUE", dedup.FormatSql(emptyNotIn));

        var notInNull = dedup.Optimize("id", new string?[] { "1", null, "2" }, isNegated: true);
        Assert.Equal(InListConversionKind.NotInContainsNullUnknown, notInNull.Kind);
        Assert.Equal("UNKNOWN", dedup.FormatSql(notInNull));

        var single = dedup.Optimize("id", new string?[] { "42", "42" });
        Assert.Equal(InListConversionKind.SingleEquality, single.Kind);
        Assert.Equal(1, single.RemovedDuplicateCount);
        Assert.Equal("id = 42", dedup.FormatSql(single));

        var numeric = dedup.Optimize("id", new string?[] { "10", "2.0", "2", "1" }, numericSort: true);
        Assert.Equal(new[] { "1", "2", "10" }, numeric.DistinctValues);
        Assert.Equal(1, numeric.RemovedDuplicateCount);

        var large = Enumerable.Range(1, 70).Select(i => (string?)i.ToString()).ToArray();
        var hash = dedup.Optimize("id", large, hashProbeThreshold: 64);
        Assert.Equal(InListConversionKind.HashProbeThreshold, hash.Kind);
        Assert.Throws<ArgumentOutOfRangeException>(() => dedup.Optimize("id", large, hashProbeThreshold: 1));
    }
}
