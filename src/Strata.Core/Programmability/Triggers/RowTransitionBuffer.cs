using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Programmability.Triggers;

public enum TriggerDmlOperation
{
    Insert,
    Update,
    Delete
}

public sealed record RowTransitionEntry(
    long SequenceNumber,
    TriggerDmlOperation Operation,
    object?[]? OldRow,
    object?[]? NewRow,
    IReadOnlyList<int> ChangedColumnIndexes);

public sealed record TransitionBufferSummary(
    string TableName,
    int TotalEntries,
    int InsertCount,
    int UpdateCount,
    int DeleteCount,
    IReadOnlyList<int> DistinctChangedColumns,
    bool IsFrozen);

public sealed class RowTransitionBuffer
{
    private readonly List<RowTransitionEntry> _entries = new();
    private long _nextSequence = 1;
    private int _insertCount;
    private int _updateCount;
    private int _deleteCount;
    private bool _isFrozen;

    public RowTransitionBuffer(string tableName, int columnCount, int maxBufferedRows = 100_000)
    {
        if (string.IsNullOrWhiteSpace(tableName))
        {
            throw new ArgumentException("Table name cannot be null or whitespace.", nameof(tableName));
        }

        if (columnCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(columnCount), "Column count must be greater than zero.");
        }

        if (maxBufferedRows <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBufferedRows), "Max buffered rows must be greater than zero.");
        }

        TableName = tableName;
        ColumnCount = columnCount;
        MaxBufferedRows = maxBufferedRows;
    }

    public string TableName { get; }

    public int ColumnCount { get; }

    public int MaxBufferedRows { get; }

    public int Count => _entries.Count;

    public int InsertCount => _insertCount;

    public int UpdateCount => _updateCount;

    public int DeleteCount => _deleteCount;

    public bool IsFrozen => _isFrozen;

    public RowTransitionEntry RecordInsert(IReadOnlyList<object?> newRow)
    {
        EnsureWritable();
        EnsureCapacity();

        object?[] clonedNew = CloneRow(newRow, nameof(newRow));
        int[] changedColumns = Enumerable.Range(0, ColumnCount).ToArray();
        var entry = new RowTransitionEntry(
            _nextSequence++,
            TriggerDmlOperation.Insert,
            OldRow: null,
            NewRow: clonedNew,
            ChangedColumnIndexes: changedColumns);

        _entries.Add(entry);
        _insertCount++;
        return entry;
    }

    public RowTransitionEntry RecordUpdate(IReadOnlyList<object?> oldRow, IReadOnlyList<object?> newRow)
    {
        EnsureWritable();
        EnsureCapacity();

        object?[] clonedOld = CloneRow(oldRow, nameof(oldRow));
        object?[] clonedNew = CloneRow(newRow, nameof(newRow));
        int[] changedColumns = ComputeChangedColumns(clonedOld, clonedNew);

        var entry = new RowTransitionEntry(
            _nextSequence++,
            TriggerDmlOperation.Update,
            OldRow: clonedOld,
            NewRow: clonedNew,
            ChangedColumnIndexes: changedColumns);

        _entries.Add(entry);
        _updateCount++;
        return entry;
    }

    public RowTransitionEntry RecordDelete(IReadOnlyList<object?> oldRow)
    {
        EnsureWritable();
        EnsureCapacity();

        object?[] clonedOld = CloneRow(oldRow, nameof(oldRow));
        int[] changedColumns = Enumerable.Range(0, ColumnCount).ToArray();
        var entry = new RowTransitionEntry(
            _nextSequence++,
            TriggerDmlOperation.Delete,
            OldRow: clonedOld,
            NewRow: null,
            ChangedColumnIndexes: changedColumns);

        _entries.Add(entry);
        _deleteCount++;
        return entry;
    }

    public void Freeze()
    {
        _isFrozen = true;
    }

    public IReadOnlyList<RowTransitionEntry> GetEntries()
    {
        return _entries.ToArray();
    }

    public IReadOnlyList<RowTransitionEntry> GetEntriesByOperation(TriggerDmlOperation operation)
    {
        var filtered = new List<RowTransitionEntry>();
        foreach (RowTransitionEntry entry in _entries)
        {
            if (entry.Operation == operation)
            {
                filtered.Add(entry);
            }
        }

        return filtered;
    }

    public IReadOnlyList<object?[]> GetOldRows()
    {
        var rows = new List<object?[]>();
        foreach (RowTransitionEntry entry in _entries)
        {
            if (entry.OldRow is not null)
            {
                rows.Add(CloneRow(entry.OldRow, nameof(entry.OldRow)));
            }
        }

        return rows;
    }

    public IReadOnlyList<object?[]> GetNewRows()
    {
        var rows = new List<object?[]>();
        foreach (RowTransitionEntry entry in _entries)
        {
            if (entry.NewRow is not null)
            {
                rows.Add(CloneRow(entry.NewRow, nameof(entry.NewRow)));
            }
        }

        return rows;
    }

    public TransitionBufferSummary BuildSummary()
    {
        var distinctChanged = new SortedSet<int>();
        foreach (RowTransitionEntry entry in _entries)
        {
            foreach (int columnIndex in entry.ChangedColumnIndexes)
            {
                distinctChanged.Add(columnIndex);
            }
        }

        return new TransitionBufferSummary(
            TableName,
            _entries.Count,
            _insertCount,
            _updateCount,
            _deleteCount,
            distinctChanged.ToArray(),
            _isFrozen);
    }

    public void Clear()
    {
        _entries.Clear();
        _nextSequence = 1;
        _insertCount = 0;
        _updateCount = 0;
        _deleteCount = 0;
        _isFrozen = false;
    }

    private void EnsureWritable()
    {
        if (_isFrozen)
        {
            throw new InvalidOperationException(
                $"Transition buffer for table '{TableName}' is frozen and cannot accept new entries.");
        }
    }

    private void EnsureCapacity()
    {
        if (_entries.Count >= MaxBufferedRows)
        {
            throw new InvalidOperationException(
                $"Transition buffer for table '{TableName}' exceeded maximum capacity of {MaxBufferedRows} rows.");
        }
    }

    private object?[] CloneRow(IReadOnlyList<object?> row, string paramName)
    {
        ArgumentNullException.ThrowIfNull(row, paramName);
        if (row.Count != ColumnCount)
        {
            throw new ArgumentException(
                $"Expected {ColumnCount} columns for table '{TableName}', but received {row.Count}.",
                paramName);
        }

        var clone = new object?[ColumnCount];
        for (int i = 0; i < ColumnCount; i++)
        {
            object? value = row[i];
            if (value is byte[] bytes)
            {
                var byteCopy = new byte[bytes.Length];
                System.Buffer.BlockCopy(bytes, 0, byteCopy, 0, bytes.Length);
                clone[i] = byteCopy;
            }
            else
            {
                clone[i] = value;
            }
        }

        return clone;
    }

    private int[] ComputeChangedColumns(object?[] oldRow, object?[] newRow)
    {
        var changed = new List<int>();
        for (int i = 0; i < ColumnCount; i++)
        {
            if (!ValuesEqual(oldRow[i], newRow[i]))
            {
                changed.Add(i);
            }
        }

        return changed.ToArray();
    }

    internal static bool ValuesEqual(object? left, object? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left is null || right is null)
        {
            return false;
        }

        if (left is byte[] leftBytes && right is byte[] rightBytes)
        {
            return leftBytes.AsSpan().SequenceEqual(rightBytes);
        }

        return Equals(left, right);
    }
}
