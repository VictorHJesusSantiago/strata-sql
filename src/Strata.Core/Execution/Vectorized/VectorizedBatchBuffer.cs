using System;
using System.Collections.Generic;

namespace Strata.Core.Execution.Vectorized
{
    public enum VectorColumnType
    {
        Int64,
        Float64,
        String,
        Boolean
    }

    public sealed class VectorColumn
    {
        private readonly long[]? _int64Values;
        private readonly double[]? _float64Values;
        private readonly string?[]? _stringValues;
        private readonly bool[]? _boolValues;
        private readonly bool[] _nullMask;

        public string Name { get; }
        public VectorColumnType Type { get; }
        public int Capacity { get; }

        public VectorColumn(string name, VectorColumnType type, int capacity)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException("Column name cannot be null or whitespace.", nameof(name));
            }

            if (capacity <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(capacity), "Column capacity must be positive.");
            }

            Name = name;
            Type = type;
            Capacity = capacity;
            _nullMask = new bool[capacity];

            switch (type)
            {
                case VectorColumnType.Int64:
                    _int64Values = new long[capacity];
                    break;
                case VectorColumnType.Float64:
                    _float64Values = new double[capacity];
                    break;
                case VectorColumnType.String:
                    _stringValues = new string?[capacity];
                    break;
                case VectorColumnType.Boolean:
                    _boolValues = new bool[capacity];
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(type), "Unsupported column type.");
            }
        }

        public bool IsNull(int rowIndex)
        {
            ValidateIndex(rowIndex);
            return _nullMask[rowIndex];
        }

        public void SetNull(int rowIndex)
        {
            ValidateIndex(rowIndex);
            _nullMask[rowIndex] = true;
            if (_stringValues is not null)
            {
                _stringValues[rowIndex] = null;
            }
        }

        public void SetInt64(int rowIndex, long value)
        {
            EnsureType(VectorColumnType.Int64);
            ValidateIndex(rowIndex);
            _int64Values![rowIndex] = value;
            _nullMask[rowIndex] = false;
        }

        public long GetInt64(int rowIndex)
        {
            EnsureType(VectorColumnType.Int64);
            ValidateIndex(rowIndex);
            return _int64Values![rowIndex];
        }

        public void SetFloat64(int rowIndex, double value)
        {
            EnsureType(VectorColumnType.Float64);
            ValidateIndex(rowIndex);
            _float64Values![rowIndex] = value;
            _nullMask[rowIndex] = false;
        }

        public double GetFloat64(int rowIndex)
        {
            EnsureType(VectorColumnType.Float64);
            ValidateIndex(rowIndex);
            return _float64Values![rowIndex];
        }

        public void SetString(int rowIndex, string? value)
        {
            EnsureType(VectorColumnType.String);
            ValidateIndex(rowIndex);
            _stringValues![rowIndex] = value;
            _nullMask[rowIndex] = value is null;
        }

        public string? GetString(int rowIndex)
        {
            EnsureType(VectorColumnType.String);
            ValidateIndex(rowIndex);
            return _nullMask[rowIndex] ? null : _stringValues![rowIndex];
        }

        public void SetBoolean(int rowIndex, bool value)
        {
            EnsureType(VectorColumnType.Boolean);
            ValidateIndex(rowIndex);
            _boolValues![rowIndex] = value;
            _nullMask[rowIndex] = false;
        }

        public bool GetBoolean(int rowIndex)
        {
            EnsureType(VectorColumnType.Boolean);
            ValidateIndex(rowIndex);
            return _boolValues![rowIndex];
        }

        internal ReadOnlySpan<long> Int64Span(int length) => _int64Values!.AsSpan(0, length);
        internal ReadOnlySpan<double> Float64Span(int length) => _float64Values!.AsSpan(0, length);
        internal ReadOnlySpan<string?> StringSpan(int length) => _stringValues!.AsSpan(0, length);
        internal ReadOnlySpan<bool> BooleanSpan(int length) => _boolValues!.AsSpan(0, length);
        internal ReadOnlySpan<bool> NullSpan(int length) => _nullMask.AsSpan(0, length);

        internal void CompactByIndices(ReadOnlySpan<int> indices)
        {
            for (int dst = 0; dst < indices.Length; dst++)
            {
                int src = indices[dst];
                _nullMask[dst] = _nullMask[src];
                switch (Type)
                {
                    case VectorColumnType.Int64:
                        _int64Values![dst] = _int64Values[src];
                        break;
                    case VectorColumnType.Float64:
                        _float64Values![dst] = _float64Values[src];
                        break;
                    case VectorColumnType.String:
                        _stringValues![dst] = _stringValues[src];
                        break;
                    case VectorColumnType.Boolean:
                        _boolValues![dst] = _boolValues[src];
                        break;
                }
            }

            if (_stringValues is not null && indices.Length < Capacity)
            {
                Array.Clear(_stringValues, indices.Length, Capacity - indices.Length);
            }
        }

        internal void Reset()
        {
            Array.Clear(_nullMask);
            if (_stringValues is not null)
            {
                Array.Clear(_stringValues);
            }
        }

        internal long EstimateMemoryBytes(int rowCount)
        {
            int count = Math.Clamp(rowCount, 0, Capacity);
            long bytes = count;
            switch (Type)
            {
                case VectorColumnType.Int64:
                case VectorColumnType.Float64:
                    bytes += (long)count * 8L;
                    break;
                case VectorColumnType.Boolean:
                    bytes += count;
                    break;
                case VectorColumnType.String:
                    for (int i = 0; i < count; i++)
                    {
                        string? s = _stringValues![i];
                        bytes += s is null ? 8L : 24L + (s.Length * 2L);
                    }
                    break;
            }
            return bytes;
        }

        private void EnsureType(VectorColumnType expected)
        {
            if (Type != expected)
            {
                throw new InvalidOperationException($"Column '{Name}' has type {Type}, not {expected}.");
            }
        }

        private void ValidateIndex(int rowIndex)
        {
            if ((uint)rowIndex >= (uint)Capacity)
            {
                throw new ArgumentOutOfRangeException(nameof(rowIndex), $"Row index {rowIndex} is out of bounds for capacity {Capacity}.");
            }
        }
    }

    public sealed class VectorizedBatchBuffer
    {
        private readonly List<VectorColumn> _columns = new();
        private readonly Dictionary<string, VectorColumn> _columnMap = new(StringComparer.OrdinalIgnoreCase);
        private int[]? _selectionVector;
        private int _selectionCount;

        public int Capacity { get; }
        public int RowCount { get; private set; }
        public IReadOnlyList<VectorColumn> Columns => _columns;
        public bool HasSelection => _selectionVector is not null;
        public int ActiveRowCount => _selectionVector is not null ? _selectionCount : RowCount;

        public VectorizedBatchBuffer(int capacity)
        {
            if (capacity <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(capacity), "Batch capacity must be positive.");
            }

            Capacity = capacity;
        }

        public VectorColumn AddColumn(string name, VectorColumnType type)
        {
            if (_columnMap.ContainsKey(name))
            {
                throw new ArgumentException($"Column '{name}' already exists in batch.", nameof(name));
            }

            var column = new VectorColumn(name, type, Capacity);
            _columns.Add(column);
            _columnMap[column.Name] = column;
            return column;
        }

        public bool ContainsColumn(string name) => _columnMap.ContainsKey(name);

        public VectorColumn GetColumn(string name)
        {
            if (!_columnMap.TryGetValue(name, out VectorColumn? column))
            {
                throw new KeyNotFoundException($"Column '{name}' was not found in batch.");
            }

            return column;
        }

        public void SetRowCount(int rowCount)
        {
            if ((uint)rowCount > (uint)Capacity)
            {
                throw new ArgumentOutOfRangeException(nameof(rowCount), $"Row count {rowCount} exceeds capacity {Capacity}.");
            }

            RowCount = rowCount;
            ClearSelection();
        }

        public int AllocateRow()
        {
            if (RowCount >= Capacity)
            {
                throw new InvalidOperationException("Batch buffer is full.");
            }

            return RowCount++;
        }

        public void ApplySelection(ReadOnlySpan<int> indices)
        {
            if (indices.Length > RowCount)
            {
                throw new ArgumentException("Selection length cannot exceed current row count.", nameof(indices));
            }

            _selectionVector ??= new int[Capacity];
            for (int i = 0; i < indices.Length; i++)
            {
                int row = indices[i];
                if ((uint)row >= (uint)RowCount)
                {
                    throw new ArgumentOutOfRangeException(nameof(indices), $"Selection index {row} is out of bounds for row count {RowCount}.");
                }

                _selectionVector[i] = row;
            }

            _selectionCount = indices.Length;
        }

        public ReadOnlySpan<int> GetSelectionSpan()
        {
            return _selectionVector is null ? ReadOnlySpan<int>.Empty : _selectionVector.AsSpan(0, _selectionCount);
        }

        public void ClearSelection()
        {
            _selectionVector = null;
            _selectionCount = 0;
        }

        public int Compact()
        {
            if (_selectionVector is null)
            {
                return RowCount;
            }

            ReadOnlySpan<int> active = _selectionVector.AsSpan(0, _selectionCount);
            for (int i = 0; i < _columns.Count; i++)
            {
                _columns[i].CompactByIndices(active);
            }

            RowCount = _selectionCount;
            ClearSelection();
            return RowCount;
        }

        public void Reset()
        {
            for (int i = 0; i < _columns.Count; i++)
            {
                _columns[i].Reset();
            }

            RowCount = 0;
            ClearSelection();
        }

        public long EstimateMemoryBytes()
        {
            long total = 0;
            for (int i = 0; i < _columns.Count; i++)
            {
                total += _columns[i].EstimateMemoryBytes(RowCount);
            }

            if (_selectionVector is not null)
            {
                total += (long)_selectionCount * sizeof(int);
            }

            return total;
        }
    }
}
