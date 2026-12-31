using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Strata.Core.Execution.CteAndWindow;

public enum WindowSortDirection
{
    Ascending,
    Descending
}

public enum WindowNullOrdering
{
    NullsFirst,
    NullsLast
}

public sealed record WindowSortKey(
    int ColumnIndex,
    WindowSortDirection Direction = WindowSortDirection.Ascending,
    WindowNullOrdering NullOrdering = WindowNullOrdering.NullsLast);

public sealed class WindowPartition
{
    public WindowPartition(
        IReadOnlyList<object?> keyValues,
        IReadOnlyList<object?[]> rows,
        IReadOnlyList<int> originalIndices)
    {
        KeyValues = keyValues;
        Rows = rows;
        OriginalIndices = originalIndices;
    }

    public IReadOnlyList<object?> KeyValues { get; }
    public IReadOnlyList<object?[]> Rows { get; }
    public IReadOnlyList<int> OriginalIndices { get; }
}

public sealed class WindowPartitionSorter
{
    public IReadOnlyList<WindowPartition> PartitionAndSort(
        IReadOnlyList<object?[]> rows,
        IReadOnlyList<int> partitionColumns,
        IReadOnlyList<WindowSortKey> sortKeys)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(partitionColumns);
        ArgumentNullException.ThrowIfNull(sortKeys);

        if (rows.Count == 0)
        {
            return Array.Empty<WindowPartition>();
        }

        ValidateColumnIndices(rows, partitionColumns, sortKeys);

        var groups = new List<PartitionBucket>();
        var bucketMap = new Dictionary<PartitionKey, PartitionBucket>();

        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var keyValues = new object?[partitionColumns.Count];
            for (var p = 0; p < partitionColumns.Count; p++)
            {
                keyValues[p] = row[partitionColumns[p]];
            }

            var pKey = new PartitionKey(keyValues);
            if (!bucketMap.TryGetValue(pKey, out var bucket))
            {
                bucket = new PartitionBucket(keyValues);
                bucketMap[pKey] = bucket;
                groups.Add(bucket);
            }

            bucket.Entries.Add((row, i));
        }

        var result = new List<WindowPartition>(groups.Count);
        foreach (var bucket in groups)
        {
            if (sortKeys.Count > 0)
            {
                bucket.Entries.Sort((left, right) =>
                {
                    var cmp = CompareRows(left.Row, right.Row, sortKeys);
                    return cmp != 0 ? cmp : left.OriginalIndex.CompareTo(right.OriginalIndex);
                });
            }

            var sortedRows = bucket.Entries.Select(static e => (object?[])e.Row.Clone()).ToArray();
            var indices = bucket.Entries.Select(static e => e.OriginalIndex).ToArray();
            result.Add(new WindowPartition(bucket.KeyValues, sortedRows, indices));
        }

        return result;
    }

    public static IReadOnlyList<object?[]> FlattenPartitions(
        IReadOnlyList<WindowPartition> partitions)
    {
        ArgumentNullException.ThrowIfNull(partitions);
        var flattened = new List<object?[]>();
        foreach (var partition in partitions)
        {
            for (var i = 0; i < partition.Rows.Count; i++)
            {
                flattened.Add((object?[])partition.Rows[i].Clone());
            }
        }

        return flattened;
    }

    public static bool ArePeerRows(
        object?[] left,
        object?[] right,
        IReadOnlyList<WindowSortKey> sortKeys)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        ArgumentNullException.ThrowIfNull(sortKeys);
        return sortKeys.Count == 0 || CompareRows(left, right, sortKeys) == 0;
    }

    public static int CompareRows(
        object?[] left,
        object?[] right,
        IReadOnlyList<WindowSortKey> sortKeys)
    {
        for (var i = 0; i < sortKeys.Count; i++)
        {
            var key = sortKeys[i];
            var lVal = left[key.ColumnIndex];
            var rVal = right[key.ColumnIndex];

            if (lVal is null && rVal is null)
            {
                continue;
            }

            if (lVal is null)
            {
                return key.NullOrdering == WindowNullOrdering.NullsFirst ? -1 : 1;
            }

            if (rVal is null)
            {
                return key.NullOrdering == WindowNullOrdering.NullsFirst ? 1 : -1;
            }

            var cmp = CompareValues(lVal, rVal);
            if (cmp != 0)
            {
                return key.Direction == WindowSortDirection.Ascending ? cmp : -cmp;
            }
        }

        return 0;
    }

    public static int CompareValues(object? left, object? right)
    {
        if (left is null && right is null)
        {
            return 0;
        }

        if (left is null)
        {
            return -1;
        }

        if (right is null)
        {
            return 1;
        }

        if (IsNumeric(left) && IsNumeric(right))
        {
            var ld = Convert.ToDouble(left, CultureInfo.InvariantCulture);
            var rd = Convert.ToDouble(right, CultureInfo.InvariantCulture);
            return ld.CompareTo(rd);
        }

        if (left is string ls && right is string rs)
        {
            return string.Compare(ls, rs, StringComparison.Ordinal);
        }

        if (left.GetType() == right.GetType() && left is IComparable comparable)
        {
            return comparable.CompareTo(right);
        }

        return string.Compare(
            Convert.ToString(left, CultureInfo.InvariantCulture),
            Convert.ToString(right, CultureInfo.InvariantCulture),
            StringComparison.Ordinal);
    }

    public static void ValidateColumnIndices(
        IReadOnlyList<object?[]> rows,
        IReadOnlyList<int> partitionColumns,
        IReadOnlyList<WindowSortKey> sortKeys)
    {
        int width = rows[0]?.Length ?? throw new InvalidOperationException("Row at index 0 is null.");
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i] ?? throw new InvalidOperationException($"Row at index {i} is null.");
            if (row.Length != width)
            {
                throw new InvalidOperationException(
                    $"Inconsistent row width at index {i}: expected {width}, got {row.Length}.");
            }
        }

        foreach (var col in partitionColumns)
        {
            if (col < 0 || col >= width)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(partitionColumns),
                    $"Partition column index {col} is out of bounds for width {width}.");
            }
        }

        foreach (var key in sortKeys)
        {
            if (key.ColumnIndex < 0 || key.ColumnIndex >= width)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(sortKeys),
                    $"Sort key column index {key.ColumnIndex} is out of bounds for width {width}.");
            }
        }
    }

    private static bool IsNumeric(object value) =>
        value is byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal;

    private sealed class PartitionBucket
    {
        public PartitionBucket(object?[] keyValues)
        {
            KeyValues = keyValues;
        }

        public object?[] KeyValues { get; }
        public List<(object?[] Row, int OriginalIndex)> Entries { get; } = new();
    }

    private sealed class PartitionKey : IEquatable<PartitionKey>
    {
        private readonly object?[] _values;

        public PartitionKey(object?[] values)
        {
            _values = values;
        }

        public bool Equals(PartitionKey? other)
        {
            if (other is null || _values.Length != other._values.Length)
            {
                return false;
            }

            for (var i = 0; i < _values.Length; i++)
            {
                if (CompareValues(_values[i], other._values[i]) != 0)
                {
                    return false;
                }
            }

            return true;
        }

        public override bool Equals(object? obj) => obj is PartitionKey other && Equals(other);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            for (var i = 0; i < _values.Length; i++)
            {
                hash.Add(_values[i]);
            }

            return hash.ToHashCode();
        }
    }
}
