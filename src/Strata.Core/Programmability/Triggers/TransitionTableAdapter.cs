using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Programmability.Triggers;

public enum TransitionTableKind
{
    OldTable,
    NewTable
}

public sealed class TransitionTableRow
{
    private readonly IReadOnlyDictionary<string, int> _columnOrdinals;
    private readonly object?[] _values;

    internal TransitionTableRow(
        long sequenceNumber,
        TriggerDmlOperation operation,
        IReadOnlyList<string> columnNames,
        IReadOnlyDictionary<string, int> columnOrdinals,
        object?[] values,
        IReadOnlyList<int> changedColumnIndexes)
    {
        SequenceNumber = sequenceNumber;
        Operation = operation;
        ColumnNames = columnNames;
        _columnOrdinals = columnOrdinals;
        _values = values;
        ChangedColumnIndexes = changedColumnIndexes;
    }

    public long SequenceNumber { get; }

    public TriggerDmlOperation Operation { get; }

    public IReadOnlyList<string> ColumnNames { get; }

    public IReadOnlyList<int> ChangedColumnIndexes { get; }

    public int ColumnCount => _values.Length;

    public object? this[int ordinal]
    {
        get
        {
            if (ordinal < 0 || ordinal >= _values.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(ordinal), $"Column ordinal {ordinal} is out of range.");
            }

            return _values[ordinal];
        }
    }

    public object? this[string columnName]
    {
        get
        {
            if (!TryGetValue(columnName, out object? value))
            {
                throw new KeyNotFoundException($"Column '{columnName}' does not exist in transition table.");
            }

            return value;
        }
    }

    public bool TryGetValue(string columnName, out object? value)
    {
        if (string.IsNullOrWhiteSpace(columnName) || !_columnOrdinals.TryGetValue(columnName, out int ordinal))
        {
            value = null;
            return false;
        }

        value = _values[ordinal];
        return true;
    }

    public T GetTyped<T>(string columnName)
    {
        object? raw = this[columnName];
        if (raw is null)
        {
            if (default(T) is null)
            {
                return default!;
            }

            throw new InvalidCastException($"Column '{columnName}' is null and cannot be cast to '{typeof(T).Name}'.");
        }

        return (T)raw;
    }

    public IReadOnlyDictionary<string, object?> ToDictionary()
    {
        var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < ColumnNames.Count; i++)
        {
            result[ColumnNames[i]] = _values[i];
        }

        return result;
    }
}

public sealed class TransitionTableAdapter
{
    private readonly RowTransitionBuffer _buffer;
    private readonly string[] _columnNames;
    private readonly Dictionary<string, int> _columnOrdinals;

    public TransitionTableAdapter(
        RowTransitionBuffer buffer,
        IReadOnlyList<string> columnNames,
        TransitionTableKind kind)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        ArgumentNullException.ThrowIfNull(columnNames);

        if (columnNames.Count != buffer.ColumnCount)
        {
            throw new ArgumentException(
                $"Column name count ({columnNames.Count}) must match buffer column count ({buffer.ColumnCount}).",
                nameof(columnNames));
        }

        _buffer = buffer;
        Kind = kind;
        _columnNames = new string[columnNames.Count];
        _columnOrdinals = new Dictionary<string, int>(columnNames.Count, StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < columnNames.Count; i++)
        {
            string name = columnNames[i];
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException($"Column name at ordinal {i} cannot be null or whitespace.", nameof(columnNames));
            }

            if (!_columnOrdinals.TryAdd(name, i))
            {
                throw new ArgumentException($"Duplicate column name '{name}' in transition table.", nameof(columnNames));
            }

            _columnNames[i] = name;
        }
    }

    public string TableName => _buffer.TableName;

    public TransitionTableKind Kind { get; }

    public int ColumnCount => _columnNames.Length;

    public IReadOnlyList<string> ColumnNames => _columnNames;

    public int RowCount => GetRows().Count;

    public bool HasColumn(string columnName)
    {
        return !string.IsNullOrWhiteSpace(columnName) && _columnOrdinals.ContainsKey(columnName);
    }

    public int GetColumnOrdinal(string columnName)
    {
        if (string.IsNullOrWhiteSpace(columnName) || !_columnOrdinals.TryGetValue(columnName, out int ordinal))
        {
            throw new KeyNotFoundException($"Column '{columnName}' does not exist in transition table '{TableName}'.");
        }

        return ordinal;
    }

    public IReadOnlyList<TransitionTableRow> GetRows()
    {
        var rows = new List<TransitionTableRow>();
        foreach (RowTransitionEntry entry in _buffer.GetEntries())
        {
            object?[]? source = Kind == TransitionTableKind.OldTable ? entry.OldRow : entry.NewRow;
            if (source is null)
            {
                continue;
            }

            rows.Add(new TransitionTableRow(
                entry.SequenceNumber,
                entry.Operation,
                _columnNames,
                _columnOrdinals,
                (object?[])source.Clone(),
                entry.ChangedColumnIndexes));
        }

        return rows;
    }

    public IReadOnlyList<TransitionTableRow> Filter(Func<TransitionTableRow, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        return GetRows().Where(predicate).ToList();
    }

    public IReadOnlyList<IReadOnlyDictionary<string, object?>> Project(params string[] selectedColumns)
    {
        ArgumentNullException.ThrowIfNull(selectedColumns);
        if (selectedColumns.Length == 0)
        {
            throw new ArgumentException("At least one column must be specified for projection.", nameof(selectedColumns));
        }

        int[] ordinals = selectedColumns.Select(GetColumnOrdinal).ToArray();
        var projected = new List<IReadOnlyDictionary<string, object?>>();
        foreach (TransitionTableRow row in GetRows())
        {
            var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < selectedColumns.Length; i++)
            {
                dict[selectedColumns[i]] = row[ordinals[i]];
            }

            projected.Add(dict);
        }

        return projected;
    }

    public IReadOnlyList<object?> GetColumnValues(string columnName)
    {
        int ordinal = GetColumnOrdinal(columnName);
        return GetRows().Select(row => row[ordinal]).ToList();
    }

    public IReadOnlyDictionary<object, TransitionTableRow> BuildIndex(string keyColumnName)
    {
        int ordinal = GetColumnOrdinal(keyColumnName);
        var index = new Dictionary<object, TransitionTableRow>();
        foreach (TransitionTableRow row in GetRows())
        {
            object? key = row[ordinal];
            if (key is null)
            {
                throw new InvalidOperationException($"Cannot build unique index on column '{keyColumnName}' because a null value was encountered.");
            }

            if (!index.TryAdd(key, row))
            {
                throw new InvalidOperationException($"Duplicate key '{key}' encountered while building index on column '{keyColumnName}'.");
            }
        }

        return index;
    }

    public IReadOnlyDictionary<object, IReadOnlyList<TransitionTableRow>> BuildLookup(string keyColumnName)
    {
        int ordinal = GetColumnOrdinal(keyColumnName);
        var lookup = new Dictionary<object, List<TransitionTableRow>>();
        foreach (TransitionTableRow row in GetRows())
        {
            object? key = row[ordinal];
            if (key is null)
            {
                continue;
            }

            if (!lookup.TryGetValue(key, out List<TransitionTableRow>? bucket))
            {
                bucket = new List<TransitionTableRow>();
                lookup[key] = bucket;
            }

            bucket.Add(row);
        }

        return lookup.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<TransitionTableRow>)pair.Value);
    }

    public IReadOnlyList<TransitionTableRow> FindChangedRows(params string[] watchedColumns)
    {
        ArgumentNullException.ThrowIfNull(watchedColumns);
        if (watchedColumns.Length == 0)
        {
            throw new ArgumentException("At least one watched column must be specified.", nameof(watchedColumns));
        }

        var watchedOrdinals = new HashSet<int>(watchedColumns.Select(GetColumnOrdinal));
        var matches = new List<TransitionTableRow>();
        foreach (TransitionTableRow row in GetRows())
        {
            if (row.Operation == TriggerDmlOperation.Update && row.ChangedColumnIndexes.Any(watchedOrdinals.Contains))
            {
                matches.Add(row);
            }
        }

        return matches;
    }
}
