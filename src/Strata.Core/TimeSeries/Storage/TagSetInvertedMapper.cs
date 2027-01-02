using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Strata.Core.TimeSeries.Storage;

public sealed record TagFilter(
    IReadOnlyDictionary<string, IReadOnlyList<string>>? IncludeAny = null,
    IReadOnlyDictionary<string, string>? ExcludeExact = null,
    IReadOnlyList<string>? RequiredKeys = null);

public sealed class TagSetInvertedMapper
{
    private readonly Dictionary<string, Dictionary<string, HashSet<string>>> _postings =
        new Dictionary<string, Dictionary<string, HashSet<string>>>(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, string>> _seriesTags =
        new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);

    public int SeriesCount => _seriesTags.Count;

    public int PostingEntryCount => _postings.Values.Sum(valueMap => valueMap.Values.Sum(set => set.Count));

    public static string FormatCanonicalSeriesKey(string metricName, IReadOnlyDictionary<string, string> tags)
    {
        if (string.IsNullOrWhiteSpace(metricName))
        {
            throw new ArgumentException("Metric name must not be null or whitespace.", nameof(metricName));
        }

        ArgumentNullException.ThrowIfNull(tags);

        StringBuilder builder = new StringBuilder();
        AppendEscaped(builder, metricName);

        foreach (KeyValuePair<string, string> pair in tags.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(pair.Key))
            {
                throw new ArgumentException("Tag keys must not be null or whitespace.", nameof(tags));
            }

            builder.Append(',');
            AppendEscaped(builder, pair.Key);
            builder.Append('=');
            AppendEscaped(builder, pair.Value ?? string.Empty);
        }

        return builder.ToString();
    }

    public static (string MetricName, IReadOnlyDictionary<string, string> Tags) ParseCanonicalSeriesKey(string seriesKey)
    {
        if (string.IsNullOrWhiteSpace(seriesKey))
        {
            throw new FormatException("Canonical series key must not be empty.");
        }

        List<string> segments = SplitEscaped(seriesKey, ',');
        string metricName = Unescape(segments[0]);
        if (string.IsNullOrWhiteSpace(metricName))
        {
            throw new FormatException("Metric name segment cannot be empty.");
        }

        Dictionary<string, string> tags = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int index = 1; index < segments.Count; index++)
        {
            List<string> kv = SplitEscaped(segments[index], '=');
            if (kv.Count != 2)
            {
                throw new FormatException($"Malformed tag segment '{segments[index]}' in series key.");
            }

            string key = Unescape(kv[0]);
            string value = Unescape(kv[1]);
            if (string.IsNullOrWhiteSpace(key))
            {
                throw new FormatException("Tag key cannot be empty in canonical series key.");
            }

            tags[key] = value;
        }

        return (metricName, tags);
    }

    public void IndexSeries(string seriesKey, IReadOnlyDictionary<string, string> tags)
    {
        if (string.IsNullOrWhiteSpace(seriesKey))
        {
            throw new ArgumentException("Series key must not be null or whitespace.", nameof(seriesKey));
        }

        ArgumentNullException.ThrowIfNull(tags);

        Dictionary<string, string> normalized = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> pair in tags)
        {
            if (string.IsNullOrWhiteSpace(pair.Key))
            {
                throw new ArgumentException("Tag keys must not be null or whitespace.", nameof(tags));
            }

            normalized[pair.Key] = pair.Value ?? string.Empty;
        }

        if (_seriesTags.ContainsKey(seriesKey))
        {
            RemoveSeries(seriesKey);
        }

        _seriesTags[seriesKey] = normalized;
        foreach (KeyValuePair<string, string> pair in normalized)
        {
            if (!_postings.TryGetValue(pair.Key, out Dictionary<string, HashSet<string>>? valueMap))
            {
                valueMap = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
                _postings[pair.Key] = valueMap;
            }

            if (!valueMap.TryGetValue(pair.Value, out HashSet<string>? seriesSet))
            {
                seriesSet = new HashSet<string>(StringComparer.Ordinal);
                valueMap[pair.Value] = seriesSet;
            }

            seriesSet.Add(seriesKey);
        }
    }

    public bool RemoveSeries(string seriesKey)
    {
        if (!_seriesTags.TryGetValue(seriesKey, out Dictionary<string, string>? tags))
        {
            return false;
        }

        foreach (KeyValuePair<string, string> pair in tags)
        {
            if (_postings.TryGetValue(pair.Key, out Dictionary<string, HashSet<string>>? valueMap) &&
                valueMap.TryGetValue(pair.Value, out HashSet<string>? seriesSet))
            {
                seriesSet.Remove(seriesKey);
                if (seriesSet.Count == 0)
                {
                    valueMap.Remove(pair.Value);
                }

                if (valueMap.Count == 0)
                {
                    _postings.Remove(pair.Key);
                }
            }
        }

        return _seriesTags.Remove(seriesKey);
    }

    public IReadOnlyDictionary<string, string>? GetTags(string seriesKey)
    {
        if (!_seriesTags.TryGetValue(seriesKey, out Dictionary<string, string>? tags))
        {
            return null;
        }

        return new Dictionary<string, string>(tags, StringComparer.Ordinal);
    }

    public IReadOnlyList<string> GetTagKeys()
    {
        return _postings.Keys.OrderBy(key => key, StringComparer.Ordinal).ToList();
    }

    public IReadOnlyList<string> GetTagValues(string tagKey)
    {
        if (!_postings.TryGetValue(tagKey, out Dictionary<string, HashSet<string>>? valueMap))
        {
            return Array.Empty<string>();
        }

        return valueMap.Keys.OrderBy(value => value, StringComparer.Ordinal).ToList();
    }

    public IReadOnlyList<string> QueryExact(IReadOnlyDictionary<string, string> requiredTags)
    {
        ArgumentNullException.ThrowIfNull(requiredTags);
        Dictionary<string, IReadOnlyList<string>> includeAny =
            requiredTags.ToDictionary(
                pair => pair.Key,
                pair => (IReadOnlyList<string>)new[] { pair.Value },
                StringComparer.Ordinal);
        return Query(new TagFilter(IncludeAny: includeAny));
    }

    public IReadOnlyList<string> Query(TagFilter filter)
    {
        ArgumentNullException.ThrowIfNull(filter);

        List<HashSet<string>> candidateSets = new List<HashSet<string>>();

        if (filter.IncludeAny is not null)
        {
            foreach (KeyValuePair<string, IReadOnlyList<string>> clause in filter.IncludeAny)
            {
                if (clause.Value is null || clause.Value.Count == 0)
                {
                    return Array.Empty<string>();
                }

                if (!_postings.TryGetValue(clause.Key, out Dictionary<string, HashSet<string>>? valueMap))
                {
                    return Array.Empty<string>();
                }

                HashSet<string> union = new HashSet<string>(StringComparer.Ordinal);
                foreach (string allowedValue in clause.Value)
                {
                    if (valueMap.TryGetValue(allowedValue, out HashSet<string>? posting))
                    {
                        union.UnionWith(posting);
                    }
                }

                if (union.Count == 0)
                {
                    return Array.Empty<string>();
                }

                candidateSets.Add(union);
            }
        }

        HashSet<string> matches;
        if (candidateSets.Count > 0)
        {
            candidateSets.Sort((left, right) => left.Count.CompareTo(right.Count));
            matches = new HashSet<string>(candidateSets[0], StringComparer.Ordinal);
            for (int index = 1; index < candidateSets.Count; index++)
            {
                matches.IntersectWith(candidateSets[index]);
                if (matches.Count == 0)
                {
                    return Array.Empty<string>();
                }
            }
        }
        else
        {
            matches = new HashSet<string>(_seriesTags.Keys, StringComparer.Ordinal);
        }

        if (filter.RequiredKeys is not null)
        {
            foreach (string requiredKey in filter.RequiredKeys)
            {
                matches.RemoveWhere(key => !_seriesTags[key].ContainsKey(requiredKey));
            }
        }

        if (filter.ExcludeExact is not null)
        {
            foreach (KeyValuePair<string, string> exclusion in filter.ExcludeExact)
            {
                if (_postings.TryGetValue(exclusion.Key, out Dictionary<string, HashSet<string>>? valueMap) &&
                    valueMap.TryGetValue(exclusion.Value, out HashSet<string>? excluded))
                {
                    matches.ExceptWith(excluded);
                }
            }
        }

        return matches.OrderBy(key => key, StringComparer.Ordinal).ToList();
    }

    private static void AppendEscaped(StringBuilder builder, string value)
    {
        foreach (char ch in value)
        {
            if (ch == '\\' || ch == ',' || ch == '=')
            {
                builder.Append('\\');
            }

            builder.Append(ch);
        }
    }

    private static List<string> SplitEscaped(string input, char delimiter)
    {
        List<string> parts = new List<string>();
        StringBuilder current = new StringBuilder();
        bool escaped = false;

        foreach (char ch in input)
        {
            if (escaped)
            {
                current.Append('\\');
                current.Append(ch);
                escaped = false;
            }
            else if (ch == '\\')
            {
                escaped = true;
            }
            else if (ch == delimiter)
            {
                parts.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(ch);
            }
        }

        if (escaped)
        {
            throw new FormatException("Trailing escape character in canonical series key.");
        }

        parts.Add(current.ToString());
        return parts;
    }

    private static string Unescape(string input)
    {
        StringBuilder result = new StringBuilder(input.Length);
        for (int index = 0; index < input.Length; index++)
        {
            char ch = input[index];
            if (ch == '\\')
            {
                if (index + 1 >= input.Length)
                {
                    throw new FormatException("Incomplete escape sequence in canonical series key.");
                }

                index += 1;
                result.Append(input[index]);
            }
            else
            {
                result.Append(ch);
            }
        }

        return result.ToString();
    }
}
