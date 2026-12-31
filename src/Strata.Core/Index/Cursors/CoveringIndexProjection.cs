using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Index.Cursors;

/// <summary>
/// Describes whether a query can be satisfied purely from an index without heap lookups.
/// </summary>
public sealed record CoverageReport(
    bool IsCovering,
    IReadOnlyList<string> KeyColumnsUsed,
    IReadOnlyList<string> IncludedColumnsUsed,
    IReadOnlyList<string> MissingColumns,
    int MatchedLeadingPrefixLength);

/// <summary>
/// Analyzes index-only scan eligibility and projects index entries directly into output rows
/// using either column names or precomputed integer slot maps.
/// </summary>
public sealed class CoveringIndexProjection
{
    private readonly List<string> _keyColumns;
    private readonly List<string> _includedColumns;
    private readonly Dictionary<string, int> _slotIndexByColumn;
    private readonly HashSet<string> _keySet;
    private readonly HashSet<string> _includedSet;
    private readonly StringComparer _comparer;

    public CoveringIndexProjection(
        IReadOnlyList<string> keyColumns,
        IReadOnlyList<string>? includedColumns = null,
        StringComparer? comparer = null)
    {
        ArgumentNullException.ThrowIfNull(keyColumns);
        if (keyColumns.Count == 0)
        {
            throw new ArgumentException("At least one key column is required.", nameof(keyColumns));
        }

        _comparer = comparer ?? StringComparer.OrdinalIgnoreCase;
        _keyColumns = new List<string>(keyColumns.Count);
        _includedColumns = new List<string>(includedColumns?.Count ?? 0);
        _slotIndexByColumn = new Dictionary<string, int>(_comparer);
        _keySet = new HashSet<string>(_comparer);
        _includedSet = new HashSet<string>(_comparer);

        foreach (string col in keyColumns)
        {
            RegisterColumn(col, isKey: true);
        }

        if (includedColumns is not null)
        {
            foreach (string col in includedColumns)
            {
                RegisterColumn(col, isKey: false);
            }
        }
    }

    public IReadOnlyList<string> KeyColumns => _keyColumns;
    public IReadOnlyList<string> IncludedColumns => _includedColumns;
    public int TotalColumnCount => _keyColumns.Count + _includedColumns.Count;

    public CoverageReport EvaluateCoverage(
        IReadOnlyList<string> requiredColumns,
        IReadOnlyList<string>? filterColumns = null)
    {
        ArgumentNullException.ThrowIfNull(requiredColumns);

        HashSet<string> allNeeded = new(_comparer);
        foreach (string col in requiredColumns)
        {
            ValidateColumnName(col, nameof(requiredColumns));
            allNeeded.Add(col);
        }

        if (filterColumns is not null)
        {
            foreach (string col in filterColumns)
            {
                ValidateColumnName(col, nameof(filterColumns));
                allNeeded.Add(col);
            }
        }

        List<string> keyUsed = new();
        List<string> includedUsed = new();
        List<string> missing = new();

        foreach (string col in allNeeded)
        {
            if (_keySet.Contains(col))
            {
                keyUsed.Add(col);
            }
            else if (_includedSet.Contains(col))
            {
                includedUsed.Add(col);
            }
            else
            {
                missing.Add(col);
            }
        }

        int prefixLength = ComputeLeadingPrefixMatch(filterColumns);
        return new CoverageReport(
            IsCovering: missing.Count == 0,
            KeyColumnsUsed: keyUsed,
            IncludedColumnsUsed: includedUsed,
            MissingColumns: missing,
            MatchedLeadingPrefixLength: prefixLength);
    }

    public bool CanSatisfyOrderBy(IReadOnlyList<(string Column, bool Descending)> orderBy)
    {
        ArgumentNullException.ThrowIfNull(orderBy);
        if (orderBy.Count == 0 || orderBy.Count > _keyColumns.Count)
        {
            return orderBy.Count == 0;
        }

        bool direction = orderBy[0].Descending;
        for (int i = 0; i < orderBy.Count; i++)
        {
            if (!_comparer.Equals(_keyColumns[i], orderBy[i].Column))
            {
                return false;
            }

            if (orderBy[i].Descending != direction)
            {
                return false;
            }
        }

        return true;
    }

    public int[] BuildProjectionMap(IReadOnlyList<string> outputColumns)
    {
        ArgumentNullException.ThrowIfNull(outputColumns);
        int[] slots = new int[outputColumns.Count];

        for (int i = 0; i < outputColumns.Count; i++)
        {
            string col = outputColumns[i];
            ValidateColumnName(col, nameof(outputColumns));
            if (!_slotIndexByColumn.TryGetValue(col, out int slotIndex))
            {
                throw new InvalidOperationException($"Column '{col}' is not covered by this index.");
            }

            slots[i] = slotIndex;
        }

        return slots;
    }

    public object?[] ProjectFromSlots(IReadOnlyList<object?> slotValues, int[] projectionMap)
    {
        ArgumentNullException.ThrowIfNull(slotValues);
        ArgumentNullException.ThrowIfNull(projectionMap);

        if (slotValues.Count != TotalColumnCount)
        {
            throw new ArgumentException($"Expected {TotalColumnCount} slot values, received {slotValues.Count}.", nameof(slotValues));
        }

        object?[] result = new object?[projectionMap.Length];
        for (int i = 0; i < projectionMap.Length; i++)
        {
            int slot = projectionMap[i];
            if (slot < 0 || slot >= slotValues.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(projectionMap), $"Slot index {slot} is out of range.");
            }

            result[i] = slotValues[slot];
        }

        return result;
    }

    public IReadOnlyList<object?[]> ProjectBatch(
        IReadOnlyList<IReadOnlyDictionary<string, object?>> indexRows,
        IReadOnlyList<string> outputColumns)
    {
        ArgumentNullException.ThrowIfNull(indexRows);
        int[] _ = BuildProjectionMap(outputColumns);

        List<object?[]> projected = new(indexRows.Count);
        foreach (IReadOnlyDictionary<string, object?> row in indexRows)
        {
            if (row is null)
            {
                throw new ArgumentException("Index row batch contains a null entry.", nameof(indexRows));
            }

            object?[] values = new object?[outputColumns.Count];
            for (int i = 0; i < outputColumns.Count; i++)
            {
                string col = outputColumns[i];
                if (!TryGetCaseInsensitiveValue(row, col, out object? value))
                {
                    throw new KeyNotFoundException($"Column '{col}' is missing from the index row payload.");
                }

                values[i] = value;
            }

            projected.Add(values);
        }

        return projected;
    }

    private int ComputeLeadingPrefixMatch(IReadOnlyList<string>? filterColumns)
    {
        if (filterColumns is null || filterColumns.Count == 0)
        {
            return 0;
        }

        HashSet<string> filters = new(filterColumns, _comparer);
        int matched = 0;
        foreach (string keyCol in _keyColumns)
        {
            if (filters.Contains(keyCol))
            {
                matched++;
            }
            else
            {
                break;
            }
        }

        return matched;
    }

    private bool TryGetCaseInsensitiveValue(IReadOnlyDictionary<string, object?> row, string column, out object? value)
    {
        if (row.TryGetValue(column, out value))
        {
            return true;
        }

        KeyValuePair<string, object?> match = row.FirstOrDefault(kvp => _comparer.Equals(kvp.Key, column));
        if (match.Key is not null)
        {
            value = match.Value;
            return true;
        }

        value = null;
        return false;
    }

    private void RegisterColumn(string column, bool isKey)
    {
        ValidateColumnName(column, isKey ? "keyColumns" : "includedColumns");
        if (_slotIndexByColumn.ContainsKey(column))
        {
            throw new ArgumentException($"Duplicate column '{column}' specified in index definition.");
        }

        int slotIndex = _slotIndexByColumn.Count;
        _slotIndexByColumn[column] = slotIndex;

        if (isKey)
        {
            _keyColumns.Add(column);
            _keySet.Add(column);
        }
        else
        {
            _includedColumns.Add(column);
            _includedSet.Add(column);
        }
    }

    private static void ValidateColumnName(string column, string paramName)
    {
        if (string.IsNullOrWhiteSpace(column))
        {
            throw new ArgumentException("Column name cannot be null or whitespace.", paramName);
        }
    }
}
