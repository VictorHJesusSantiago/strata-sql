using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Index.FullText;
using Xunit;

namespace Strata.Core.Tests.Index.FullText;

public sealed class FullTextTests
{
    [Fact]
    public void RadixPrefixTreeIndex_InsertSplitLookupAndDelete_WorkCorrectly()
    {
        RadixPrefixTreeIndex index = new(ignoreCase: true);
        index.Insert("romane", 1);
        index.Insert("romanus", 2);
        index.Insert("romulus", 3);
        index.Insert("rubens", 4);
        index.Insert("romane", 5);
        index.Insert("romane", 5);

        Assert.Equal(4, index.KeyCount);
        Assert.Equal(5, index.EntryCount);
        Assert.Equal(new long[] { 1, 5 }, index.Lookup("ROMANE"));

        IReadOnlyList<RadixPrefixMatch> matches = index.SearchPrefix("rom", limit: 2);
        Assert.Equal(2, matches.Count);
        Assert.Equal("romane", matches[0].Key);
        Assert.Equal("romanus", matches[1].Key);

        RadixPrefixMatch? longest = index.LongestPrefixMatch("romanus_maximus");
        Assert.NotNull(longest);
        Assert.Equal("romanus", longest.Key);
        Assert.Equal(new long[] { 2 }, longest.RowIds);

        Assert.True(index.Delete("romanus", 2));
        Assert.False(index.Delete("romanus", 99));
        Assert.Empty(index.Lookup("romanus"));
        Assert.Equal(3, index.KeyCount);
        Assert.Equal(4, index.EntryCount);
        Assert.True(index.GetNodeCount() > 0);

        index.Clear();
        Assert.Equal(0, index.KeyCount);
        Assert.Equal(0, index.EntryCount);
    }

    [Fact]
    public void RadixPrefixTreeIndex_InvalidArguments_Throw()
    {
        RadixPrefixTreeIndex index = new();
        Assert.Throws<ArgumentException>(() => index.Insert(string.Empty, 1));
        Assert.Throws<ArgumentException>(() => index.Lookup(string.Empty));
        Assert.Throws<ArgumentException>(() => index.Delete(string.Empty, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => index.SearchPrefix("a", limit: 0));
    }

    [Fact]
    public void TrigramTextSearchIndex_SubstringAndSimilarity_WorkCorrectly()
    {
        TrigramTextSearchIndex index = new();
        index.IndexDocument(1, "postgresql trigram search");
        index.IndexDocument(2, "strata sql fulltext index");
        index.IndexDocument(3, "postgres fuzzy matching");

        Assert.Equal(3, index.DocumentCount);
        Assert.True(index.TrigramCount > 0);
        Assert.Equal(new long[] { 1, 3 }, index.ContainsSubstring("postgre"));
        Assert.Equal(new long[] { 2 }, index.ContainsSubstring("full"));
        Assert.Empty(index.ContainsSubstring("nonexistent"));

        IReadOnlyList<TrigramSimilarityMatch> similar = index.SearchSimilar("postgrs", minSimilarity: 0.2, maxResults: 5);
        Assert.NotEmpty(similar);
        Assert.Contains(similar, m => m.DocumentId == 3);
        Assert.Equal(1.0, TrigramTextSearchIndex.ComputeSimilarity("strata", "strata"));
        Assert.Equal(0.0, TrigramTextSearchIndex.ComputeSimilarity("alpha", "zzzzz"));

        index.IndexDocument(2, "updated strata document");
        Assert.Empty(index.ContainsSubstring("fulltext"));
        Assert.Equal(new long[] { 2 }, index.ContainsSubstring("updated"));
        Assert.True(index.RemoveDocument(1));
        Assert.False(index.RemoveDocument(99));
        Assert.Equal(2, index.DocumentCount);
        Assert.NotEmpty(index.GetDocumentTrigrams(2));
        Assert.Empty(index.GetDocumentTrigrams(999));
    }

    [Fact]
    public void TrigramTextSearchIndex_InvalidArguments_Throw()
    {
        TrigramTextSearchIndex index = new();
        Assert.Throws<ArgumentOutOfRangeException>(() => index.SearchSimilar("abc", minSimilarity: -0.1));
        Assert.Throws<ArgumentOutOfRangeException>(() => index.SearchSimilar("abc", minSimilarity: 1.5));
        Assert.Throws<ArgumentOutOfRangeException>(() => index.SearchSimilar("abc", maxResults: 0));
    }

    [Fact]
    public void InvertedWordIndex_BooleanAndPhraseSearch_WorkCorrectly()
    {
        InvertedWordIndex index = new(stopWords: new[] { "the", "and", "of" }, minTokenLength: 2);
        index.AddDocument(10, "The quick brown fox jumps over the lazy dog");
        index.AddDocument(20, "A brown dog and a quick rabbit");
        index.AddDocument(30, "Database indexing uses inverted word lists");

        Assert.Equal(3, index.DocumentCount);
        Assert.True(index.VocabularySize > 5);
        Assert.True(index.AverageDocumentLength > 0);
        Assert.Equal(new long[] { 10, 20 }, index.SearchAllTerms(new[] { "brown", "dog" }));
        Assert.Equal(new long[] { 10, 30 }, index.SearchAnyTerm(new[] { "fox", "database" }));
        Assert.Equal(new long[] { 10 }, index.SearchPhrase("brown fox"));
        Assert.Equal(new long[] { 20 }, index.SearchPhrase("brown dog"));
        Assert.Empty(index.SearchPhrase("fox dog"));

        IReadOnlyList<PostingEntry> postings = index.GetPostings("quick");
        Assert.Equal(2, postings.Count);
        Assert.Equal(10, postings[0].DocumentId);
        Assert.Equal(1, postings[0].TermFrequency);

        Assert.True(index.RemoveDocument(10));
        Assert.Equal(2, index.DocumentCount);
        Assert.Equal(1, index.GetDocumentFrequency("quick"));
        Assert.Throws<ArgumentOutOfRangeException>(() => new InvertedWordIndex(minTokenLength: 0));
    }

    [Fact]
    public void FullTextBm25Scorer_RankingExplanationAndValidation_WorkCorrectly()
    {
        InvertedWordIndex index = new();
        index.AddDocument(1, "strata sql engine engine optimization");
        index.AddDocument(2, "strata query planner");
        index.AddDocument(3, "unrelated log entry about backups");

        FullTextBm25Scorer scorer = new(k1: 1.5, b: 0.75);
        IReadOnlyList<Bm25ScoreResult> ranked = scorer.RankDocuments(index, "strata engine", topK: 2);
        Assert.Equal(2, ranked.Count);
        Assert.Equal(1, ranked[0].DocumentId);
        Assert.Equal(2, ranked[0].MatchedTerms);
        Assert.True(ranked[0].Score > ranked[1].Score);

        IReadOnlyDictionary<string, double> explanation = scorer.ExplainScore(index, 1, "strata engine");
        double explainedSum = explanation.Values.Sum();
        double directScore = scorer.ScoreDocument(index, 1, new[] { "strata", "engine" });
        Assert.Equal(directScore, explainedSum, precision: 10);

        IReadOnlyList<Bm25ScoreResult> phraseRanked = scorer.RankPhraseMatches(index, "strata sql", phraseBoost: 2.0);
        Assert.Single(phraseRanked);
        Assert.Equal(1, phraseRanked[0].DocumentId);
        Assert.Equal(directScore == 0 ? 0 : phraseRanked[0].Score, phraseRanked[0].Score);

        Assert.Throws<ArgumentOutOfRangeException>(() => new FullTextBm25Scorer(k1: -0.5));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FullTextBm25Scorer(b: 1.2));
        Assert.Throws<ArgumentOutOfRangeException>(() => scorer.RankDocuments(index, "strata", topK: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => scorer.RankPhraseMatches(index, "strata", phraseBoost: 0.0));
    }

    [Fact]
    public void PartialIndexPredicateGuard_EvaluationImplicationAndUpdates_WorkCorrectly()
    {
        PartialIndexPredicateGuard guard = new(new[]
        {
            new PredicateClause("status", PredicateOperator.Equals, "active"),
            new PredicateClause("amount", PredicateOperator.GreaterOrEqual, 100),
            new PredicateClause("deleted_at", PredicateOperator.IsNull)
        });

        Dictionary<string, object?> matching = new()
        {
            ["status"] = "active",
            ["amount"] = 250,
            ["deleted_at"] = null
        };
        Dictionary<string, object?> nonMatching = new()
        {
            ["status"] = "active",
            ["amount"] = 50,
            ["deleted_at"] = null
        };

        Assert.True(guard.MatchesRow(matching));
        PredicateEvaluationResult detailed = guard.EvaluateRowDetailed(nonMatching);
        Assert.False(detailed.IsMatch);
        Assert.NotNull(detailed.Reason);

        Assert.Equal(PartialIndexUpdateAction.Insert, guard.RequiresIndexUpdate(nonMatching, matching));
        Assert.Equal(PartialIndexUpdateAction.Delete, guard.RequiresIndexUpdate(matching, nonMatching));
        Assert.Equal(PartialIndexUpdateAction.Update, guard.RequiresIndexUpdate(matching, matching));
        Assert.Equal(PartialIndexUpdateAction.None, guard.RequiresIndexUpdate(nonMatching, nonMatching));

        Assert.True(guard.CanSatisfyQuery(new[]
        {
            new PredicateClause("status", PredicateOperator.Equals, "active"),
            new PredicateClause("amount", PredicateOperator.GreaterThan, 200),
            new PredicateClause("deleted_at", PredicateOperator.IsNull)
        }));
        Assert.False(guard.CanSatisfyQuery(new[]
        {
            new PredicateClause("status", PredicateOperator.Equals, "active"),
            new PredicateClause("amount", PredicateOperator.GreaterOrEqual, 50),
            new PredicateClause("deleted_at", PredicateOperator.IsNull)
        }));

        Assert.Equal("status = 'active' AND amount >= 100 AND deleted_at IS NULL", guard.ToSqlPredicate());
        Assert.Throws<ArgumentException>(() => new PartialIndexPredicateGuard(Array.Empty<PredicateClause>()));
        Assert.Throws<ArgumentException>(() => new PartialIndexPredicateGuard(new[]
        {
            new PredicateClause("deleted_at", PredicateOperator.IsNull, "invalid")
        }));
    }
}
