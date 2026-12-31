using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Execution.Pipeline;

public enum VectorColumnType
{
    Int64 = 0,
    Double = 1,
    String = 2,
    Boolean = 3
}

public sealed record VectorColumnSchema(string Name, VectorColumnType ColumnType);

public sealed record MaterializerStats(
    long ChunksIngested,
    long RowsIngested,
    long RowsMaterialized,
    long NullValuesMaterialized,
    int BufferedRows);

public sealed class VectorColumn
{
    private readonly long[]? _int64Values;
    private readonly double[]? _doubleValues;
    private readonly string?[]? _stringValues;
    private readonly bool[]? _boolValues;
    private readonly bool[] _nullMask;

    private VectorColumn(
        string name,
        VectorColumnType columnType,
        int rowCount,
        bool[] nullMask,
        long[]? int64Values = null,
        double[]? doubleValues = null,
        string?[]? stringValues = null,
        bool[]? boolValues = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfNegative(rowCount);

        Name = name;
        ColumnType = columnType;
        RowCount = rowCount;
        _nullMask = nullMask;
        _int64Values = int64Values;
        _doubleValues = doubleValues;
        _stringValues = stringValues;
        _boolValues = boolValues;
    }

    public string Name { get; }

    public VectorColumnType ColumnType { get; }

    public int RowCount { get; }

    public int NullCount => _nullMask.Count(static isNull => isNull);

    public static VectorColumn FromInt64(string name, long?[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var data = new long[values.Length];
        var nulls = new bool[values.Length];
        for (int i = 0; i < values.Length; i++)
        {
            if (values[i].HasValue)
            {
                data[i] = values[i]!.Value;
            }
            else
            {
                nulls[i] = true;
            }
        }

        return new VectorColumn(name, VectorColumnType.Int64, values.Length, nulls, int64Values: data);
    }

    public static VectorColumn FromDouble(string name, double?[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var data = new double[values.Length];
        var nulls = new bool[values.Length];
        for (int i = 0; i < values.Length; i++)
        {
            if (values[i].HasValue)
            {
                data[i] = values[i]!.Value;
            }
            else
            {
                nulls[i] = true;
            }
        }

        return new VectorColumn(name, VectorColumnType.Double, values.Length, nulls, doubleValues: data);
    }

    public static VectorColumn FromString(string name, string?[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var data = new string?[values.Length];
        var nulls = new bool[values.Length];
        for (int i = 0; i < values.Length; i++)
        {
            if (values[i] is null)
            {
                nulls[i] = true;
            }
            else
            {
                data[i] = values[i];
            }
        }

        return new VectorColumn(name, VectorColumnType.String, values.Length, nulls, stringValues: data);
    }

    public static VectorColumn FromBoolean(string name, bool?[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var data = new bool[values.Length];
        var nulls = new bool[values.Length];
        for (int i = 0; i < values.Length; i++)
        {
            if (values[i].HasValue)
            {
                data[i] = values[i]!.Value;
            }
            else
            {
                nulls[i] = true;
            }
        }

        return new VectorColumn(name, VectorColumnType.Boolean, values.Length, nulls, boolValues: data);
    }

    public bool IsNull(int rowIndex)
    {
        ValidateIndex(rowIndex);
        return _nullMask[rowIndex];
    }

    public object? GetValue(int rowIndex)
    {
        ValidateIndex(rowIndex);
        if (_nullMask[rowIndex])
        {
            return null;
        }

        return ColumnType switch
        {
            VectorColumnType.Int64 => _int64Values![rowIndex],
            VectorColumnType.Double => _doubleValues![rowIndex],
            VectorColumnType.String => _stringValues![rowIndex],
            VectorColumnType.Boolean => _boolValues![rowIndex],
            _ => throw new InvalidOperationException($"Unsupported column type '{ColumnType}'.")
        };
    }

    internal VectorColumn SliceAndCompact(IReadOnlyList<(VectorColumn Source, int RowIndex)> entries)
    {
        int count = entries.Count;
        var nulls = new bool[count];

        return ColumnType switch
        {
            VectorColumnType.Int64 => BuildInt64(Name, entries, nulls),
            VectorColumnType.Double => BuildDouble(Name, entries, nulls),
            VectorColumnType.String => BuildString(Name, entries, nulls),
            VectorColumnType.Boolean => BuildBoolean(Name, entries, nulls),
            _ => throw new InvalidOperationException($"Unsupported column type '{ColumnType}'.")
        };
    }

    private static VectorColumn BuildInt64(string name, IReadOnlyList<(VectorColumn Source, int RowIndex)> entries, bool[] nulls)
    {
        var data = new long[entries.Count];
        for (int i = 0; i < entries.Count; i++)
        {
            (VectorColumn source, int idx) = entries[i];
            if (source._nullMask[idx])
            {
                nulls[i] = true;
            }
            else
            {
                data[i] = source._int64Values![idx];
            }
        }

        return new VectorColumn(name, VectorColumnType.Int64, entries.Count, nulls, int64Values: data);
    }

    private static VectorColumn BuildDouble(string name, IReadOnlyList<(VectorColumn Source, int RowIndex)> entries, bool[] nulls)
    {
        var data = new double[entries.Count];
        for (int i = 0; i < entries.Count; i++)
        {
            (VectorColumn source, int idx) = entries[i];
            if (source._nullMask[idx])
            {
                nulls[i] = true;
            }
            else
            {
                data[i] = source._doubleValues![idx];
            }
        }

        return new VectorColumn(name, VectorColumnType.Double, entries.Count, nulls, doubleValues: data);
    }

    private static VectorColumn BuildString(string name, IReadOnlyList<(VectorColumn Source, int RowIndex)> entries, bool[] nulls)
    {
        var data = new string?[entries.Count];
        for (int i = 0; i < entries.Count; i++)
        {
            (VectorColumn source, int idx) = entries[i];
            if (source._nullMask[idx])
            {
                nulls[i] = true;
            }
            else
            {
                data[i] = source._stringValues![idx];
            }
        }

        return new VectorColumn(name, VectorColumnType.String, entries.Count, nulls, stringValues: data);
    }

    private static VectorColumn BuildBoolean(string name, IReadOnlyList<(VectorColumn Source, int RowIndex)> entries, bool[] nulls)
    {
        var data = new bool[entries.Count];
        for (int i = 0; i < entries.Count; i++)
        {
            (VectorColumn source, int idx) = entries[i];
            if (source._nullMask[idx])
            {
                nulls[i] = true;
            }
            else
            {
                data[i] = source._boolValues![idx];
            }
        }

        return new VectorColumn(name, VectorColumnType.Boolean, entries.Count, nulls, boolValues: data);
    }

    private void ValidateIndex(int rowIndex)
    {
        if (rowIndex < 0 || rowIndex >= RowCount)
        {
            throw new ArgumentOutOfRangeException(nameof(rowIndex), $"Row index {rowIndex} is out of range [0, {RowCount}).");
        }
    }
}

public sealed class VectorChunk
{
    public VectorChunk(IReadOnlyList<VectorColumn> columns)
    {
        ArgumentNullException.ThrowIfNull(columns);
        if (columns.Count == 0)
        {
            throw new ArgumentException("VectorChunk must contain at least one column.", nameof(columns));
        }

        int expectedRows = columns[0].RowCount;
        for (int i = 1; i < columns.Count; i++)
        {
            if (columns[i].RowCount != expectedRows)
            {
                throw new ArgumentException(
                    $"Column '{columns[i].Name}' has {columns[i].RowCount} rows, expected {expectedRows}.",
                    nameof(columns));
            }
        }

        Columns = columns.ToArray();
        RowCount = expectedRows;
    }

    public IReadOnlyList<VectorColumn> Columns { get; }

    public int RowCount { get; }

    public int ColumnCount => Columns.Count;

    public VectorColumn GetColumn(int index) => Columns[index];

    public long TotalNullCount => Columns.Sum(static c => (long)c.NullCount);
}

public sealed class VectorChunkMaterializer
{
    private readonly VectorColumnSchema[] _schema;
    private readonly Queue<(VectorChunk Chunk, int Offset)> _buffer = new();

    private long _chunksIngested;
    private long _rowsIngested;
    private long _rowsMaterialized;
    private long _nullValuesMaterialized;
    private int _bufferedRows;

    public VectorChunkMaterializer(IReadOnlyList<VectorColumnSchema> schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        if (schema.Count == 0)
        {
            throw new ArgumentException("Materializer schema must contain at least one column.", nameof(schema));
        }

        _schema = schema.ToArray();
    }

    public IReadOnlyList<VectorColumnSchema> Schema => _schema;

    public int BufferedRows => _bufferedRows;

    public void AppendChunk(VectorChunk chunk)
    {
        ArgumentNullException.ThrowIfNull(chunk);
        ValidateSchema(chunk);

        if (chunk.RowCount == 0)
        {
            return;
        }

        _buffer.Enqueue((chunk, 0));
        _chunksIngested++;
        _rowsIngested += chunk.RowCount;
        _bufferedRows += chunk.RowCount;
    }

    public VectorChunk? FlushNext(int maxRows)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRows, 1);

        if (_bufferedRows == 0)
        {
            return null;
        }

        int targetRows = Math.Min(maxRows, _bufferedRows);
        var perColumn = new List<(VectorColumn Source, int RowIndex)>[_schema.Length];
        for (int c = 0; c < _schema.Length; c++)
        {
            perColumn[c] = new List<(VectorColumn, int)>(targetRows);
        }

        int remaining = targetRows;
        while (remaining > 0 && _buffer.Count > 0)
        {
            (VectorChunk chunk, int offset) = _buffer.Dequeue();
            int available = chunk.RowCount - offset;
            int take = Math.Min(remaining, available);

            for (int r = 0; r < take; r++)
            {
                int rowIndex = offset + r;
                for (int c = 0; c < _schema.Length; c++)
                {
                    perColumn[c].Add((chunk.Columns[c], rowIndex));
                }
            }

            remaining -= take;
            int newOffset = offset + take;
            if (newOffset < chunk.RowCount)
            {
                var rest = new Queue<(VectorChunk Chunk, int Offset)>(_buffer.Count + 1);
                rest.Enqueue((chunk, newOffset));
                while (_buffer.Count > 0)
                {
                    rest.Enqueue(_buffer.Dequeue());
                }

                while (rest.Count > 0)
                {
                    _buffer.Enqueue(rest.Dequeue());
                }
            }
        }

        var materializedColumns = new VectorColumn[_schema.Length];
        long nulls = 0;
        for (int c = 0; c < _schema.Length; c++)
        {
            materializedColumns[c] = perColumn[c][0].Source.SliceAndCompact(perColumn[c]);
            nulls += materializedColumns[c].NullCount;
        }

        _bufferedRows -= targetRows;
        _rowsMaterialized += targetRows;
        _nullValuesMaterialized += nulls;
        return new VectorChunk(materializedColumns);
    }

    public IReadOnlyList<VectorChunk> FlushAll(int maxRowsPerChunk)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRowsPerChunk, 1);

        var chunks = new List<VectorChunk>();
        while (_bufferedRows > 0)
        {
            VectorChunk? next = FlushNext(maxRowsPerChunk);
            if (next is not null)
            {
                chunks.Add(next);
            }
        }

        return chunks;
    }

    public static VectorChunk Filter(VectorChunk chunk, IReadOnlyList<int> selectionIndices)
    {
        ArgumentNullException.ThrowIfNull(chunk);
        ArgumentNullException.ThrowIfNull(selectionIndices);

        var columns = new VectorColumn[chunk.ColumnCount];
        for (int c = 0; c < chunk.ColumnCount; c++)
        {
            VectorColumn source = chunk.Columns[c];
            var entries = new List<(VectorColumn Source, int RowIndex)>(selectionIndices.Count);
            for (int i = 0; i < selectionIndices.Count; i++)
            {
                int idx = selectionIndices[i];
                if (idx < 0 || idx >= chunk.RowCount)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(selectionIndices),
                        $"Selection index {idx} is out of range [0, {chunk.RowCount}).");
                }

                entries.Add((source, idx));
            }

            columns[c] = source.SliceAndCompact(entries);
        }

        return new VectorChunk(columns);
    }

    public MaterializerStats GetStats()
    {
        return new MaterializerStats(
            _chunksIngested,
            _rowsIngested,
            _rowsMaterialized,
            _nullValuesMaterialized,
            _bufferedRows);
    }

    private void ValidateSchema(VectorChunk chunk)
    {
        if (chunk.ColumnCount != _schema.Length)
        {
            throw new ArgumentException(
                $"Chunk has {chunk.ColumnCount} columns, expected {_schema.Length}.",
                nameof(chunk));
        }

        for (int i = 0; i < _schema.Length; i++)
        {
            VectorColumn col = chunk.Columns[i];
            VectorColumnSchema expected = _schema[i];
            if (!string.Equals(col.Name, expected.Name, StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    $"Column {i} name '{col.Name}' does not match expected '{expected.Name}'.",
                    nameof(chunk));
            }

            if (col.ColumnType != expected.ColumnType)
            {
                throw new ArgumentException(
                    $"Column '{col.Name}' type '{col.ColumnType}' does not match expected '{expected.ColumnType}'.",
                    nameof(chunk));
            }
        }
    }
}
