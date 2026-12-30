using System;
using System.Numerics;

namespace Strata.Core.Columnar.Exec
{
    public enum ArithmeticOp
    {
        Add,
        Subtract,
        Multiply,
        Divide,
        Modulo
    }

    public static class VectorizedArithmeticKernel
    {
        public static int ApplyInt64(ReadOnlySpan<long> left, ReadOnlySpan<long> right, ArithmeticOp op, Span<long> output)
        {
            ValidateLengths(left.Length, right.Length, output.Length);

            int width = Vector<long>.Count;
            int i = 0;

            if (op is ArithmeticOp.Add or ArithmeticOp.Subtract or ArithmeticOp.Multiply)
            {
                while (i <= left.Length - width)
                {
                    Vector<long> lhs = new Vector<long>(left.Slice(i, width));
                    Vector<long> rhs = new Vector<long>(right.Slice(i, width));
                    Vector<long> result = op switch
                    {
                        ArithmeticOp.Add => lhs + rhs,
                        ArithmeticOp.Subtract => lhs - rhs,
                        ArithmeticOp.Multiply => lhs * rhs,
                        _ => throw new ArgumentOutOfRangeException(nameof(op))
                    };
                    result.CopyTo(output.Slice(i, width));
                    i += width;
                }
            }

            for (; i < left.Length; i++)
            {
                output[i] = ApplyInt64ScalarValue(left[i], right[i], op);
            }

            return left.Length;
        }

        public static int ApplyInt64Scalar(ReadOnlySpan<long> left, long scalar, ArithmeticOp op, Span<long> output)
        {
            if (output.Length < left.Length)
            {
                throw new ArgumentException("Output span must be at least as long as input.", nameof(output));
            }

            int width = Vector<long>.Count;
            int i = 0;

            if (op is ArithmeticOp.Add or ArithmeticOp.Subtract or ArithmeticOp.Multiply)
            {
                Vector<long> rhs = new Vector<long>(scalar);
                while (i <= left.Length - width)
                {
                    Vector<long> lhs = new Vector<long>(left.Slice(i, width));
                    Vector<long> result = op switch
                    {
                        ArithmeticOp.Add => lhs + rhs,
                        ArithmeticOp.Subtract => lhs - rhs,
                        ArithmeticOp.Multiply => lhs * rhs,
                        _ => throw new ArgumentOutOfRangeException(nameof(op))
                    };
                    result.CopyTo(output.Slice(i, width));
                    i += width;
                }
            }

            for (; i < left.Length; i++)
            {
                output[i] = ApplyInt64ScalarValue(left[i], scalar, op);
            }

            return left.Length;
        }

        public static int ApplyInt64Checked(ReadOnlySpan<long> left, ReadOnlySpan<long> right, ArithmeticOp op, Span<long> output)
        {
            ValidateLengths(left.Length, right.Length, output.Length);

            for (int i = 0; i < left.Length; i++)
            {
                output[i] = op switch
                {
                    ArithmeticOp.Add => checked(left[i] + right[i]),
                    ArithmeticOp.Subtract => checked(left[i] - right[i]),
                    ArithmeticOp.Multiply => checked(left[i] * right[i]),
                    ArithmeticOp.Divide => checked(left[i] / right[i]),
                    ArithmeticOp.Modulo => checked(left[i] % right[i]),
                    _ => throw new ArgumentOutOfRangeException(nameof(op), op, "Unsupported arithmetic operator.")
                };
            }

            return left.Length;
        }

        public static int ApplyDouble(ReadOnlySpan<double> left, ReadOnlySpan<double> right, ArithmeticOp op, Span<double> output)
        {
            ValidateLengths(left.Length, right.Length, output.Length);

            int width = Vector<double>.Count;
            int i = 0;

            if (op != ArithmeticOp.Modulo)
            {
                while (i <= left.Length - width)
                {
                    Vector<double> lhs = new Vector<double>(left.Slice(i, width));
                    Vector<double> rhs = new Vector<double>(right.Slice(i, width));
                    Vector<double> result = op switch
                    {
                        ArithmeticOp.Add => lhs + rhs,
                        ArithmeticOp.Subtract => lhs - rhs,
                        ArithmeticOp.Multiply => lhs * rhs,
                        ArithmeticOp.Divide => lhs / rhs,
                        _ => throw new ArgumentOutOfRangeException(nameof(op))
                    };
                    result.CopyTo(output.Slice(i, width));
                    i += width;
                }
            }

            for (; i < left.Length; i++)
            {
                output[i] = ApplyDoubleScalarValue(left[i], right[i], op);
            }

            return left.Length;
        }

        public static int ApplyDoubleScalar(ReadOnlySpan<double> left, double scalar, ArithmeticOp op, Span<double> output)
        {
            if (output.Length < left.Length)
            {
                throw new ArgumentException("Output span must be at least as long as input.", nameof(output));
            }

            int width = Vector<double>.Count;
            int i = 0;

            if (op != ArithmeticOp.Modulo)
            {
                Vector<double> rhs = new Vector<double>(scalar);
                while (i <= left.Length - width)
                {
                    Vector<double> lhs = new Vector<double>(left.Slice(i, width));
                    Vector<double> result = op switch
                    {
                        ArithmeticOp.Add => lhs + rhs,
                        ArithmeticOp.Subtract => lhs - rhs,
                        ArithmeticOp.Multiply => lhs * rhs,
                        ArithmeticOp.Divide => lhs / rhs,
                        _ => throw new ArgumentOutOfRangeException(nameof(op))
                    };
                    result.CopyTo(output.Slice(i, width));
                    i += width;
                }
            }

            for (; i < left.Length; i++)
            {
                output[i] = ApplyDoubleScalarValue(left[i], scalar, op);
            }

            return left.Length;
        }

        public static int ApplyDoubleWithNulls(
            ReadOnlySpan<double> left,
            ReadOnlySpan<bool> leftNulls,
            ReadOnlySpan<double> right,
            ReadOnlySpan<bool> rightNulls,
            ArithmeticOp op,
            Span<double> output,
            Span<bool> outputNulls)
        {
            ValidateLengths(left.Length, right.Length, output.Length);
            if (leftNulls.Length != left.Length || rightNulls.Length != right.Length || outputNulls.Length < left.Length)
            {
                throw new ArgumentException("Null bitmap lengths must match column lengths.");
            }

            int nonNullCount = 0;
            for (int i = 0; i < left.Length; i++)
            {
                if (leftNulls[i] || rightNulls[i])
                {
                    outputNulls[i] = true;
                    output[i] = 0.0;
                }
                else
                {
                    outputNulls[i] = false;
                    output[i] = ApplyDoubleScalarValue(left[i], right[i], op);
                    nonNullCount++;
                }
            }

            return nonNullCount;
        }

        public static int FusedMultiplyAdd(
            ReadOnlySpan<double> a,
            ReadOnlySpan<double> b,
            ReadOnlySpan<double> c,
            Span<double> output)
        {
            if (a.Length != b.Length || a.Length != c.Length)
            {
                throw new ArgumentException("Input column lengths must match.");
            }

            if (output.Length < a.Length)
            {
                throw new ArgumentException("Output span must be at least as long as inputs.", nameof(output));
            }

            int width = Vector<double>.Count;
            int i = 0;
            while (i <= a.Length - width)
            {
                Vector<double> va = new Vector<double>(a.Slice(i, width));
                Vector<double> vb = new Vector<double>(b.Slice(i, width));
                Vector<double> vc = new Vector<double>(c.Slice(i, width));
                Vector<double> res = (va * vb) + vc;
                res.CopyTo(output.Slice(i, width));
                i += width;
            }

            for (; i < a.Length; i++)
            {
                output[i] = (a[i] * b[i]) + c[i];
            }

            return a.Length;
        }

        private static long ApplyInt64ScalarValue(long lhs, long rhs, ArithmeticOp op)
        {
            return op switch
            {
                ArithmeticOp.Add => lhs + rhs,
                ArithmeticOp.Subtract => lhs - rhs,
                ArithmeticOp.Multiply => lhs * rhs,
                ArithmeticOp.Divide => lhs / rhs,
                ArithmeticOp.Modulo => lhs % rhs,
                _ => throw new ArgumentOutOfRangeException(nameof(op), op, "Unsupported arithmetic operator.")
            };
        }

        private static double ApplyDoubleScalarValue(double lhs, double rhs, ArithmeticOp op)
        {
            return op switch
            {
                ArithmeticOp.Add => lhs + rhs,
                ArithmeticOp.Subtract => lhs - rhs,
                ArithmeticOp.Multiply => lhs * rhs,
                ArithmeticOp.Divide => lhs / rhs,
                ArithmeticOp.Modulo => lhs % rhs,
                _ => throw new ArgumentOutOfRangeException(nameof(op), op, "Unsupported arithmetic operator.")
            };
        }

        private static void ValidateLengths(int leftLength, int rightLength, int outputLength)
        {
            if (leftLength != rightLength)
            {
                throw new ArgumentException($"Input column lengths must match ({leftLength} vs {rightLength}).");
            }

            if (outputLength < leftLength)
            {
                throw new ArgumentException($"Output span ({outputLength}) is smaller than input ({leftLength}).");
            }
        }
    }
}
