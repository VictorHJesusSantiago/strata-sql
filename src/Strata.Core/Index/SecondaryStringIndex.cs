using System;
using System.Collections.Generic;
using Strata.Core.Index;

namespace Strata.Core.Index;

/// <summary>
/// Índice secundário ordenado para colunas TEXT com suporte a igualdade exata,
/// busca por prefixo (LIKE 'pref%') e múltiplas referências por valor indexado.
/// </summary>
public sealed class SecondaryStringIndex
{
    private readonly SortedDictionary<string, List<RecordPointer>> _entries = new(StringComparer.Ordinal);

    public string IndexName { get; }
    public string TableName { get; }
    public string ColumnName { get; }
    public int DistinctKeyCount => _entries.Count;

    public SecondaryStringIndex(string indexName, string tableName, string columnName)
    {
        IndexName = indexName ?? throw new ArgumentNullException(nameof(indexName));
        TableName = tableName ?? throw new ArgumentNullException(nameof(tableName));
        ColumnName = columnName ?? throw new ArgumentNullException(nameof(columnName));
    }

    public int TotalEntryCount
    {
        get
        {
            int count = 0;
            foreach (List<RecordPointer> list in _entries.Values)
            {
                count += list.Count;
            }
            return count;
        }
    }

    public void Add(string key, RecordPointer pointer)
    {
        if (key is null)
        {
            return;
        }
        if (!_entries.TryGetValue(key, out List<RecordPointer>? list))
        {
            list = new List<RecordPointer>();
            _entries[key] = list;
        }
        if (!list.Contains(pointer))
        {
            list.Add(pointer);
        }
    }

    public bool Remove(string key, RecordPointer pointer)
    {
        if (key is null || !_entries.TryGetValue(key, out List<RecordPointer>? list))
        {
            return false;
        }
        bool removed = list.Remove(pointer);
        if (list.Count == 0)
        {
            _entries.Remove(key);
        }
        return removed;
    }

    public IReadOnlyList<RecordPointer> FindExact(string key)
    {
        if (key is not null && _entries.TryGetValue(key, out List<RecordPointer>? list))
        {
            return list;
        }
        return Array.Empty<RecordPointer>();
    }

    public IReadOnlyList<(string Key, RecordPointer Pointer)> FindByPrefix(string prefix)
    {
        List<(string, RecordPointer)> results = new();
        if (prefix is null)
        {
            return results;
        }

        foreach (KeyValuePair<string, List<RecordPointer>> kv in _entries)
        {
            int cmp = string.Compare(kv.Key, prefix, StringComparison.Ordinal);
            if (cmp < 0)
            {
                continue;
            }
            if (!kv.Key.StartsWith(prefix, StringComparison.Ordinal))
            {
                break;
            }
            foreach (RecordPointer ptr in kv.Value)
            {
                results.Add((kv.Key, ptr));
            }
        }
        return results;
    }

    public void Clear() => _entries.Clear();

    public IReadOnlyList<(string Key, RecordPointer Pointer)> FindRange(string minInclusive, string maxInclusive)
    {
        List<(string, RecordPointer)> results = new();
        if (minInclusive is null || maxInclusive is null || string.Compare(minInclusive, maxInclusive, StringComparison.Ordinal) > 0)
        {
            return results;
        }
        foreach (KeyValuePair<string, List<RecordPointer>> kv in _entries)
        {
            if (string.Compare(kv.Key, minInclusive, StringComparison.Ordinal) < 0) continue;
            if (string.Compare(kv.Key, maxInclusive, StringComparison.Ordinal) > 0) break;
            foreach (RecordPointer ptr in kv.Value)
            {
                results.Add((kv.Key, ptr));
            }
        }
        return results;
    }
}
