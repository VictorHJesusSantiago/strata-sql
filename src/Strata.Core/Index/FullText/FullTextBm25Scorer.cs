using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Index.FullText;

public sealed record Bm25ScoreResult(long DocumentId, double Score, int MatchedTerms);

public sealed class FullTextBm25Scorer
{
    public const double DefaultK1 = 1.2;
    public const double DefaultB = 0.75;

    private readonly double _k1;
    private readonly double _b;

    public FullTextBm25Scorer(double k1 = DefaultK1, double b = DefaultB)
    {
        if (k1 < 0.0 || double.IsNaN(k1) || double.IsInfinity(k1))
        {
            throw new ArgumentOutOfRangeException(nameof(k1), "k1 must be a finite non-negative number.");
        }

        if (b < 0.0 || b > 1.0 || double.IsNaN(b))
        {
            throw new ArgumentOutOfRangeException(nameof(b), "b must be between 0.0 and 1.0.");
        }

        _k1 = k1;
        _b = b;
    }

    public double K1 => _k1;

    public double B => _b;

    public static double ComputeIdf(int totalDocuments, int documentFrequency)
    {
        if (totalDocuments <= 0 || documentFrequency <= 0)
        {
            return 0.0;
        }

        double numerator = totalDocuments - documentFrequency + 0.5;
        double denominator = documentFrequency + 0.5;
        return Math.Log(1.0 + (numerator / denominator));
    }

    public double ComputeTermScore(
        int termFrequency,
        int documentLength,
        double averageDocumentLength,
        int totalDocuments,
        int documentFrequency)
    {
        if (termFrequency <= 0 || totalDocuments <= 0 || documentFrequency <= 0)
        {
            return 0.0;
        }

        double idf = ComputeIdf(totalDocuments, documentFrequency);
        double normalizedLength = averageDocumentLength <= 0.0
            ? 1.0
            : documentLength / averageDocumentLength;
        double lengthFactor = 1.0 - _b + (_b * normalizedLength);
        double denominator = termFrequency + (_k1 * lengthFactor);
        if (denominator <= 0.0)
        {
            return 0.0;
        }

        double tfWeight = (termFrequency * (_k1 + 1.0)) / denominator;
        return idf * tfWeight;
    }

    public double ScoreDocument(
        InvertedWordIndex index,
        long documentId,
        IEnumerable<string> queryTerms)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(queryTerms);

        int totalDocs = index.DocumentCount;
        int docLength = index.GetDocumentLength(documentId);
        if (totalDocs == 0 || docLength == 0)
        {
            return 0.0;
        }

        double avgLength = index.AverageDocumentLength;
        double totalScore = 0.0;

        HashSet<string> uniqueTerms = new(StringComparer.Ordinal);
        foreach (string raw in queryTerms)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            string normalized = raw.Trim().ToLowerInvariant();
            if (!uniqueTerms.Add(normalized))
            {
                continue;
            }

            int tf = index.GetTermFrequency(documentId, normalized);
            if (tf == 0)
            {
                continue;
            }

            int df = index.GetDocumentFrequency(normalized);
            totalScore += ComputeTermScore(tf, docLength, avgLength, totalDocs, df);
        }

        return totalScore;
    }

    public IReadOnlyList<Bm25ScoreResult> RankDocuments(
        InvertedWordIndex index,
        string queryText,
        int topK = 10,
        double minScore = 0.0)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(queryText);
        if (topK <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(topK), "topK must be positive.");
        }

        if (minScore < 0.0 || double.IsNaN(minScore))
        {
            throw new ArgumentOutOfRangeException(nameof(minScore), "minScore must be non-negative.");
        }

        List<string> uniqueTerms = index.Tokenize(queryText)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (uniqueTerms.Count == 0 || index.DocumentCount == 0)
        {
            return Array.Empty<Bm25ScoreResult>();
        }

        IReadOnlyList<long> candidates = index.SearchAnyTerm(uniqueTerms);
        List<Bm25ScoreResult> results = new(candidates.Count);

        foreach (long docId in candidates)
        {
            int matched = 0;
            double score = 0.0;
            int docLength = index.GetDocumentLength(docId);

            foreach (string term in uniqueTerms)
            {
                int tf = index.GetTermFrequency(docId, term);
                if (tf <= 0)
                {
                    continue;
                }

                matched++;
                int df = index.GetDocumentFrequency(term);
                score += ComputeTermScore(tf, docLength, index.AverageDocumentLength, index.DocumentCount, df);
            }

            if (score >= minScore && matched > 0)
            {
                results.Add(new Bm25ScoreResult(docId, score, matched));
            }
        }

        return results
            .OrderByDescending(r => r.Score)
            .ThenBy(r => r.DocumentId)
            .Take(topK)
            .ToArray();
    }

    public IReadOnlyList<Bm25ScoreResult> RankPhraseMatches(
        InvertedWordIndex index,
        string phrase,
        int topK = 10,
        double phraseBoost = 1.5)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(phrase);
        if (topK <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(topK), "topK must be positive.");
        }

        if (phraseBoost <= 0.0 || double.IsNaN(phraseBoost) || double.IsInfinity(phraseBoost))
        {
            throw new ArgumentOutOfRangeException(nameof(phraseBoost), "Phrase boost must be finite and positive.");
        }

        IReadOnlyList<long> phraseDocs = index.SearchPhrase(phrase);
        if (phraseDocs.Count == 0)
        {
            return Array.Empty<Bm25ScoreResult>();
        }

        List<string> uniqueTerms = index.Tokenize(phrase)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        List<Bm25ScoreResult> results = new(phraseDocs.Count);

        foreach (long docId in phraseDocs)
        {
            double baseScore = ScoreDocument(index, docId, uniqueTerms);
            results.Add(new Bm25ScoreResult(docId, baseScore * phraseBoost, uniqueTerms.Count));
        }

        return results
            .OrderByDescending(r => r.Score)
            .ThenBy(r => r.DocumentId)
            .Take(topK)
            .ToArray();
    }

    public IReadOnlyDictionary<string, double> ExplainScore(
        InvertedWordIndex index,
        long documentId,
        string queryText)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(queryText);

        Dictionary<string, double> breakdown = new(StringComparer.Ordinal);
        int docLength = index.GetDocumentLength(documentId);
        if (index.DocumentCount == 0 || docLength == 0)
        {
            return breakdown;
        }

        foreach (string term in index.Tokenize(queryText).Distinct(StringComparer.Ordinal))
        {
            int tf = index.GetTermFrequency(documentId, term);
            int df = index.GetDocumentFrequency(term);
            double termScore = ComputeTermScore(
                tf,
                docLength,
                index.AverageDocumentLength,
                index.DocumentCount,
                df);
            breakdown[term] = termScore;
        }

        return breakdown;
    }
}
