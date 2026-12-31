using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Index.FullText;

public sealed record TrigramSimilarityMatch(long DocumentId, double Similarity, string Text);

public sealed class TrigramTextSearchIndex
{
    private readonly Dictionary<string, HashSet<long>> _postings = new(StringComparer.Ordinal);
    private readonly Dictionary<long, HashSet<string>> _documentTrigrams = new();
    private readonly Dictionary<long, string> _documentTexts = new();

    public int DocumentCount => _documentTexts.Count;

    public int TrigramCount => _postings.Count;

    public void IndexDocument(long documentId, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (_documentTexts.ContainsKey(documentId))
        {
            RemoveDocument(documentId);
        }

        string normalized = NormalizeText(text);
        HashSet<string> trigrams = ExtractTrigrams(normalized);
        _documentTexts[documentId] = normalized;
        _documentTrigrams[documentId] = trigrams;

        foreach (string trigram in trigrams)
        {
            if (!_postings.TryGetValue(trigram, out HashSet<long>? docs))
            {
                docs = new HashSet<long>();
                _postings[trigram] = docs;
            }

            docs.Add(documentId);
        }
    }

    public bool RemoveDocument(long documentId)
    {
        if (!_documentTrigrams.Remove(documentId, out HashSet<string>? trigrams))
        {
            return false;
        }

        _documentTexts.Remove(documentId);
        foreach (string trigram in trigrams)
        {
            if (_postings.TryGetValue(trigram, out HashSet<long>? docs))
            {
                docs.Remove(documentId);
                if (docs.Count == 0)
                {
                    _postings.Remove(trigram);
                }
            }
        }

        return true;
    }

    public IReadOnlyList<long> ContainsSubstring(string pattern)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        string normalized = NormalizeText(pattern);
        if (normalized.Length == 0)
        {
            return _documentTexts.Keys.OrderBy(id => id).ToArray();
        }

        HashSet<long> candidates = GatherSubstringCandidates(normalized);
        if (candidates.Count == 0)
        {
            return Array.Empty<long>();
        }

        List<long> matches = new();
        foreach (long docId in candidates)
        {
            if (_documentTexts[docId].Contains(normalized, StringComparison.Ordinal))
            {
                matches.Add(docId);
            }
        }

        matches.Sort();
        return matches;
    }

    public IReadOnlyList<TrigramSimilarityMatch> SearchSimilar(
        string query,
        double minSimilarity = 0.3,
        int maxResults = 50)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (minSimilarity < 0.0 || minSimilarity > 1.0 || double.IsNaN(minSimilarity))
        {
            throw new ArgumentOutOfRangeException(nameof(minSimilarity), "Threshold must be between 0.0 and 1.0.");
        }

        if (maxResults <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxResults), "Max results must be positive.");
        }

        HashSet<string> queryTrigrams = ExtractTrigrams(query);
        if (queryTrigrams.Count == 0)
        {
            return Array.Empty<TrigramSimilarityMatch>();
        }

        Dictionary<long, int> overlapCounts = new();
        foreach (string trigram in queryTrigrams)
        {
            if (!_postings.TryGetValue(trigram, out HashSet<long>? docs))
            {
                continue;
            }

            foreach (long docId in docs)
            {
                overlapCounts.TryGetValue(docId, out int count);
                overlapCounts[docId] = count + 1;
            }
        }

        List<TrigramSimilarityMatch> ranked = new();
        foreach (KeyValuePair<long, int> entry in overlapCounts)
        {
            int docTrigramCount = _documentTrigrams[entry.Key].Count;
            int union = queryTrigrams.Count + docTrigramCount - entry.Value;
            double similarity = union == 0 ? 0.0 : (double)entry.Value / union;
            if (similarity >= minSimilarity)
            {
                ranked.Add(new TrigramSimilarityMatch(entry.Key, similarity, _documentTexts[entry.Key]));
            }
        }

        return ranked
            .OrderByDescending(m => m.Similarity)
            .ThenBy(m => m.DocumentId)
            .Take(maxResults)
            .ToArray();
    }

    public IReadOnlyList<string> GetDocumentTrigrams(long documentId)
    {
        if (!_documentTrigrams.TryGetValue(documentId, out HashSet<string>? trigrams))
        {
            return Array.Empty<string>();
        }

        return trigrams.OrderBy(t => t, StringComparer.Ordinal).ToArray();
    }

    public void Clear()
    {
        _postings.Clear();
        _documentTrigrams.Clear();
        _documentTexts.Clear();
    }

    public static double ComputeSimilarity(string left, string right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);

        HashSet<string> leftSet = ExtractTrigrams(left);
        HashSet<string> rightSet = ExtractTrigrams(right);
        if (leftSet.Count == 0 && rightSet.Count == 0)
        {
            return 1.0;
        }

        if (leftSet.Count == 0 || rightSet.Count == 0)
        {
            return 0.0;
        }

        int intersection = 0;
        foreach (string trigram in leftSet)
        {
            if (rightSet.Contains(trigram))
            {
                intersection++;
            }
        }

        int union = leftSet.Count + rightSet.Count - intersection;
        return (double)intersection / union;
    }

    public static HashSet<string> ExtractTrigrams(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        HashSet<string> trigrams = new(StringComparer.Ordinal);
        string normalized = NormalizeText(text);
        if (normalized.Length == 0)
        {
            return trigrams;
        }

        string[] words = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (string word in words)
        {
            string padded = "  " + word + " ";
            for (int i = 0; i <= padded.Length - 3; i++)
            {
                trigrams.Add(padded.Substring(i, 3));
            }
        }

        return trigrams;
    }

    private HashSet<long> GatherSubstringCandidates(string normalizedPattern)
    {
        if (normalizedPattern.Length < 3 || normalizedPattern.Contains(' '))
        {
            HashSet<string> wordTrigrams = ExtractTrigrams(normalizedPattern);
            if (wordTrigrams.Count == 0 || normalizedPattern.Length < 3)
            {
                return new HashSet<long>(_documentTexts.Keys);
            }
        }

        List<HashSet<long>> lists = new();
        for (int i = 0; i <= normalizedPattern.Length - 3; i++)
        {
            string gram = normalizedPattern.Substring(i, 3);
            if (gram.Contains(' '))
            {
                continue;
            }

            if (!_postings.TryGetValue(gram, out HashSet<long>? docs))
            {
                return new HashSet<long>();
            }

            lists.Add(docs);
        }

        if (lists.Count == 0)
        {
            return new HashSet<long>(_documentTexts.Keys);
        }

        lists.Sort((a, b) => a.Count.CompareTo(b.Count));
        HashSet<long> intersection = new(lists[0]);
        for (int i = 1; i < lists.Count; i++)
        {
            intersection.IntersectWith(lists[i]);
            if (intersection.Count == 0)
            {
                break;
            }
        }

        return intersection;
    }

    private static string NormalizeText(string input)
    {
        return input.Trim().ToLowerInvariant();
    }
}
