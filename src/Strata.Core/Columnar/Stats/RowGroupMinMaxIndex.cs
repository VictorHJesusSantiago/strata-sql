using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Columnar.Stats
{
    public sealed record ZoneMapEntry(
        int RowGroupId,
        string ColumnName,
        object? MinValue,
        object? MaxValue,
        long RowCount,
        long NonNullCount)
    {
        public bool AllNull => NonNullCount == 0;
        public bool HasNulls => NonNullCount < RowCount;
        public bool IsConstant => NonNullCount > 0 && MinValue is not null && MaxValue is not null && Equals(MinValue, MaxValue);
    }

    public sealed class RowGroupMinMaxIndex
    {
        private readonly Dictionary<(int RowGroupId, string Column), ZoneMapEntry> _entries = new();
        private readonly HashSet<int> _rowGroupIds = new();
        private readonly IComparer<object> _comparer;

        public RowGroupMinMaxIndex(IComparer<object>? comparer = null)
        {
            _comparer = comparer ?? DefaultValueComparer.Instance;
        }

        public int EntryCount => _entries.Count;

        public IReadOnlyCollection<int> RowGroupIds => _rowGroupIds;

        public void RecordEntry(ZoneMapEntry entry)
        {
            ArgumentNullException.ThrowIfNull(entry);
            ValidateColumnName(entry.ColumnName);
            if (entry.RowGroupId < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(entry), "Row group ID must be non-negative.");
            }
            if (entry.RowCount < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(entry), "Row count must be non-negative.");
            }
            if (entry.NonNullCount < 0 || entry.NonNullCount > entry.RowCount)
            {
                throw new ArgumentOutOfRangeException(nameof(entry), "Non-null count must be between 0 and RowCount.");
            }
            if (entry.NonNullCount > 0)
            {
                if (entry.MinValue is null || entry.MaxValue is null)
                {
                    throw new ArgumentException("Non-empty zone map entry must have non-null MinValue and MaxValue.", nameof(entry));
                }
                if (_comparer.Compare(entry.MinValue, entry.MaxValue) > 0)
                {
                    throw new ArgumentException("MinValue cannot be greater than MaxValue.", nameof(entry));
                }
            }

            string normalized = NormalizeColumn(entry.ColumnName);
            _entries[(entry.RowGroupId, normalized)] = entry with { ColumnName = normalized };
            _rowGroupIds.Add(entry.RowGroupId);
        }

        public void RecordValue(int rowGroupId, string columnName, object? value)
        {
            if (rowGroupId < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(rowGroupId), "Row group ID must be non-negative.");
            }
            string normalized = NormalizeAndValidate(columnName);
            var key = (rowGroupId, normalized);
            _rowGroupIds.Add(rowGroupId);

            if (!_entries.TryGetValue(key, out ZoneMapEntry? existing))
            {
                _entries[key] = value is null
                    ? new ZoneMapEntry(rowGroupId, normalized, null, null, 1, 0)
                    : new ZoneMapEntry(rowGroupId, normalized, value, value, 1, 1);
                return;
            }

            if (value is null)
            {
                _entries[key] = existing with { RowCount = existing.RowCount + 1 };
                return;
            }

            if (existing.AllNull)
            {
                _entries[key] = existing with
                {
                    MinValue = value,
                    MaxValue = value,
                    RowCount = existing.RowCount + 1,
                    NonNullCount = 1
                };
                return;
            }

            object newMin = _comparer.Compare(value, existing.MinValue!) < 0 ? value : existing.MinValue!;
            object newMax = _comparer.Compare(value, existing.MaxValue!) > 0 ? value : existing.MaxValue!;
            _entries[key] = existing with
            {
                MinValue = newMin,
                MaxValue = newMax,
                RowCount = existing.RowCount + 1,
                NonNullCount = existing.NonNullCount + 1
            };
        }

        public void BuildFromValues(int rowGroupId, string columnName, IEnumerable<object?> values)
        {
            ArgumentNullException.ThrowIfNull(values);
            string normalized = NormalizeAndValidate(columnName);
            if (rowGroupId < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(rowGroupId), "Row group ID must be non-negative.");
            }

            long rowCount = 0;
            long nonNullCount = 0;
            object? min = null;
            object? max = null;

            foreach (object? value in values)
            {
                rowCount++;
                if (value is null)
                {
                    continue;
                }

                nonNullCount++;
                if (min is null || _comparer.Compare(value, min) < 0)
                {
                    min = value;
                }
                if (max is null || _comparer.Compare(value, max) > 0)
                {
                    max = value;
                }
            }

            RecordEntry(new ZoneMapEntry(rowGroupId, normalized, min, max, rowCount, nonNullCount));
        }

        public bool TryGetEntry(int rowGroupId, string columnName, out ZoneMapEntry? entry)
        {
            string normalized = NormalizeAndValidate(columnName);
            return _entries.TryGetValue((rowGroupId, normalized), out entry);
        }

        public bool CanPruneEquals(int rowGroupId, string columnName, object value)
        {
            ArgumentNullException.ThrowIfNull(value);
            if (!TryGetEntry(rowGroupId, columnName, out ZoneMapEntry? entry) || entry is null)
            {
                return false;
            }
            if (entry.AllNull)
            {
                return true;
            }
            return _comparer.Compare(value, entry.MinValue!) < 0 || _comparer.Compare(value, entry.MaxValue!) > 0;
        }

        public bool CanPruneNotEquals(int rowGroupId, string columnName, object value)
        {
            ArgumentNullException.ThrowIfNull(value);
            if (!TryGetEntry(rowGroupId, columnName, out ZoneMapEntry? entry) || entry is null)
            {
                return false;
            }
            if (entry.AllNull || entry.HasNulls)
            {
                return false;
            }
            return _comparer.Compare(entry.MinValue!, value) == 0 && _comparer.Compare(entry.MaxValue!, value) == 0;
        }

        public bool CanPruneLessThan(int rowGroupId, string columnName, object bound, bool inclusive)
        {
            ArgumentNullException.ThrowIfNull(bound);
            if (!TryGetEntry(rowGroupId, columnName, out ZoneMapEntry? entry) || entry is null)
            {
                return false;
            }
            if (entry.AllNull)
            {
                return true;
            }
            int cmp = _comparer.Compare(entry.MinValue!, bound);
            return inclusive ? cmp > 0 : cmp >= 0;
        }

        public bool CanPruneGreaterThan(int rowGroupId, string columnName, object bound, bool inclusive)
        {
            ArgumentNullException.ThrowIfNull(bound);
            if (!TryGetEntry(rowGroupId, columnName, out ZoneMapEntry? entry) || entry is null)
            {
                return false;
            }
            if (entry.AllNull)
            {
                return true;
            }
            int cmp = _comparer.Compare(entry.MaxValue!, bound);
            return inclusive ? cmp < 0 : cmp <= 0;
        }

        public bool CanPruneRange(
            int rowGroupId,
            string columnName,
            object? minBound,
            bool minInclusive,
            object? maxBound,
            bool maxInclusive)
        {
            if (minBound is not null && maxBound is not null)
            {
                int boundCmp = _comparer.Compare(minBound, maxBound);
                if (boundCmp > 0)
                {
                    throw new ArgumentException("Range lower bound cannot exceed upper bound.");
                }
                if (boundCmp == 0 && (!minInclusive || !maxInclusive))
                {
                    return true;
                }
            }

            if (minBound is not null && CanPruneGreaterThan(rowGroupId, columnName, minBound, minInclusive))
            {
                return true;
            }
            if (maxBound is not null && CanPruneLessThan(rowGroupId, columnName, maxBound, maxInclusive))
            {
                return true;
            }
            return false;
        }

        public IReadOnlyList<int> FindCandidateRowGroups(
            string columnName,
            object? minBound,
            bool minInclusive,
            object? maxBound,
            bool maxInclusive)
        {
            NormalizeAndValidate(columnName);
            var candidates = new List<int>();
            foreach (int rgId in _rowGroupIds.OrderBy(id => id))
            {
                if (!CanPruneRange(rgId, columnName, minBound, minInclusive, maxBound, maxInclusive))
                {
                    candidates.Add(rgId);
                }
            }
            return candidates;
        }

        public double EstimateRangeSelectivity(int rowGroupId, string columnName, double minBound, double maxBound)
        {
            if (minBound > maxBound)
            {
                throw new ArgumentException("Range lower bound cannot exceed upper bound.");
            }
            if (!TryGetEntry(rowGroupId, columnName, out ZoneMapEntry? entry) || entry is null || entry.AllNull)
            {
                return entry?.AllNull == true ? 0.0 : 1.0;
            }
            if (!TryToDouble(entry.MinValue!, out double entryMin) || !TryToDouble(entry.MaxValue!, out double entryMax))
            {
                return CanPruneRange(rowGroupId, columnName, minBound, true, maxBound, true) ? 0.0 : 1.0;
            }
            if (maxBound < entryMin || minBound > entryMax)
            {
                return 0.0;
            }
            double span = entryMax - entryMin;
            if (span == 0.0)
            {
                return 1.0;
            }
            double overlapMin = Math.Max(minBound, entryMin);
            double overlapMax = Math.Min(maxBound, entryMax);
            double nonNullFraction = entry.RowCount == 0 ? 0.0 : (double)entry.NonNullCount / entry.RowCount;
            return Math.Clamp((overlapMax - overlapMin) / span, 0.0, 1.0) * nonNullFraction;
        }

        public void Merge(RowGroupMinMaxIndex other)
        {
            ArgumentNullException.ThrowIfNull(other);
            foreach (ZoneMapEntry entry in other._entries.Values)
            {
                RecordEntry(entry);
            }
        }

        internal int CompareValues(object left, object right) => _comparer.Compare(left, right);

        private static bool TryToDouble(object value, out double result)
        {
            switch (value)
            {
                case sbyte v: result = v; return true;
                case byte v: result = v; return true;
                case short v: result = v; return true;
                case ushort v: result = v; return true;
                case int v: result = v; return true;
                case uint v: result = v; return true;
                case long v: result = v; return true;
                case ulong v: result = v; return true;
                case float v: result = v; return true;
                case double v: result = v; return true;
                case decimal v: result = (double)v; return true;
                default: result = 0.0; return false;
            }
        }

        private static string NormalizeAndValidate(string columnName)
        {
            ValidateColumnName(columnName);
            return NormalizeColumn(columnName);
        }

        private static void ValidateColumnName(string columnName)
        {
            if (string.IsNullOrWhiteSpace(columnName))
            {
                throw new ArgumentException("Column name cannot be null or whitespace.", nameof(columnName));
            }
        }

        private static string NormalizeColumn(string columnName) => columnName.Trim().ToLowerInvariant();

        private sealed class DefaultValueComparer : IComparer<object>
        {
            public static readonly DefaultValueComparer Instance = new();

            public int Compare(object? x, object? y)
            {
                if (ReferenceEquals(x, y)) return 0;
                if (x is null) return -1;
                if (y is null) return 1;

                if (x is string sx && y is string sy)
                {
                    return string.CompareOrdinal(sx, sy);
                }
                if (TryToDouble(x, out double dx) && TryToDouble(y, out double dy))
                {
                    if (x is decimal mx && y is decimal my) return mx.CompareTo(my);
                    if (x is long lx && y is long ly) return lx.CompareTo(ly);
                    if (x is int ix && y is int iy) return ix.CompareTo(iy);
                    return dx.CompareTo(dy);
                }
                if (x.GetType() == y.GetType() && x is IComparable comparable)
                {
                    return comparable.CompareTo(y);
                }

                throw new InvalidOperationException($"Cannot compare values of incompatible types '{x.GetType().Name}' and '{y.GetType().Name}'.");
            }
        }
    }
}
