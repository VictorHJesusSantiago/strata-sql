using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Sql.Binder;

public enum ScopeKind
{
    Query,
    Subquery,
    Cte,
    DerivedTable,
    Lateral,
    Window
}

public sealed record ScopeEntry(
    string Alias,
    string SourceName,
    IReadOnlyList<string> Columns,
    ScopeKind Kind,
    int Depth,
    bool IsDerived,
    bool IsVisibleToOuter);

public sealed class ScopeAliasResolver
{
    private sealed class ScopeFrame
    {
        public ScopeFrame(ScopeKind kind, int depth, string? label)
        {
            Kind = kind;
            Depth = depth;
            Label = label;
            Entries = new Dictionary<string, ScopeEntry>(StringComparer.OrdinalIgnoreCase);
        }

        public ScopeKind Kind { get; }
        public int Depth { get; }
        public string? Label { get; }
        public Dictionary<string, ScopeEntry> Entries { get; }
    }

    private readonly List<ScopeFrame> _scopes = new();

    public ScopeAliasResolver()
    {
        _scopes.Add(new ScopeFrame(ScopeKind.Query, 0, "root"));
    }

    public int CurrentDepth => _scopes.Count - 1;

    public ScopeKind CurrentKind => _scopes[^1].Kind;

    public int ScopeCount => _scopes.Count;

    public int PushScope(ScopeKind kind, string? label = null)
    {
        var depth = _scopes.Count;
        _scopes.Add(new ScopeFrame(kind, depth, label));
        return depth;
    }

    public void PopScope()
    {
        if (_scopes.Count <= 1)
        {
            throw new InvalidOperationException("Cannot pop the root query scope.");
        }

        _scopes.RemoveAt(_scopes.Count - 1);
    }

    public ScopeEntry RegisterAlias(
        string alias,
        string sourceName,
        IEnumerable<string> columns,
        bool isDerived = false,
        bool isVisibleToOuter = true)
    {
        if (string.IsNullOrWhiteSpace(alias))
        {
            throw new ArgumentException("Alias must not be null or whitespace.", nameof(alias));
        }

        if (string.IsNullOrWhiteSpace(sourceName))
        {
            throw new ArgumentException("Source name must not be null or whitespace.", nameof(sourceName));
        }

        ArgumentNullException.ThrowIfNull(columns);

        var frame = _scopes[^1];
        var normalizedAlias = alias.Trim();
        if (frame.Entries.ContainsKey(normalizedAlias))
        {
            throw new InvalidOperationException(
                $"Duplicate alias '{normalizedAlias}' in scope depth {frame.Depth} ({frame.Kind}).");
        }

        var columnList = columns
            .Where(static c => !string.IsNullOrWhiteSpace(c))
            .Select(static c => c.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var entry = new ScopeEntry(
            normalizedAlias,
            sourceName.Trim(),
            columnList,
            frame.Kind,
            frame.Depth,
            isDerived,
            isVisibleToOuter);

        frame.Entries[normalizedAlias] = entry;
        return entry;
    }

    public bool TryResolve(string alias, out ScopeEntry? entry)
    {
        entry = null;
        if (string.IsNullOrWhiteSpace(alias))
        {
            return false;
        }

        var normalized = alias.Trim();
        var currentDepth = _scopes.Count - 1;
        for (var i = currentDepth; i >= 0; i--)
        {
            if (!_scopes[i].Entries.TryGetValue(normalized, out var candidate))
            {
                continue;
            }

            if (i < currentDepth && !candidate.IsVisibleToOuter)
            {
                continue;
            }

            entry = candidate;
            return true;
        }

        return false;
    }

    public ScopeEntry Resolve(string alias)
    {
        if (TryResolve(alias, out var entry) && entry is not null)
        {
            return entry;
        }

        throw new KeyNotFoundException($"Alias '{alias}' could not be resolved in any visible scope.");
    }

    public bool IsShadowed(string alias)
    {
        if (string.IsNullOrWhiteSpace(alias))
        {
            return false;
        }

        var normalized = alias.Trim();
        var currentFrame = _scopes[^1];
        if (!currentFrame.Entries.ContainsKey(normalized))
        {
            return false;
        }

        for (var i = _scopes.Count - 2; i >= 0; i--)
        {
            if (_scopes[i].Entries.TryGetValue(normalized, out var outer) && outer.IsVisibleToOuter)
            {
                return true;
            }
        }

        return false;
    }

    public IReadOnlyList<ScopeEntry> GetCurrentScopeAliases()
    {
        return _scopes[^1].Entries.Values
            .OrderBy(static e => e.Alias, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public IReadOnlyList<ScopeEntry> GetVisibleAliases()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<ScopeEntry>();
        var currentDepth = _scopes.Count - 1;

        for (var i = currentDepth; i >= 0; i--)
        {
            foreach (var entry in _scopes[i].Entries.Values)
            {
                if (i < currentDepth && !entry.IsVisibleToOuter)
                {
                    continue;
                }

                if (seen.Add(entry.Alias))
                {
                    result.Add(entry);
                }
            }
        }

        return result
            .OrderBy(static e => e.Alias, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public IReadOnlyList<ScopeEntry> GetScopeChain(string alias)
    {
        if (string.IsNullOrWhiteSpace(alias))
        {
            return Array.Empty<ScopeEntry>();
        }

        var normalized = alias.Trim();
        var chain = new List<ScopeEntry>();
        for (var i = _scopes.Count - 1; i >= 0; i--)
        {
            if (_scopes[i].Entries.TryGetValue(normalized, out var entry))
            {
                chain.Add(entry);
            }
        }

        return chain;
    }

    public IReadOnlyList<ScopeEntry> FindSourcesByColumn(string columnName, bool includeCurrentScope = true)
    {
        if (string.IsNullOrWhiteSpace(columnName))
        {
            return Array.Empty<ScopeEntry>();
        }

        var normalized = columnName.Trim();
        var startIndex = includeCurrentScope ? _scopes.Count - 1 : _scopes.Count - 2;
        var currentDepth = _scopes.Count - 1;
        var matches = new List<ScopeEntry>();

        for (var i = startIndex; i >= 0; i--)
        {
            foreach (var entry in _scopes[i].Entries.Values)
            {
                if (i < currentDepth && !entry.IsVisibleToOuter)
                {
                    continue;
                }

                if (entry.Columns.Contains(normalized, StringComparer.OrdinalIgnoreCase))
                {
                    matches.Add(entry);
                }
            }
        }

        return matches;
    }

    public static string GetEffectiveAlias(string? explicitAlias, string sourceName)
    {
        if (!string.IsNullOrWhiteSpace(explicitAlias))
        {
            return explicitAlias.Trim();
        }

        if (string.IsNullOrWhiteSpace(sourceName))
        {
            throw new ArgumentException("Source name must not be null or whitespace.", nameof(sourceName));
        }

        var trimmed = sourceName.Trim();
        var dotIndex = trimmed.LastIndexOf('.');
        return dotIndex >= 0 && dotIndex < trimmed.Length - 1
            ? trimmed[(dotIndex + 1)..]
            : trimmed;
    }
}
