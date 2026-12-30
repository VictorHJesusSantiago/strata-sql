using System;
using System.Numerics;

namespace Strata.Core.Columnar.Exec
{
    public enum CompareOp
    {
        Equal,
        NotEqual,
        LessThan,
        LessThanOrEqual,
        GreaterThan,
        GreaterThanOrEqual
    }

    public static class VectorizedCompareKernel
    {
        public static int CompareInt64(ReadOnlySpan<long> values, long scalar, CompareOp op, Span<bool> output)
        {
            if (output.Length < values.Length)
            {
                throw new ArgumentException("Output span must be at least as long as values.", nameof(output));
            }

            int width = Vector<long>.Count;
            Vector<long> rhs = new Vector<long>(scalar);
            int i = 0;
            int matches = 0;

            while (i <= values.Length - width)
            {
                Vector<long> lhs = new Vector<long>(values.Slice(i, width));
                Vector<long> cmp = CompareVector(lhs, rhs, op);
                for (int lane = 0; lane < width; lane++)
                {
                    bool hit = cmp[lane] != 0;
                    output[i + lane] = hit;
                    if (hit)
                    {
                        matches++;
                    }
                }

                i += width;
            }

            for (; i < values.Length; i++)
            {
                bool hit = CompareScalar(values[i], scalar, op);
                output[i] = hit;
                if (hit)
                {
                    matches++;
                }
            }

            return matches;
        }

        public static int CompareInt64Columns(ReadOnlySpan<long> left, ReadOnlySpan<long> right, CompareOp op, Span<bool> output)
        {
            ValidateEqualLengths(left.Length, right.Length, output.Length);

            int width = Vector<long>.Count;
            int i = 0;
            int matches = 0;

            while (i <= left.Length - width)
            {
                Vector<long> lhs = new Vector<long>(left.Slice(i, width));
                Vector<long> rhs = new Vector<long>(right.Slice(i, width));
                Vector<long> cmp = CompareVector(lhs, rhs, op);
                for (int lane = 0; lane < width; lane++)
                {
                    bool hit = cmp[lane] != 0;
                    output[i + lane] = hit;
                    if (hit)
                    {
                        matches++;
                    }
                }

                i += width;
            }

            for (; i < left.Length; i++)
            {
                bool hit = CompareScalar(left[i], right[i], op);
                output[i] = hit;
                if (hit)
                {
                    matches++;
                }
            }

            return matches;
        }

        public static int CompareDouble(ReadOnlySpan<double> values, double scalar, CompareOp op, Span<bool> output)
        {
            if (output.Length < values.Length)
            {
                throw new ArgumentException("Output span must be at least as long as values.", nameof(output));
            }

            int width = Vector<double>.Count;
            Vector<double> rhs = new Vector<double>(scalar);
            int i = 0;
            int matches = 0;

            while (i <= values.Length - width)
            {
                Vector<double> lhs = new Vector<double>(values.Slice(i, width));
                Vector<long> cmp = CompareDoubleVector(lhs, rhs, op);
                for (int lane = 0; lane < width; lane++)
                {
                    bool hit = cmp[lane] != 0;
                    output[i + lane] = hit;
                    if (hit)
                    {
                        matches++;
                    }
                }

                i += width;
            }

            for (; i < values.Length; i++)
            {
                bool hit = CompareDoubleScalar(values[i], scalar, op);
                output[i] = hit;
                if (hit)
                {
                    matches++;
                }
            }

            return matches;
        }

        public static int CompareDoubleColumns(ReadOnlySpan<double> left, ReadOnlySpan<double> right, CompareOp op, Span<bool> output)
        {
            ValidateEqualLengths(left.Length, right.Length, output.Length);

            int width = Vector<double>.Count;
            int i = 0;
            int matches = 0;

            while (i <= left.Length - width)
            {
                Vector<double> lhs = new Vector<double>(left.Slice(i, width));
                Vector<double> rhs = new Vector<double>(right.Slice(i, width));
                Vector<long> cmp = CompareDoubleVector(lhs, rhs, op);
                for (int lane = 0; lane < width; lane++)
                {
                    bool hit = cmp[lane] != 0;
                    output[i + lane] = hit;
                    if (hit)
                    {
                        matches++;
                    }
                }

                i += width;
            }

            for (; i < left.Length; i++)
            {
                bool hit = CompareDoubleScalar(left[i], right[i], op);
                output[i] = hit;
                if (hit)
                {
                    matches++;
                }
            }

            return matches;
        }

        public static SelectionVectorMask CompareInt64ToMask(
            ReadOnlySpan<long> values,
            long scalar,
            CompareOp op,
            SelectionVectorMask? activeMask = null)
        {
            SelectionVectorMask result = new SelectionVectorMask(values.Length, false);
            if (activeMask is not null)
            {
                ValidateMaskLength(activeMask, values.Length);
                ReadOnlySpan<int> indices = activeMask.GetSelectedIndices();
                for (int i = 0; i < indices.Length; i++)
                {
                    int row = indices[i];
                    if (CompareScalar(values[row], scalar, op))
                    {
                        result.Select(row);
                    }
                }

                return result;
            }

            int width = Vector<long>.Count;
            Vector<long> rhs = new Vector<long>(scalar);
            int idx = 0;
            while (idx <= values.Length - width)
            {
                Vector<long> lhs = new Vector<long>(values.Slice(idx, width));
                Vector<long> cmp = CompareVector(lhs, rhs, op);
                for (int lane = 0; lane < width; lane++)
                {
                    if (cmp[lane] != 0)
                    {
                        result.Select(idx + lane);
                    }
                }

                idx += width;
            }

            for (; idx < values.Length; idx++)
            {
                if (CompareScalar(values[idx], scalar, op))
                {
                    result.Select(idx);
                }
            }

            return result;
        }

        public static SelectionVectorMask CompareInt64RangeToMask(
            ReadOnlySpan<long> values,
            long low,
            long high,
            bool inclusiveLow = true,
            bool inclusiveHigh = true,
            SelectionVectorMask? activeMask = null)
        {
            if (low > high)
            {
                throw new ArgumentException($"Range low ({low}) cannot exceed high ({high}).", nameof(low));
            }

            CompareOp lowOp = inclusiveLow ? CompareOp.GreaterThanOrEqual : CompareOp.GreaterThan;
            CompareOp highOp = inclusiveHigh ? CompareOp.LessThanOrEqual : CompareOp.LessThan;
            SelectionVectorMask lowMask = CompareInt64ToMask(values, low, lowOp, activeMask);
            return CompareInt64ToMask(values, high, highOp, lowMask);
        }

        public static SelectionVectorMask CompareDoubleToMask(
            ReadOnlySpan<double> values,
            double scalar,
            CompareOp op,
            SelectionVectorMask? activeMask = null)
        {
            SelectionVectorMask result = new SelectionVectorMask(values.Length, false);
            if (activeMask is not null)
            {
                ValidateMaskLength(activeMask, values.Length);
                ReadOnlySpan<int> indices = activeMask.GetSelectedIndices();
                for (int i = 0; i < indices.Length; i++)
                {
                    int row = indices[i];
                    if (CompareDoubleScalar(values[row], scalar, op))
                    {
                        result.Select(row);
                    }
                }

                return result;
            }

            bool[] flags = new bool[values.Length];
            CompareDouble(values, scalar, op, flags);
            for (int i = 0; i < flags.Length; i++)
            {
                if (flags[i])
                {
                    result.Select(i);
                }
            }

            return result;
        }

        private static Vector<long> CompareVector(Vector<long> lhs, Vector<long> rhs, CompareOp op)
        {
            return op switch
            {
                CompareOp.Equal => Vector.Equals(lhs, rhs),
                CompareOp.NotEqual => ~Vector.Equals(lhs, rhs),
                CompareOp.LessThan => Vector.LessThan(lhs, rhs),
                CompareOp.LessThanOrEqual => Vector.LessThanOrEqual(lhs, rhs),
                CompareOp.GreaterThan => Vector.GreaterThan(lhs, rhs),
                CompareOp.GreaterThanOrEqual => Vector.GreaterThanOrEqual(lhs, rhs),
                _ => throw new ArgumentOutOfRangeException(nameof(op), op, "Unsupported comparison operator.")
            };
        }

        private static Vector<long> CompareDoubleVector(Vector<double> lhs, Vector<double> rhs, CompareOp op)
        {
            return op switch
            {
                CompareOp.Equal => Vector.Equals(lhs, rhs),
                CompareOp.NotEqual => ~Vector.Equals(lhs, rhs),
                CompareOp.LessThan => Vector.LessThan(lhs, rhs),
                CompareOp.LessThanOrEqual => Vector.LessThanOrEqual(lhs, rhs),
                CompareOp.GreaterThan => Vector.GreaterThan(lhs, rhs),
                CompareOp.GreaterThanOrEqual => Vector.GreaterThanOrEqual(lhs, rhs),
                _ => throw new ArgumentOutOfRangeException(nameof(op), op, "Unsupported comparison operator.")
            };
        }

        private static bool CompareScalar(long lhs, long rhs, CompareOp op)
        {
            return op switch
            {
                CompareOp.Equal => lhs == rhs,
                CompareOp.NotEqual => lhs != rhs,
                CompareOp.LessThan => lhs < rhs,
                CompareOp.LessThanOrEqual => lhs <= rhs,
                CompareOp.GreaterThan => lhs > rhs,
                CompareOp.GreaterThanOrEqual => lhs >= rhs,
                _ => throw new ArgumentOutOfRangeException(nameof(op), op, "Unsupported comparison operator.")
            };
        }

        private static bool CompareDoubleScalar(double lhs, double rhs, CompareOp op)
        {
            return op switch
            {
                CompareOp.Equal => lhs == rhs,
                CompareOp.NotEqual => lhs != rhs,
                CompareOp.LessThan => lhs < rhs,
                CompareOp.LessThanOrEqual => lhs <= rhs,
                CompareOp.GreaterThan => lhs > rhs,
                CompareOp.GreaterThanOrEqual => lhs >= rhs,
                _ => throw new ArgumentOutOfRangeException(nameof(op), op, "Unsupported comparison operator.")
            };
        }

        private static void ValidateEqualLengths(int leftLength, int rightLength, int outputLength)
        {
            if (leftLength != rightLength)
            {
                throw new ArgumentException($"Column lengths must match ({leftLength} vs {rightLength}).");
            }

            if (outputLength < leftLength)
            {
                throw new ArgumentException($"Output span ({outputLength}) is smaller than input ({leftLength}).");
            }
        }

        private static void ValidateMaskLength(SelectionVectorMask mask, int expectedLength)
        {
            if (mask.RowCount != expectedLength)
            {
                throw new ArgumentException($"Active mask length ({mask.RowCount}) must match column length ({expectedLength}).", nameof(mask));
            }
        }
    }
}
