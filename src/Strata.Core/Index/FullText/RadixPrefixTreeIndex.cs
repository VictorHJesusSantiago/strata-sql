using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Index.FullText;

public sealed record RadixPrefixMatch(string Key, IReadOnlyList<long> RowIds);

public sealed class RadixPrefixTreeIndex
{
    private sealed class RadixNode
    {
        public string Label { get; set; }
        public SortedDictionary<char, RadixNode> Children { get; } = new();
        public HashSet<long> RowIds { get; } = new();

        public RadixNode(string label)
        {
            Label = label;
        }

        public bool HasValues => RowIds.Count > 0;
    }

    private readonly RadixNode _root = new(string.Empty);
    private readonly bool _ignoreCase;
    private int _keyCount;
    private int _entryCount;

    public RadixPrefixTreeIndex(bool ignoreCase = false)
    {
        _ignoreCase = ignoreCase;
    }

    public int KeyCount => _keyCount;

    public int EntryCount => _entryCount;

    public bool IgnoreCase => _ignoreCase;

    public void Insert(string key, long rowId)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        string normalized = Normalize(key);
        RadixNode current = _root;
        int offset = 0;

        while (offset < normalized.Length)
        {
            char branch = normalized[offset];
            if (!current.Children.TryGetValue(branch, out RadixNode? child))
            {
                RadixNode leaf = new(normalized[offset..]);
                leaf.RowIds.Add(rowId);
                current.Children[branch] = leaf;
                _keyCount++;
                _entryCount++;
                return;
            }

            int common = GetCommonPrefixLength(normalized, offset, child.Label);
            if (common == child.Label.Length)
            {
                offset += common;
                current = child;
                continue;
            }

            RadixNode split = new(child.Label[..common]);
            current.Children[branch] = split;

            string remainderLabel = child.Label[common..];
            child.Label = remainderLabel;
            split.Children[remainderLabel[0]] = child;

            offset += common;
            if (offset == normalized.Length)
            {
                split.RowIds.Add(rowId);
                _keyCount++;
                _entryCount++;
                return;
            }

            RadixNode inserted = new(normalized[offset..]);
            inserted.RowIds.Add(rowId);
            split.Children[inserted.Label[0]] = inserted;
            _keyCount++;
            _entryCount++;
            return;
        }

        if (!current.HasValues)
        {
            _keyCount++;
        }

        if (current.RowIds.Add(rowId))
        {
            _entryCount++;
        }
    }

    public bool Delete(string key, long rowId)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        string normalized = Normalize(key);
        bool removed = DeleteRecursive(_root, normalized, 0, rowId);
        return removed;
    }

    public IReadOnlyList<long> Lookup(string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        string normalized = Normalize(key);
        RadixNode? node = FindExactNode(normalized);
        if (node is null || !node.HasValues)
        {
            return Array.Empty<long>();
        }

        return node.RowIds.OrderBy(id => id).ToArray();
    }

    public IReadOnlyList<RadixPrefixMatch> SearchPrefix(string prefix, int limit = int.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        if (limit <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "Limit must be positive.");
        }

        string normalized = Normalize(prefix);
        List<RadixPrefixMatch> results = new();
        RadixNode current = _root;
        string built = string.Empty;
        int offset = 0;

        while (offset < normalized.Length)
        {
            if (!current.Children.TryGetValue(normalized[offset], out RadixNode? child))
            {
                return results;
            }

            int common = GetCommonPrefixLength(normalized, offset, child.Label);
            built += child.Label;
            offset += common;
            current = child;

            if (common < child.Label.Length)
            {
                if (offset < normalized.Length)
                {
                    return results;
                }

                break;
            }
        }

        CollectMatches(current, built, limit, results);
        return results;
    }

    public RadixPrefixMatch? LongestPrefixMatch(string input)
    {
        ArgumentNullException.ThrowIfNull(input);
        string normalized = Normalize(input);
        RadixNode current = _root;
        string built = string.Empty;
        RadixPrefixMatch? best = null;
        int offset = 0;

        while (offset < normalized.Length)
        {
            if (!current.Children.TryGetValue(normalized[offset], out RadixNode? child))
            {
                break;
            }

            int common = GetCommonPrefixLength(normalized, offset, child.Label);
            if (common < child.Label.Length)
            {
                break;
            }

            built += child.Label;
            offset += common;
            current = child;

            if (current.HasValues)
            {
                best = new RadixPrefixMatch(built, current.RowIds.OrderBy(id => id).ToArray());
            }
        }

        return best;
    }

    public int GetNodeCount()
    {
        return CountNodes(_root);
    }

    public void Clear()
    {
        _root.Children.Clear();
        _root.RowIds.Clear();
        _keyCount = 0;
        _entryCount = 0;
    }

    private RadixNode? FindExactNode(string normalized)
    {
        RadixNode current = _root;
        int offset = 0;

        while (offset < normalized.Length)
        {
            if (!current.Children.TryGetValue(normalized[offset], out RadixNode? child))
            {
                return null;
            }

            int common = GetCommonPrefixLength(normalized, offset, child.Label);
            if (common < child.Label.Length)
            {
                return null;
            }

            offset += common;
            current = child;
        }

        return current;
    }

    private bool DeleteRecursive(RadixNode parent, string key, int offset, long rowId)
    {
        if (offset == key.Length)
        {
            return false;
        }

        char branch = key[offset];
        if (!parent.Children.TryGetValue(branch, out RadixNode? child))
        {
            return false;
        }

        int common = GetCommonPrefixLength(key, offset, child.Label);
        if (common < child.Label.Length)
        {
            return false;
        }

        int nextOffset = offset + common;
        bool removed;
        if (nextOffset == key.Length)
        {
            removed = child.RowIds.Remove(rowId);
            if (removed)
            {
                _entryCount--;
                if (!child.HasValues)
                {
                    _keyCount--;
                }
            }
        }
        else
        {
            removed = DeleteRecursive(child, key, nextOffset, rowId);
        }

        if (!removed)
        {
            return false;
        }

        if (!child.HasValues && child.Children.Count == 0)
        {
            parent.Children.Remove(branch);
        }
        else if (!child.HasValues && child.Children.Count == 1)
        {
            RadixNode grandChild = child.Children.Values.First();
            child.Label += grandChild.Label;
            child.RowIds.UnionWith(grandChild.RowIds);
            child.Children.Clear();
            foreach (KeyValuePair<char, RadixNode> entry in grandChild.Children)
            {
                child.Children[entry.Key] = entry.Value;
            }
        }

        return true;
    }

    private static void CollectMatches(
        RadixNode node,
        string path,
        int limit,
        List<RadixPrefixMatch> results)
    {
        if (results.Count >= limit)
        {
            return;
        }

        if (node.HasValues)
        {
            results.Add(new RadixPrefixMatch(path, node.RowIds.OrderBy(id => id).ToArray()));
            if (results.Count >= limit)
            {
                return;
            }
        }

        foreach (RadixNode child in node.Children.Values)
        {
            CollectMatches(child, path + child.Label, limit, results);
            if (results.Count >= limit)
            {
                return;
            }
        }
    }

    private static int CountNodes(RadixNode node)
    {
        int count = 1;
        foreach (RadixNode child in node.Children.Values)
        {
            count += CountNodes(child);
        }

        return count;
    }

    private static int GetCommonPrefixLength(string key, int offset, string label)
    {
        int max = Math.Min(key.Length - offset, label.Length);
        int i = 0;
        while (i < max && key[offset + i] == label[i])
        {
            i++;
        }

        return i;
    }

    private string Normalize(string value)
    {
        return _ignoreCase ? value.ToLowerInvariant() : value;
    }
}
