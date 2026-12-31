using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Strata.Core.Execution.HashJoin
{
    public readonly struct CompositeJoinKey : IEquatable<CompositeJoinKey>
    {
        private readonly object?[] _values;
        private readonly bool _nullSafe;
        private readonly int _hashCode;

        public CompositeJoinKey(IReadOnlyList<object?> values, bool nullSafe)
        {
            ArgumentNullException.ThrowIfNull(values);
            _values = new object?[values.Count];
            _nullSafe = nullSafe;
            for (int i = 0; i < values.Count; i++)
            {
                _values[i] = values[i];
            }
            _hashCode = unchecked((int)PartitionedHashBuilder.ComputeHash(_values, 0));
        }

        public int Length => _values?.Length ?? 0;

        public object? this[int index] => _values[index];

        public bool HasNullComponent()
        {
            if (_values is null)
            {
                return false;
            }
            for (int i = 0; i < _values.Length; i++)
            {
                if (_values[i] is null || _values[i] is DBNull)
                {
                    return true;
                }
            }
            return false;
        }

        public bool Equals(CompositeJoinKey other)
        {
            if (_values is null && other._values is null)
            {
                return true;
            }
            if (_values is null || other._values is null)
            {
                return false;
            }
            bool nullSafe = _nullSafe || other._nullSafe;
            return PartitionedHashBuilder.AreKeysEqual(_values, other._values, nullSafe);
        }

        public override bool Equals(object? obj)
        {
            return obj is CompositeJoinKey other && Equals(other);
        }

        public override int GetHashCode()
        {
            return _hashCode;
        }

        public override string ToString()
        {
            if (_values is null || _values.Length == 0)
            {
                return "()";
            }
            StringBuilder sb = new StringBuilder();
            sb.Append('(');
            for (int i = 0; i < _values.Length; i++)
            {
                if (i > 0)
                {
                    sb.Append(", ");
                }
                sb.Append(_values[i] is null || _values[i] is DBNull ? "NULL" : Convert.ToString(_values[i], CultureInfo.InvariantCulture));
            }
            sb.Append(')');
            return sb.ToString();
        }
    }

    public sealed record PartitionedBatch(
        IReadOnlyList<List<IReadOnlyDictionary<string, object?>>> Partitions,
        int TotalInputRows,
        int NullKeyRows,
        long EstimatedBytes);

    public sealed class PartitionedHashBuilder
    {
        private const ulong FnvOffsetBasis = 14695981039346656037UL;
        private const ulong FnvPrime = 1099511628211UL;

        public int PartitionCount { get; }
        private readonly int _partitionMask;

        public PartitionedHashBuilder(int partitionCount = 8)
        {
            if (partitionCount <= 0 || (partitionCount & (partitionCount - 1)) != 0)
            {
                throw new ArgumentOutOfRangeException(nameof(partitionCount), "Partition count must be a positive power of two.");
            }
            PartitionCount = partitionCount;
            _partitionMask = partitionCount - 1;
        }

        public int SelectPartition(ulong hash)
        {
            return (int)(hash & (ulong)_partitionMask);
        }

        public PartitionedBatch PartitionRows(
            IEnumerable<IReadOnlyDictionary<string, object?>> rows,
            IReadOnlyList<string> keyColumns,
            bool includeNullKeys = false,
            int seed = 0)
        {
            ArgumentNullException.ThrowIfNull(rows);
            ArgumentNullException.ThrowIfNull(keyColumns);
            if (keyColumns.Count == 0)
            {
                throw new ArgumentException("At least one key column must be specified.", nameof(keyColumns));
            }

            List<IReadOnlyDictionary<string, object?>>[] buckets = new List<IReadOnlyDictionary<string, object?>>[PartitionCount];
            for (int i = 0; i < PartitionCount; i++)
            {
                buckets[i] = new List<IReadOnlyDictionary<string, object?>>();
            }

            int totalRows = 0;
            int nullKeyRows = 0;
            long estimatedBytes = 0;

            foreach (IReadOnlyDictionary<string, object?> row in rows)
            {
                ArgumentNullException.ThrowIfNull(row);
                totalRows++;
                object?[] keyValues = ExtractKeyValues(row, keyColumns);
                bool hasNull = HasNullComponent(keyValues);
                if (hasNull)
                {
                    nullKeyRows++;
                    if (!includeNullKeys)
                    {
                        continue;
                    }
                }

                ulong hash = ComputeHash(keyValues, seed);
                int bucketIndex = SelectPartition(hash);
                buckets[bucketIndex].Add(row);
                estimatedBytes += EstimateRowBytes(row);
            }

            return new PartitionedBatch(buckets, totalRows, nullKeyRows, estimatedBytes);
        }

        public Dictionary<CompositeJoinKey, List<IReadOnlyDictionary<string, object?>>> BuildHashTable(
            IEnumerable<IReadOnlyDictionary<string, object?>> rows,
            IReadOnlyList<string> keyColumns,
            bool nullSafeEquality = false)
        {
            ArgumentNullException.ThrowIfNull(rows);
            ArgumentNullException.ThrowIfNull(keyColumns);
            if (keyColumns.Count == 0)
            {
                throw new ArgumentException("At least one key column must be specified.", nameof(keyColumns));
            }

            Dictionary<CompositeJoinKey, List<IReadOnlyDictionary<string, object?>>> table =
                new Dictionary<CompositeJoinKey, List<IReadOnlyDictionary<string, object?>>>();

            foreach (IReadOnlyDictionary<string, object?> row in rows)
            {
                ArgumentNullException.ThrowIfNull(row);
                object?[] keyValues = ExtractKeyValues(row, keyColumns);
                if (!nullSafeEquality && HasNullComponent(keyValues))
                {
                    continue;
                }

                CompositeJoinKey key = new CompositeJoinKey(keyValues, nullSafeEquality);
                if (!table.TryGetValue(key, out List<IReadOnlyDictionary<string, object?>>? bucket))
                {
                    bucket = new List<IReadOnlyDictionary<string, object?>>();
                    table[key] = bucket;
                }
                bucket.Add(row);
            }

            return table;
        }

        public static object?[] ExtractKeyValues(
            IReadOnlyDictionary<string, object?> row,
            IReadOnlyList<string> keyColumns)
        {
            ArgumentNullException.ThrowIfNull(row);
            ArgumentNullException.ThrowIfNull(keyColumns);

            object?[] values = new object?[keyColumns.Count];
            for (int i = 0; i < keyColumns.Count; i++)
            {
                string col = keyColumns[i];
                if (!row.TryGetValue(col, out object? val))
                {
                    throw new KeyNotFoundException($"Key column '{col}' was not found in row.");
                }
                values[i] = val is DBNull ? null : val;
            }
            return values;
        }

        public static bool HasNullComponent(IReadOnlyList<object?> keyValues)
        {
            ArgumentNullException.ThrowIfNull(keyValues);
            for (int i = 0; i < keyValues.Count; i++)
            {
                if (keyValues[i] is null || keyValues[i] is DBNull)
                {
                    return true;
                }
            }
            return false;
        }

        public static bool AreKeysEqual(
            IReadOnlyList<object?> left,
            IReadOnlyList<object?> right,
            bool nullSafe)
        {
            ArgumentNullException.ThrowIfNull(left);
            ArgumentNullException.ThrowIfNull(right);
            if (left.Count != right.Count)
            {
                return false;
            }

            for (int i = 0; i < left.Count; i++)
            {
                object? l = left[i] is DBNull ? null : left[i];
                object? r = right[i] is DBNull ? null : right[i];
                if (l is null || r is null)
                {
                    if (!nullSafe || l is not null || r is not null)
                    {
                        return false;
                    }
                    continue;
                }

                if (!AreValuesEqual(l, r))
                {
                    return false;
                }
            }
            return true;
        }

        public static bool AreValuesEqual(object left, object right)
        {
            if (ReferenceEquals(left, right))
            {
                return true;
            }
            if (left is string ls && right is string rs)
            {
                return string.Equals(ls, rs, StringComparison.Ordinal);
            }
            if (IsNumeric(left) && IsNumeric(right))
            {
                decimal ld = Convert.ToDecimal(left, CultureInfo.InvariantCulture);
                decimal rd = Convert.ToDecimal(right, CultureInfo.InvariantCulture);
                return ld == rd;
            }
            return Equals(left, right);
        }

        public static ulong ComputeHash(IReadOnlyList<object?> keyValues, int seed)
        {
            ArgumentNullException.ThrowIfNull(keyValues);
            ulong hash = FnvOffsetBasis ^ unchecked((ulong)(uint)seed * 0x9E3779B97F4A7C15UL);
            for (int i = 0; i < keyValues.Count; i++)
            {
                object? val = keyValues[i] is DBNull ? null : keyValues[i];
                hash = MixByte(hash, (byte)(val is null ? 0 : 1));
                if (val is null)
                {
                    continue;
                }
                if (IsNumeric(val))
                {
                    decimal d = Convert.ToDecimal(val, CultureInfo.InvariantCulture);
                    int[] bits = GetNormalizedDecimalBits(d);
                    for (int b = 0; b < bits.Length; b++)
                    {
                        hash = MixInt32(hash, bits[b]);
                    }
                }
                else if (val is string s)
                {
                    byte[] bytes = Encoding.UTF8.GetBytes(s);
                    hash = MixInt32(hash, bytes.Length);
                    for (int b = 0; b < bytes.Length; b++)
                    {
                        hash = MixByte(hash, bytes[b]);
                    }
                }
                else
                {
                    hash = MixInt32(hash, val.GetHashCode());
                }
            }
            return FinalizeMix(hash);
        }

        public static long EstimateRowBytes(IReadOnlyDictionary<string, object?> row)
        {
            ArgumentNullException.ThrowIfNull(row);
            long total = 32;
            foreach (KeyValuePair<string, object?> kvp in row)
            {
                total += 16 + kvp.Key.Length * 2L;
                total += kvp.Value switch
                {
                    null or DBNull => 0,
                    bool => 1,
                    int => 4,
                    long or double => 8,
                    decimal => 16,
                    string s => 24 + s.Length * 2L,
                    byte[] arr => 24 + arr.Length,
                    _ => 16
                };
            }
            return total;
        }

        private static int[] GetNormalizedDecimalBits(decimal value)
        {
            if (value == 0m)
            {
                return new[] { 0, 0, 0, 0 };
            }
            int[] bits = decimal.GetBits(value);
            uint lo = unchecked((uint)bits[0]);
            uint mid = unchecked((uint)bits[1]);
            uint hi = unchecked((uint)bits[2]);
            int scale = (bits[3] >> 16) & 0x7F;
            int sign = bits[3] & unchecked((int)0x80000000);

            while (scale > 0)
            {
                ulong rem = hi % 10UL;
                ulong nextHi = hi / 10UL;
                ulong curMid = (rem << 32) | mid;
                rem = curMid % 10UL;
                ulong nextMid = curMid / 10UL;
                ulong curLo = (rem << 32) | lo;
                rem = curLo % 10UL;
                if (rem != 0)
                {
                    break;
                }
                hi = (uint)nextHi;
                mid = (uint)nextMid;
                lo = (uint)(curLo / 10UL);
                scale--;
            }

            bits[0] = unchecked((int)lo);
            bits[1] = unchecked((int)mid);
            bits[2] = unchecked((int)hi);
            bits[3] = sign | (scale << 16);
            return bits;
        }

        private static bool IsNumeric(object value)
        {
            return value is byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal;
        }

        private static ulong MixByte(ulong hash, byte value)
        {
            hash ^= value;
            return hash * FnvPrime;
        }

        private static ulong MixInt32(ulong hash, int value)
        {
            uint u = unchecked((uint)value);
            hash = MixByte(hash, (byte)(u & 0xFF));
            hash = MixByte(hash, (byte)((u >> 8) & 0xFF));
            hash = MixByte(hash, (byte)((u >> 16) & 0xFF));
            return MixByte(hash, (byte)((u >> 24) & 0xFF));
        }

        private static ulong FinalizeMix(ulong h)
        {
            h ^= h >> 33;
            h *= 0xFF51AFD7ED558CCDUL;
            h ^= h >> 33;
            h *= 0xC4CEB9FE1A85EC53UL;
            h ^= h >> 33;
            return h;
        }
    }
}
