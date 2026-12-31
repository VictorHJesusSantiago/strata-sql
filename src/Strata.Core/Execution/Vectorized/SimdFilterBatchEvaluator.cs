using System;
using System.Collections.Generic;
using System.Numerics;

namespace Strata.Core.Execution.Vectorized
{
    public enum ComparisonOp
    {
        Equal,
        NotEqual,
        LessThan,
        LessOrEqual,
        GreaterThan,
        GreaterOrEqual
    }

    public sealed class FilterPredicate
    {
        public string ColumnName { get; }
        public ComparisonOp Op { get; }
        public long Int64Value { get; }
        public double Float64Value { get; }
        public string? StringValue { get; }
        public bool BooleanValue { get; }
        public bool IsNullTarget { get; }

        private FilterPredicate(
            string columnName,
            ComparisonOp op,
            long int64Value,
            double float64Value,
            string? stringValue,
            bool booleanValue,
            bool isNullTarget)
        {
            if (string.IsNullOrWhiteSpace(columnName))
            {
                throw new ArgumentException("Column name cannot be null or whitespace.", nameof(columnName));
            }

            ColumnName = columnName;
            Op = op;
            Int64Value = int64Value;
            Float64Value = float64Value;
            StringValue = stringValue;
            BooleanValue = booleanValue;
            IsNullTarget = isNullTarget;
        }

        public static FilterPredicate ForInt64(string column, ComparisonOp op, long value) =>
            new(column, op, value, 0.0, null, false, false);

        public static FilterPredicate ForFloat64(string column, ComparisonOp op, double value) =>
            new(column, op, 0L, value, null, false, false);

        public static FilterPredicate ForString(string column, ComparisonOp op, string? value) =>
            new(column, op, 0L, 0.0, value, false, value is null);

        public static FilterPredicate ForBoolean(string column, ComparisonOp op, bool value) =>
            new(column, op, 0L, 0.0, null, value, false);

        public static FilterPredicate ForNull(string column, bool isNull) =>
            new(column, isNull ? ComparisonOp.Equal : ComparisonOp.NotEqual, 0L, 0.0, null, false, true);
    }

    public sealed class SimdFilterBatchEvaluator
    {
        public int EvaluateInt64(
            ReadOnlySpan<long> values,
            ReadOnlySpan<bool> nulls,
            ComparisonOp op,
            long target,
            Span<int> outputIndices)
        {
            ValidateLengths(values.Length, nulls.Length, outputIndices.Length);
            int length = values.Length;
            int outCount = 0;
            int i = 0;

            if (Vector.IsHardwareAccelerated && length >= Vector<long>.Count)
            {
                int width = Vector<long>.Count;
                var targetVec = new Vector<long>(target);

                for (; i <= length - width; i += width)
                {
                    var dataVec = new Vector<long>(values.Slice(i, width));
                    Vector<long> mask = CompareInt64Vector(dataVec, targetVec, op);
                    if (mask == Vector<long>.Zero)
                    {
                        continue;
                    }

                    for (int lane = 0; lane < width; lane++)
                    {
                        if (mask[lane] != 0 && !nulls[i + lane])
                        {
                            outputIndices[outCount++] = i + lane;
                        }
                    }
                }
            }

            for (; i < length; i++)
            {
                if (!nulls[i] && CompareInt64Scalar(values[i], target, op))
                {
                    outputIndices[outCount++] = i;
                }
            }

            return outCount;
        }

        public int EvaluateFloat64(
            ReadOnlySpan<double> values,
            ReadOnlySpan<bool> nulls,
            ComparisonOp op,
            double target,
            Span<int> outputIndices)
        {
            ValidateLengths(values.Length, nulls.Length, outputIndices.Length);
            int length = values.Length;
            int outCount = 0;
            int i = 0;

            if (Vector.IsHardwareAccelerated && length >= Vector<double>.Count && !double.IsNaN(target))
            {
                int width = Vector<double>.Count;
                var targetVec = new Vector<double>(target);

                for (; i <= length - width; i += width)
                {
                    var dataVec = new Vector<double>(values.Slice(i, width));
                    Vector<long> mask = CompareFloat64Vector(dataVec, targetVec, op);
                    if (mask == Vector<long>.Zero)
                    {
                        continue;
                    }

                    for (int lane = 0; lane < width; lane++)
                    {
                        int row = i + lane;
                        if (mask[lane] != 0 && !nulls[row])
                        {
                            outputIndices[outCount++] = row;
                        }
                    }
                }
            }

            for (; i < length; i++)
            {
                if (!nulls[i] && CompareFloat64Scalar(values[i], target, op))
                {
                    outputIndices[outCount++] = i;
                }
            }

            return outCount;
        }

        public int EvaluateString(
            ReadOnlySpan<string?> values,
            ReadOnlySpan<bool> nulls,
            ComparisonOp op,
            string? target,
            Span<int> outputIndices)
        {
            ValidateLengths(values.Length, nulls.Length, outputIndices.Length);
            int outCount = 0;

            if (target is null)
            {
                for (int i = 0; i < values.Length; i++)
                {
                    bool isNull = nulls[i] || values[i] is null;
                    if ((op == ComparisonOp.Equal && isNull) || (op == ComparisonOp.NotEqual && !isNull))
                    {
                        outputIndices[outCount++] = i;
                    }
                }

                return outCount;
            }

            for (int i = 0; i < values.Length; i++)
            {
                string? val = values[i];
                if (nulls[i] || val is null)
                {
                    continue;
                }

                int cmp = string.CompareOrdinal(val, target);
                if (MatchesComparisonResult(cmp, op))
                {
                    outputIndices[outCount++] = i;
                }
            }

            return outCount;
        }

        public int EvaluateRangeInt64(
            ReadOnlySpan<long> values,
            ReadOnlySpan<bool> nulls,
            long minInclusive,
            long maxInclusive,
            Span<int> outputIndices)
        {
            if (minInclusive > maxInclusive)
            {
                throw new ArgumentException("minInclusive cannot be greater than maxInclusive.");
            }

            ValidateLengths(values.Length, nulls.Length, outputIndices.Length);
            int outCount = 0;
            int i = 0;

            if (Vector.IsHardwareAccelerated && values.Length >= Vector<long>.Count)
            {
                int width = Vector<long>.Count;
                var minVec = new Vector<long>(minInclusive);
                var maxVec = new Vector<long>(maxInclusive);

                for (; i <= values.Length - width; i += width)
                {
                    var dataVec = new Vector<long>(values.Slice(i, width));
                    var ge = Vector.GreaterThanOrEqual(dataVec, minVec);
                    var le = Vector.LessThanOrEqual(dataVec, maxVec);
                    var mask = Vector.BitwiseAnd(ge, le);
                    if (mask == Vector<long>.Zero)
                    {
                        continue;
                    }

                    for (int lane = 0; lane < width; lane++)
                    {
                        int row = i + lane;
                        if (mask[lane] != 0 && !nulls[row])
                        {
                            outputIndices[outCount++] = row;
                        }
                    }
                }
            }

            for (; i < values.Length; i++)
            {
                if (!nulls[i] && values[i] >= minInclusive && values[i] <= maxInclusive)
                {
                    outputIndices[outCount++] = i;
                }
            }

            return outCount;
        }

        public int EvaluateBatch(VectorizedBatchBuffer batch, IReadOnlyList<FilterPredicate> predicates)
        {
            ArgumentNullException.ThrowIfNull(batch);
            ArgumentNullException.ThrowIfNull(predicates);

            if (batch.RowCount == 0 || predicates.Count == 0)
            {
                return batch.ActiveRowCount;
            }

            int[] scratch = new int[batch.RowCount];
            int[] current = new int[batch.RowCount];
            int currentCount;

            if (batch.HasSelection)
            {
                ReadOnlySpan<int> existing = batch.GetSelectionSpan();
                existing.CopyTo(current);
                currentCount = existing.Length;
            }
            else
            {
                for (int i = 0; i < batch.RowCount; i++)
                {
                    current[i] = i;
                }

                currentCount = batch.RowCount;
            }

            for (int p = 0; p < predicates.Count && currentCount > 0; p++)
            {
                FilterPredicate pred = predicates[p];
                VectorColumn col = batch.GetColumn(pred.ColumnName);
                int matchCount;

                if (p == 0 && !batch.HasSelection)
                {
                    matchCount = EvaluateColumn(col, batch.RowCount, pred, scratch);
                    int[] temp = current;
                    current = scratch;
                    scratch = temp;
                    currentCount = matchCount;
                }
                else
                {
                    int nextCount = 0;
                    for (int idx = 0; idx < currentCount; idx++)
                    {
                        int row = current[idx];
                        if (EvaluateSingleRow(col, row, pred))
                        {
                            scratch[nextCount++] = row;
                        }
                    }

                    int[] temp = current;
                    current = scratch;
                    scratch = temp;
                    currentCount = nextCount;
                }
            }

            batch.ApplySelection(current.AsSpan(0, currentCount));
            return currentCount;
        }

        public int IntersectSortedIndices(ReadOnlySpan<int> first, ReadOnlySpan<int> second, Span<int> destination)
        {
            int i = 0;
            int j = 0;
            int count = 0;

            while (i < first.Length && j < second.Length)
            {
                int a = first[i];
                int b = second[j];
                if (a == b)
                {
                    if (count >= destination.Length)
                    {
                        throw new ArgumentException("Destination span is too small for intersection.", nameof(destination));
                    }

                    destination[count++] = a;
                    i++;
                    j++;
                }
                else if (a < b)
                {
                    i++;
                }
                else
                {
                    j++;
                }
            }

            return count;
        }

        private int EvaluateColumn(VectorColumn col, int rowCount, FilterPredicate pred, Span<int> output)
        {
            if (pred.IsNullTarget && col.Type != VectorColumnType.String)
            {
                ReadOnlySpan<bool> nulls = col.NullSpan(rowCount);
                int count = 0;
                for (int i = 0; i < rowCount; i++)
                {
                    if ((pred.Op == ComparisonOp.Equal && nulls[i]) || (pred.Op == ComparisonOp.NotEqual && !nulls[i]))
                    {
                        output[count++] = i;
                    }
                }

                return count;
            }

            return col.Type switch
            {
                VectorColumnType.Int64 => EvaluateInt64(col.Int64Span(rowCount), col.NullSpan(rowCount), pred.Op, pred.Int64Value, output),
                VectorColumnType.Float64 => EvaluateFloat64(col.Float64Span(rowCount), col.NullSpan(rowCount), pred.Op, pred.Float64Value, output),
                VectorColumnType.String => EvaluateString(col.StringSpan(rowCount), col.NullSpan(rowCount), pred.Op, pred.StringValue, output),
                VectorColumnType.Boolean => EvaluateBoolean(col.BooleanSpan(rowCount), col.NullSpan(rowCount), pred.Op, pred.BooleanValue, output),
                _ => throw new NotSupportedException($"Unsupported column type: {col.Type}")
            };
        }

        private static int EvaluateBoolean(
            ReadOnlySpan<bool> values,
            ReadOnlySpan<bool> nulls,
            ComparisonOp op,
            bool target,
            Span<int> output)
        {
            int count = 0;
            for (int i = 0; i < values.Length; i++)
            {
                if (nulls[i])
                {
                    continue;
                }

                bool matches = op switch
                {
                    ComparisonOp.Equal => values[i] == target,
                    ComparisonOp.NotEqual => values[i] != target,
                    _ => MatchesComparisonResult(values[i].CompareTo(target), op)
                };
                if (matches)
                {
                    output[count++] = i;
                }
            }

            return count;
        }

        private static bool EvaluateSingleRow(VectorColumn col, int row, FilterPredicate pred)
        {
            bool isNull = col.IsNull(row);
            if (pred.IsNullTarget)
            {
                return (pred.Op == ComparisonOp.Equal && isNull) || (pred.Op == ComparisonOp.NotEqual && !isNull);
            }

            if (isNull)
            {
                return false;
            }

            return col.Type switch
            {
                VectorColumnType.Int64 => CompareInt64Scalar(col.GetInt64(row), pred.Int64Value, pred.Op),
                VectorColumnType.Float64 => CompareFloat64Scalar(col.GetFloat64(row), pred.Float64Value, pred.Op),
                VectorColumnType.String => MatchesComparisonResult(string.CompareOrdinal(col.GetString(row), pred.StringValue), pred.Op),
                VectorColumnType.Boolean => MatchesComparisonResult(col.GetBoolean(row).CompareTo(pred.BooleanValue), pred.Op),
                _ => false
            };
        }

        private static Vector<long> CompareInt64Vector(Vector<long> data, Vector<long> target, ComparisonOp op) =>
            op switch
            {
                ComparisonOp.Equal => Vector.Equals(data, target),
                ComparisonOp.NotEqual => Vector.OnesComplement(Vector.Equals(data, target)),
                ComparisonOp.LessThan => Vector.LessThan(data, target),
                ComparisonOp.LessOrEqual => Vector.LessThanOrEqual(data, target),
                ComparisonOp.GreaterThan => Vector.GreaterThan(data, target),
                ComparisonOp.GreaterOrEqual => Vector.GreaterThanOrEqual(data, target),
                _ => throw new ArgumentOutOfRangeException(nameof(op))
            };

        private static Vector<long> CompareFloat64Vector(Vector<double> data, Vector<double> target, ComparisonOp op) =>
            op switch
            {
                ComparisonOp.Equal => Vector.Equals(data, target),
                ComparisonOp.NotEqual => Vector.OnesComplement(Vector.Equals(data, target)),
                ComparisonOp.LessThan => Vector.LessThan(data, target),
                ComparisonOp.LessOrEqual => Vector.LessThanOrEqual(data, target),
                ComparisonOp.GreaterThan => Vector.GreaterThan(data, target),
                ComparisonOp.GreaterOrEqual => Vector.GreaterThanOrEqual(data, target),
                _ => throw new ArgumentOutOfRangeException(nameof(op))
            };

        private static bool CompareInt64Scalar(long a, long b, ComparisonOp op) =>
            op switch
            {
                ComparisonOp.Equal => a == b,
                ComparisonOp.NotEqual => a != b,
                ComparisonOp.LessThan => a < b,
                ComparisonOp.LessOrEqual => a <= b,
                ComparisonOp.GreaterThan => a > b,
                ComparisonOp.GreaterOrEqual => a >= b,
                _ => throw new ArgumentOutOfRangeException(nameof(op))
            };

        private static bool CompareFloat64Scalar(double a, double b, ComparisonOp op)
        {
            if (double.IsNaN(a) || double.IsNaN(b))
            {
                return op == ComparisonOp.NotEqual;
            }

            return op switch
            {
                ComparisonOp.Equal => a == b,
                ComparisonOp.NotEqual => a != b,
                ComparisonOp.LessThan => a < b,
                ComparisonOp.LessOrEqual => a <= b,
                ComparisonOp.GreaterThan => a > b,
                ComparisonOp.GreaterOrEqual => a >= b,
                _ => throw new ArgumentOutOfRangeException(nameof(op))
            };
        }

        private static bool MatchesComparisonResult(int cmp, ComparisonOp op) =>
            op switch
            {
                ComparisonOp.Equal => cmp == 0,
                ComparisonOp.NotEqual => cmp != 0,
                ComparisonOp.LessThan => cmp < 0,
                ComparisonOp.LessOrEqual => cmp <= 0,
                ComparisonOp.GreaterThan => cmp > 0,
                ComparisonOp.GreaterOrEqual => cmp >= 0,
                _ => throw new ArgumentOutOfRangeException(nameof(op))
            };

        private static void ValidateLengths(int valueLen, int nullLen, int outLen)
        {
            if (nullLen < valueLen)
            {
                throw new ArgumentException("Null mask span must be at least as long as values span.");
            }

            if (outLen < valueLen)
            {
                throw new ArgumentException("Output index span must be at least as long as values span.");
            }
        }
    }
}
