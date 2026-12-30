using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Columnar.Blocks;

public enum RowOrderMode : byte
{
    PreserveSelectionOrder = 1,
    SortByRowId = 2
}

public sealed class MaterializedTupleBatch
{
    private readonly Dictionary<int, int> _columnIndexById;
    private readonly int[] _columnIds;
    private readonly string[] _columnNames;
    private readonly ColumnValueType[] _columnTypes;
    private readonly int[] _rowIds;
    private readonly Array[] _columns;

    internal MaterializedTupleBatch(
        int[] columnIds,
        string[] columnNames,
        ColumnValueType[] columnTypes,
        int[] rowIds,
        Array[] columns)
    {
        _columnIds = columnIds;
        _columnNames = columnNames;
        _columnTypes = columnTypes;
        _rowIds = rowIds;
        _columns = columns;
        _columnIndexById = new Dictionary<int, int>(columnIds.Length);
        for (int i = 0; i < columnIds.Length; i++)
        {
            _columnIndexById[columnIds[i]] = i;
        }
    }

    public int RowCount => _rowIds.Length;
    public int ColumnCount => _columnIds.Length;
    public IReadOnlyList<int> RowIds => _rowIds;
    public IReadOnlyList<int> ColumnIds => _columnIds;
    public IReadOnlyList<string> ColumnNames => _columnNames;

    public int? GetInt32(int columnId, int rowIndex)
    {
        int colIdx = ResolveColumn(columnId, ColumnValueType.Int32);
        ValidateRowIndex(rowIndex);
        return ((int?[])_columns[colIdx])[rowIndex];
    }

    public long? GetInt64(int columnId, int rowIndex)
    {
        int colIdx = ResolveColumn(columnId, ColumnValueType.Int64);
        ValidateRowIndex(rowIndex);
        return ((long?[])_columns[colIdx])[rowIndex];
    }

    public double? GetDouble(int columnId, int rowIndex)
    {
        int colIdx = ResolveColumn(columnId, ColumnValueType.Float64);
        ValidateRowIndex(rowIndex);
        return ((double?[])_columns[colIdx])[rowIndex];
    }

    public string? GetString(int columnId, int rowIndex)
    {
        int colIdx = ResolveColumn(columnId, ColumnValueType.Utf8String);
        ValidateRowIndex(rowIndex);
        return ((string?[])_columns[colIdx])[rowIndex];
    }

    public bool IsNull(int columnId, int rowIndex)
    {
        if (!_columnIndexById.TryGetValue(columnId, out int colIdx))
        {
            throw new KeyNotFoundException($"Column ID {columnId} is not present in this tuple batch.");
        }

        ValidateRowIndex(rowIndex);
        return _columns[colIdx].GetValue(rowIndex) is null;
    }

    public IReadOnlyDictionary<string, object?> MaterializeRow(int rowIndex)
    {
        ValidateRowIndex(rowIndex);
        var row = new Dictionary<string, object?>(_columnNames.Length, StringComparer.Ordinal);
        for (int i = 0; i < _columnNames.Length; i++)
        {
            row[_columnNames[i]] = _columns[i].GetValue(rowIndex);
        }

        return row;
    }

    public MaterializedTupleBatch ProjectSubset(IReadOnlyList<int> subsetColumnIds)
    {
        ArgumentNullException.ThrowIfNull(subsetColumnIds);
        if (subsetColumnIds.Count == 0)
        {
            throw new ArgumentException("Projected column subset cannot be empty.", nameof(subsetColumnIds));
        }

        int[] newIds = new int[subsetColumnIds.Count];
        string[] newNames = new string[subsetColumnIds.Count];
        ColumnValueType[] newTypes = new ColumnValueType[subsetColumnIds.Count];
        Array[] newColumns = new Array[subsetColumnIds.Count];

        for (int i = 0; i < subsetColumnIds.Count; i++)
        {
            int cid = subsetColumnIds[i];
            if (!_columnIndexById.TryGetValue(cid, out int srcIdx))
            {
                throw new KeyNotFoundException($"Column ID {cid} is not present in this batch.");
            }

            newIds[i] = _columnIds[srcIdx];
            newNames[i] = _columnNames[srcIdx];
            newTypes[i] = _columnTypes[srcIdx];
            newColumns[i] = _columns[srcIdx];
        }

        return new MaterializedTupleBatch(newIds, newNames, newTypes, (int[])_rowIds.Clone(), newColumns);
    }

    private int ResolveColumn(int columnId, ColumnValueType expected)
    {
        if (!_columnIndexById.TryGetValue(columnId, out int idx))
        {
            throw new KeyNotFoundException($"Column ID {columnId} is not present in this tuple batch.");
        }

        if (_columnTypes[idx] != expected)
        {
            throw new InvalidOperationException($"Column {columnId} has type {_columnTypes[idx]}, expected {expected}.");
        }

        return idx;
    }

    private void ValidateRowIndex(int rowIndex)
    {
        if (rowIndex < 0 || rowIndex >= _rowIds.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(rowIndex), $"Row index {rowIndex} is out of bounds [0, {_rowIds.Length}).");
        }
    }
}

public sealed class LateTupleReconstructor
{
    private readonly ColumnChunkReader _reader = new();
    private readonly Dictionary<int, RegisteredColumn> _columns = new();

    public void RegisterColumn(int columnId, string columnName, ReadOnlyMemory<byte> segmentBytes)
    {
        if (columnId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(columnId), "Column ID must be non-negative.");
        }

        if (string.IsNullOrWhiteSpace(columnName))
        {
            throw new ArgumentException("Column name cannot be null or whitespace.", nameof(columnName));
        }

        if (_columns.ContainsKey(columnId))
        {
            throw new InvalidOperationException($"Column ID {columnId} is already registered.");
        }

        ColumnSegmentHeader header = _reader.ReadHeader(segmentBytes.Span);
        if (header.ColumnId != columnId)
        {
            throw new ArgumentException(
                $"Segment column ID {header.ColumnId} does not match registered column ID {columnId}.",
                nameof(segmentBytes));
        }

        _columns[columnId] = new RegisteredColumn(columnId, columnName, header.ValueType, header.RowCount, segmentBytes);
    }

    public MaterializedTupleBatch Reconstruct(
        ReadOnlySpan<int> selectedRowIds,
        IReadOnlyList<int> projectedColumnIds,
        RowOrderMode orderMode = RowOrderMode.PreserveSelectionOrder)
    {
        ArgumentNullException.ThrowIfNull(projectedColumnIds);
        if (projectedColumnIds.Count == 0)
        {
            throw new ArgumentException("At least one projected column ID must be specified.", nameof(projectedColumnIds));
        }

        var uniqueCols = new HashSet<int>();
        var selectedColumns = new RegisteredColumn[projectedColumnIds.Count];
        for (int i = 0; i < projectedColumnIds.Count; i++)
        {
            int colId = projectedColumnIds[i];
            if (!uniqueCols.Add(colId))
            {
                throw new ArgumentException($"Duplicate projected column ID: {colId}.", nameof(projectedColumnIds));
            }

            if (!_columns.TryGetValue(colId, out RegisteredColumn? col))
            {
                throw new KeyNotFoundException($"Projected column ID {colId} has not been registered.");
            }

            selectedColumns[i] = col;
        }

        int[] rowIds = orderMode == RowOrderMode.SortByRowId
            ? selectedRowIds.ToArray().OrderBy(id => id).ToArray()
            : selectedRowIds.ToArray();

        int[] colIds = new int[selectedColumns.Length];
        string[] colNames = new string[selectedColumns.Length];
        ColumnValueType[] colTypes = new ColumnValueType[selectedColumns.Length];
        Array[] decodedColumns = new Array[selectedColumns.Length];

        for (int i = 0; i < selectedColumns.Length; i++)
        {
            RegisteredColumn col = selectedColumns[i];
            colIds[i] = col.ColumnId;
            colNames[i] = col.ColumnName;
            colTypes[i] = col.ValueType;

            decodedColumns[i] = col.ValueType switch
            {
                ColumnValueType.Int32 => _reader.ReadInt32AtPositions(col.SegmentBytes.Span, rowIds),
                ColumnValueType.Int64 => _reader.ReadInt64AtPositions(col.SegmentBytes.Span, rowIds),
                ColumnValueType.Float64 => _reader.ReadDoubleAtPositions(col.SegmentBytes.Span, rowIds),
                ColumnValueType.Utf8String => _reader.ReadStringAtPositions(col.SegmentBytes.Span, rowIds),
                _ => throw new NotSupportedException($"Unsupported column value type: {col.ValueType}.")
            };
        }

        return new MaterializedTupleBatch(colIds, colNames, colTypes, rowIds, decodedColumns);
    }

    private sealed record RegisteredColumn(
        int ColumnId,
        string ColumnName,
        ColumnValueType ValueType,
        int RowCount,
        ReadOnlyMemory<byte> SegmentBytes);
}
