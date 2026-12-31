using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Strata.Core.Index.FullText;

public sealed record PostingEntry(long DocumentId, int TermFrequency, IReadOnlyList<int> Positions);

public sealed record DocumentStats(long DocumentId, int TokenLength, int UniqueTerms);

public sealed class InvertedWordIndex
{
    private readonly Dictionary<string, Dictionary<long, List<int>>> _postings = new(StringComparer.Ordinal);
    private readonly Dictionary<long, DocumentStats> _documentStats = new();
    private readonly Dictionary<long, HashSet<string>> _documentTerms = new();
    private readonly HashSet<string> _stopWords;
    private readonly int _minTokenLength;
    private long _totalTokenLength;

    public InvertedWordIndex(IEnumerable<string>? stopWords = null, int minTokenLength = 2)
    {
        if (minTokenLength < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(minTokenLength), "Minimum token length must be at least 1.");
        }

        _minTokenLength = minTokenLength;
        _stopWords = new HashSet<string>(StringComparer.Ordinal);
        if (stopWords is not null)
        {
            foreach (string word in stopWords)
            {
                if (!string.IsNullOrWhiteSpace(word))
                {
                    _stopWords.Add(word.Trim().ToLowerInvariant());
                }
            }
        }
    }

    public int DocumentCount => _documentStats.Count;

    public int VocabularySize => _postings.Count;

    public int MinTokenLength => _minTokenLength;

    public double AverageDocumentLength =>
        _documentStats.Count == 0 ? 0.0 : (double)_totalTokenLength / _documentStats.Count;

    public IReadOnlyList<string> Tokenize(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        List<string> tokens = new();
        StringBuilder builder = new();

        foreach (char ch in text)
        {
            if (char.IsLetterOrDigit(ch))
            {
                builder.Append(char.ToLowerInvariant(ch));
            }
            else if (builder.Length > 0)
            {
                FlushToken(builder, tokens);
            }
        }

        if (builder.Length > 0)
        {
            FlushToken(builder, tokens);
        }

        return tokens;
    }

    public void AddDocument(long documentId, string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (_documentStats.ContainsKey(documentId))
        {
            RemoveDocument(documentId);
        }

        IReadOnlyList<string> tokens = Tokenize(content);
        HashSet<string> uniqueTerms = new(StringComparer.Ordinal);

        for (int position = 0; position < tokens.Count; position++)
        {
            string term = tokens[position];
            uniqueTerms.Add(term);

            if (!_postings.TryGetValue(term, out Dictionary<long, List<int>>? termDocs))
            {
                termDocs = new Dictionary<long, List<int>>();
                _postings[term] = termDocs;
            }

            if (!termDocs.TryGetValue(documentId, out List<int>? positions))
            {
                positions = new List<int>();
                termDocs[documentId] = positions;
            }

            positions.Add(position);
        }

        _documentStats[documentId] = new DocumentStats(documentId, tokens.Count, uniqueTerms.Count);
        _documentTerms[documentId] = uniqueTerms;
        _totalTokenLength += tokens.Count;
    }

    public bool RemoveDocument(long documentId)
    {
        if (!_documentStats.Remove(documentId, out DocumentStats? stats))
        {
            return false;
        }

        _totalTokenLength -= stats.TokenLength;
        if (_documentTerms.Remove(documentId, out HashSet<string>? terms))
        {
            foreach (string term in terms)
            {
                if (_postings.TryGetValue(term, out Dictionary<long, List<int>>? termDocs))
                {
                    termDocs.Remove(documentId);
                    if (termDocs.Count == 0)
                    {
                        _postings.Remove(term);
                    }
                }
            }
        }

        return true;
    }

    public IReadOnlyList<PostingEntry> GetPostings(string term)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(term);
        string normalized = term.Trim().ToLowerInvariant();
        if (!_postings.TryGetValue(normalized, out Dictionary<long, List<int>>? termDocs))
        {
            return Array.Empty<PostingEntry>();
        }

        return termDocs
            .OrderBy(entry => entry.Key)
            .Select(entry => new PostingEntry(entry.Key, entry.Value.Count, entry.Value.AsReadOnly()))
            .ToArray();
    }

    public int GetDocumentFrequency(string term)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(term);
        string normalized = term.Trim().ToLowerInvariant();
        return _postings.TryGetValue(normalized, out Dictionary<long, List<int>>? termDocs)
            ? termDocs.Count
            : 0;
    }

    public int GetTermFrequency(long documentId, string term)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(term);
        string normalized = term.Trim().ToLowerInvariant();
        if (!_postings.TryGetValue(normalized, out Dictionary<long, List<int>>? termDocs))
        {
            return 0;
        }

        return termDocs.TryGetValue(documentId, out List<int>? positions) ? positions.Count : 0;
    }

    public int GetDocumentLength(long documentId)
    {
        return _documentStats.TryGetValue(documentId, out DocumentStats? stats) ? stats.TokenLength : 0;
    }

    public IReadOnlyList<long> SearchAllTerms(IEnumerable<string> terms)
    {
        ArgumentNullException.ThrowIfNull(terms);
        List<string> normalized = terms
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim().ToLowerInvariant())
            .Where(t => t.Length >= _minTokenLength && !_stopWords.Contains(t))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (normalized.Count == 0)
        {
            return Array.Empty<long>();
        }

        List<Dictionary<long, List<int>>> postingMaps = new(normalized.Count);
        foreach (string term in normalized)
        {
            if (!_postings.TryGetValue(term, out Dictionary<long, List<int>>? docs))
            {
                return Array.Empty<long>();
            }

            postingMaps.Add(docs);
        }

        postingMaps.Sort((a, b) => a.Count.CompareTo(b.Count));
        HashSet<long> result = new(postingMaps[0].Keys);
        for (int i = 1; i < postingMaps.Count; i++)
        {
            result.IntersectWith(postingMaps[i].Keys);
            if (result.Count == 0)
            {
                return Array.Empty<long>();
            }
        }

        return result.OrderBy(id => id).ToArray();
    }

    public IReadOnlyList<long> SearchAnyTerm(IEnumerable<string> terms)
    {
        ArgumentNullException.ThrowIfNull(terms);
        HashSet<long> result = new();
        foreach (string raw in terms)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            string normalized = raw.Trim().ToLowerInvariant();
            if (_postings.TryGetValue(normalized, out Dictionary<long, List<int>>? docs))
            {
                result.UnionWith(docs.Keys);
            }
        }

        return result.OrderBy(id => id).ToArray();
    }

    public IReadOnlyList<long> SearchPhrase(string phrase)
    {
        ArgumentNullException.ThrowIfNull(phrase);
        IReadOnlyList<string> tokens = Tokenize(phrase);
        if (tokens.Count == 0)
        {
            return Array.Empty<long>();
        }

        if (tokens.Count == 1)
        {
            return SearchAllTerms(tokens);
        }

        IReadOnlyList<long> candidates = SearchAllTerms(tokens);
        if (candidates.Count == 0)
        {
            return Array.Empty<long>();
        }

        List<long> matches = new();
        foreach (long docId in candidates)
        {
            if (ContainsAdjacentPhrase(docId, tokens))
            {
                matches.Add(docId);
            }
        }

        return matches;
    }

    public void Clear()
    {
        _postings.Clear();
        _documentStats.Clear();
        _documentTerms.Clear();
        _totalTokenLength = 0;
    }

    private bool ContainsAdjacentPhrase(long documentId, IReadOnlyList<string> tokens)
    {
        List<int> firstPositions = _postings[tokens[0]][documentId];
        List<HashSet<int>> following = new(tokens.Count - 1);
        for (int i = 1; i < tokens.Count; i++)
        {
            following.Add(new HashSet<int>(_postings[tokens[i]][documentId]));
        }

        foreach (int start in firstPositions)
        {
            bool matched = true;
            for (int offset = 0; offset < following.Count; offset++)
            {
                if (!following[offset].Contains(start + offset + 1))
                {
                    matched = false;
                    break;
                }
            }

            if (matched)
            {
                return true;
            }
        }

        return false;
    }

    private void FlushToken(StringBuilder builder, List<string> tokens)
    {
        string token = builder.ToString();
        builder.Clear();
        if (token.Length >= _minTokenLength && !_stopWords.Contains(token))
        {
            tokens.Add(token);
        }
    }
}
