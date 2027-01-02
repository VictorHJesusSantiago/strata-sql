using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Sql.Binder;

public sealed record TableColumnSource(string Alias, IReadOnlyList<string> Columns);

public sealed record ColumnResolutionResult(
    bool IsResolved,
    bool IsAmbiguous,
    string? ResolvedQualifier,
    string ColumnName,
    IReadOnlyList<string> CandidateQualifiers,
    string? DiagnosticMessage);

public sealed class ColumnAmbiguityChecker
{
    private readonly List<TableColumnSource> _sources = new();
    private readonly HashSet<string> _coalescedColumns = new(StringComparer.OrdinalIgnoreCase);

    public int SourceCount => _sources.Count;

    public void AddSource(string alias, IEnumerable<string> columns)
    {
        if (string.IsNullOrWhiteSpace(alias))
        {
            throw new ArgumentException("Alias must not be null or whitespace.", nameof(alias));
        }

        ArgumentNullException.ThrowIfNull(columns);

        var normalizedAlias = alias.Trim();
        if (_sources.Any(s => string.Equals(s.Alias, normalizedAlias, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException($"Source alias '{normalizedAlias}' is already registered.");
        }

        var normalizedColumns = columns
            .Where(static c => !string.IsNullOrWhiteSpace(c))
            .Select(static c => c.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        _sources.Add(new TableColumnSource(normalizedAlias, normalizedColumns));
    }

    public bool RemoveSource(string alias)
    {
        if (string.IsNullOrWhiteSpace(alias))
        {
            return false;
        }

        var index = _sources.FindIndex(s => string.Equals(s.Alias, alias.Trim(), StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            return false;
        }

        _sources.RemoveAt(index);
        return true;
    }

    public void RegisterUsingColumns(IEnumerable<string> joinColumns)
    {
        ArgumentNullException.ThrowIfNull(joinColumns);

        foreach (var col in joinColumns)
        {
            if (string.IsNullOrWhiteSpace(col))
            {
                continue;
            }

            var trimmed = col.Trim();
            var matchingCount = _sources.Count(s => s.Columns.Contains(trimmed, StringComparer.OrdinalIgnoreCase));
            if (matchingCount < 2)
            {
                throw new InvalidOperationException(
                    $"USING column '{trimmed}' must exist in at least two registered sources.");
            }

            _coalescedColumns.Add(trimmed);
        }
    }

    public IReadOnlyList<string> RegisterNaturalJoin(string leftAlias, string rightAlias)
    {
        var left = FindSource(leftAlias)
            ?? throw new KeyNotFoundException($"Left source '{leftAlias}' not found.");
        var right = FindSource(rightAlias)
            ?? throw new KeyNotFoundException($"Right source '{rightAlias}' not found.");

        var shared = left.Columns
            .Intersect(right.Columns, StringComparer.OrdinalIgnoreCase)
            .OrderBy(static c => c, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        foreach (var col in shared)
        {
            _coalescedColumns.Add(col);
        }

        return shared;
    }

    public void Clear()
    {
        _sources.Clear();
        _coalescedColumns.Clear();
    }

    public ColumnResolutionResult CheckReference(string columnReference)
    {
        if (string.IsNullOrWhiteSpace(columnReference))
        {
            return new ColumnResolutionResult(
                false,
                false,
                null,
                string.Empty,
                Array.Empty<string>(),
                "Column reference cannot be null or empty.");
        }

        var parts = columnReference.Trim().Split('.');
        if (parts.Length > 2 || parts.Any(static p => string.IsNullOrWhiteSpace(p)))
        {
            return new ColumnResolutionResult(
                false,
                false,
                null,
                columnReference.Trim(),
                Array.Empty<string>(),
                $"Malformed column reference '{columnReference.Trim()}'.");
        }

        if (parts.Length == 2)
        {
            return CheckQualified(parts[0].Trim(), parts[1].Trim());
        }

        return CheckUnqualified(parts[0].Trim());
    }

    public IReadOnlyList<ColumnResolutionResult> CheckAll(IEnumerable<string> references)
    {
        ArgumentNullException.ThrowIfNull(references);
        return references.Select(CheckReference).ToArray();
    }

    public ColumnResolutionResult ValidateOrThrow(string columnReference)
    {
        var result = CheckReference(columnReference);
        if (!result.IsResolved)
        {
            throw new InvalidOperationException(result.DiagnosticMessage ?? $"Failed to resolve '{columnReference}'.");
        }

        return result;
    }

    public IReadOnlyList<string> GetAmbiguousColumns()
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in _sources)
        {
            foreach (var col in source.Columns)
            {
                counts[col] = counts.TryGetValue(col, out var c) ? c + 1 : 1;
            }
        }

        return counts
            .Where(kv => kv.Value > 1 && !_coalescedColumns.Contains(kv.Key))
            .Select(static kv => kv.Key)
            .OrderBy(static c => c, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public IReadOnlyList<string> SuggestQualifiedNames(string columnName)
    {
        if (string.IsNullOrWhiteSpace(columnName))
        {
            return Array.Empty<string>();
        }

        var normalized = columnName.Trim();
        return _sources
            .Where(s => s.Columns.Contains(normalized, StringComparer.OrdinalIgnoreCase))
            .Select(s => $"{s.Alias}.{normalized}")
            .OrderBy(static name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private ColumnResolutionResult CheckQualified(string qualifier, string columnName)
    {
        var source = FindSource(qualifier);
        if (source is null)
        {
            return new ColumnResolutionResult(
                false,
                false,
                null,
                columnName,
                Array.Empty<string>(),
                $"Unknown table qualifier '{qualifier}' in reference '{qualifier}.{columnName}'.");
        }

        if (!source.Columns.Contains(columnName, StringComparer.OrdinalIgnoreCase))
        {
            var otherMatches = FindMatchingQualifiers(columnName);
            var hint = otherMatches.Length > 0
                ? $" Did you mean: {string.Join(", ", otherMatches.Select(q => $"{q}.{columnName}"))}?"
                : string.Empty;
            return new ColumnResolutionResult(
                false,
                false,
                null,
                columnName,
                otherMatches,
                $"Column '{columnName}' does not exist in '{source.Alias}'.{hint}");
        }

        return new ColumnResolutionResult(
            true,
            false,
            source.Alias,
            columnName,
            new[] { source.Alias },
            null);
    }

    private ColumnResolutionResult CheckUnqualified(string columnName)
    {
        var candidates = FindMatchingQualifiers(columnName);
        if (candidates.Length == 0)
        {
            return new ColumnResolutionResult(
                false,
                false,
                null,
                columnName,
                Array.Empty<string>(),
                $"Column '{columnName}' was not found in any active source.");
        }

        if (candidates.Length == 1)
        {
            return new ColumnResolutionResult(
                true,
                false,
                candidates[0],
                columnName,
                candidates,
                null);
        }

        if (_coalescedColumns.Contains(columnName))
        {
            return new ColumnResolutionResult(
                true,
                false,
                candidates[0],
                columnName,
                candidates,
                null);
        }

        return new ColumnResolutionResult(
            false,
            true,
            null,
            columnName,
            candidates,
            $"Ambiguous column reference '{columnName}'; matches: {string.Join(", ", candidates.Select(q => $"{q}.{columnName}"))}.");
    }

    private TableColumnSource? FindSource(string alias)
    {
        return _sources.FirstOrDefault(s => string.Equals(s.Alias, alias.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    private string[] FindMatchingQualifiers(string columnName)
    {
        return _sources
            .Where(s => s.Columns.Contains(columnName, StringComparer.OrdinalIgnoreCase))
            .Select(static s => s.Alias)
            .OrderBy(static a => a, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }
}
