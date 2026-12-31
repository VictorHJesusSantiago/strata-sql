using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Programmability.Procedures;

public enum CursorScrollMode
{
    ForwardOnly,
    Scrollable
}

public enum CursorState
{
    Declared,
    Open,
    Closed,
    Deallocated
}

public enum CursorFetchDirection
{
    Next,
    Prior,
    First,
    Last,
    Absolute,
    Relative
}

public sealed record CursorRow(
    int RowIndex,
    IReadOnlyDictionary<string, object?> Values);

public sealed class CursorFetchIterator
{
    private readonly List<CursorRow> _rows = new();
    private readonly List<string> _columns;
    private int _position = -1;

    public CursorFetchIterator(
        string name,
        CursorScrollMode scrollMode,
        IEnumerable<string> columns)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Cursor name cannot be null or whitespace.", nameof(name));
        }

        ArgumentNullException.ThrowIfNull(columns);
        _columns = columns.ToList();
        if (_columns.Count == 0 || _columns.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException("Cursor must define at least one non-empty column name.", nameof(columns));
        }

        Name = name;
        ScrollMode = scrollMode;
        State = CursorState.Declared;
        FetchStatus = -1;
    }

    public string Name { get; }

    public CursorScrollMode ScrollMode { get; }

    public CursorState State { get; private set; }

    public IReadOnlyList<string> Columns => _columns;

    public int RowCount => _rows.Count;

    public int CurrentRowIndex => _position;

    public int FetchStatus { get; private set; }

    public CursorRow? CurrentRow =>
        State == CursorState.Open && _position >= 0 && _position < _rows.Count
            ? _rows[_position]
            : null;

    public void Open(IEnumerable<IReadOnlyDictionary<string, object?>> sourceRows)
    {
        ArgumentNullException.ThrowIfNull(sourceRows);
        if (State == CursorState.Deallocated)
        {
            throw new InvalidOperationException($"Cursor '{Name}' has been deallocated and cannot be reopened.");
        }

        if (State == CursorState.Open)
        {
            throw new InvalidOperationException($"Cursor '{Name}' is already open.");
        }

        _rows.Clear();
        int index = 0;
        foreach (IReadOnlyDictionary<string, object?> row in sourceRows)
        {
            var copy = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (string column in _columns)
            {
                copy[column] = row.TryGetValue(column, out object? value) ? value : null;
            }

            _rows.Add(new CursorRow(index++, copy));
        }

        _position = -1;
        FetchStatus = -1;
        State = CursorState.Open;
    }

    public CursorRow? Fetch(CursorFetchDirection direction = CursorFetchDirection.Next, int offset = 0)
    {
        EnsureOpen();
        if (ScrollMode == CursorScrollMode.ForwardOnly)
        {
            if (direction != CursorFetchDirection.Next
                && !(direction == CursorFetchDirection.Relative && offset >= 0))
            {
                throw new InvalidOperationException(
                    $"Cursor '{Name}' is forward-only and does not support {direction} (offset {offset}).");
            }
        }

        if (_rows.Count == 0)
        {
            _position = -1;
            FetchStatus = -1;
            return null;
        }

        int targetIndex = direction switch
        {
            CursorFetchDirection.Next => _position + 1,
            CursorFetchDirection.Prior => _position - 1,
            CursorFetchDirection.First => 0,
            CursorFetchDirection.Last => _rows.Count - 1,
            CursorFetchDirection.Absolute => offset - 1,
            CursorFetchDirection.Relative => _position + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(direction), direction, "Unsupported fetch direction.")
        };

        if (targetIndex < 0 || targetIndex >= _rows.Count)
        {
            _position = targetIndex < 0 ? -1 : _rows.Count;
            FetchStatus = -1;
            return null;
        }

        _position = targetIndex;
        FetchStatus = 0;
        return _rows[_position];
    }

    public IReadOnlyList<CursorRow> FetchBatch(int count)
    {
        EnsureOpen();
        if (count <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(count), "Batch size must be positive.");
        }

        var batch = new List<CursorRow>(Math.Min(count, Math.Max(0, _rows.Count)));
        for (int i = 0; i < count; i++)
        {
            CursorRow? row = Fetch(CursorFetchDirection.Next);
            if (row is null)
            {
                break;
            }

            batch.Add(row);
        }

        return batch;
    }

    public object? ReadColumn(string columnName)
    {
        EnsureOpen();
        if (string.IsNullOrWhiteSpace(columnName))
        {
            throw new ArgumentException("Column name cannot be null or whitespace.", nameof(columnName));
        }

        CursorRow current = CurrentRow
            ?? throw new InvalidOperationException($"Cursor '{Name}' is not positioned on a valid row.");

        if (!current.Values.TryGetValue(columnName, out object? value))
        {
            throw new KeyNotFoundException($"Column '{columnName}' does not exist in cursor '{Name}'.");
        }

        return value;
    }

    public void MapCurrentRow(
        IDictionary<string, object?> targetVariables,
        IReadOnlyList<string> variableNames)
    {
        EnsureOpen();
        ArgumentNullException.ThrowIfNull(targetVariables);
        ArgumentNullException.ThrowIfNull(variableNames);

        if (variableNames.Count != _columns.Count)
        {
            throw new ArgumentException(
                $"Variable count ({variableNames.Count}) must match cursor column count ({_columns.Count}).",
                nameof(variableNames));
        }

        CursorRow current = CurrentRow
            ?? throw new InvalidOperationException($"Cursor '{Name}' is not positioned on a valid row.");

        for (int i = 0; i < _columns.Count; i++)
        {
            targetVariables[variableNames[i]] = current.Values[_columns[i]];
        }
    }

    public void Reset()
    {
        EnsureOpen();
        _position = -1;
        FetchStatus = -1;
    }

    public void Close()
    {
        if (State == CursorState.Deallocated)
        {
            throw new InvalidOperationException($"Cursor '{Name}' has already been deallocated.");
        }

        if (State != CursorState.Open)
        {
            throw new InvalidOperationException($"Cursor '{Name}' is not currently open.");
        }

        _position = -1;
        FetchStatus = -1;
        State = CursorState.Closed;
    }

    public void Deallocate()
    {
        if (State == CursorState.Deallocated)
        {
            throw new InvalidOperationException($"Cursor '{Name}' has already been deallocated.");
        }

        _rows.Clear();
        _position = -1;
        FetchStatus = -2;
        State = CursorState.Deallocated;
    }

    private void EnsureOpen()
    {
        if (State != CursorState.Open)
        {
            throw new InvalidOperationException($"Cursor '{Name}' must be open for this operation (state: {State}).");
        }
    }
}
