using System;
using System.Collections.Generic;

namespace Strata.Core.Runtime.ExprEval;

public enum AluNumericOp
{
    Add,
    Subtract,
    Multiply,
    Divide,
    Modulo
}

public enum AluCompareOp
{
    Equal,
    NotEqual,
    LessThan,
    LessThanOrEqual,
    GreaterThan,
    GreaterThanOrEqual
}

public static class NullPropagatingAlu
{
    public static long? Add(long? left, long? right)
    {
        if (left is null || right is null)
        {
            return null;
        }

        return checked(left.Value + right.Value);
    }

    public static long? Subtract(long? left, long? right)
    {
        if (left is null || right is null)
        {
            return null;
        }

        return checked(left.Value - right.Value);
    }

    public static long? Multiply(long? left, long? right)
    {
        if (left is null || right is null)
        {
            return null;
        }

        return checked(left.Value * right.Value);
    }

    public static long? Divide(long? left, long? right)
    {
        if (left is null || right is null)
        {
            return null;
        }

        if (right.Value == 0)
        {
            throw new DivideByZeroException("Integer division by zero in ALU.");
        }

        return checked(left.Value / right.Value);
    }

    public static long? Modulo(long? left, long? right)
    {
        if (left is null || right is null)
        {
            return null;
        }

        if (right.Value == 0)
        {
            throw new DivideByZeroException("Integer modulo by zero in ALU.");
        }

        return left.Value % right.Value;
    }

    public static long? Negate(long? value)
    {
        if (value is null)
        {
            return null;
        }

        return checked(-value.Value);
    }

    public static double? Add(double? left, double? right)
    {
        return left is null || right is null ? null : left.Value + right.Value;
    }

    public static double? Subtract(double? left, double? right)
    {
        return left is null || right is null ? null : left.Value - right.Value;
    }

    public static double? Multiply(double? left, double? right)
    {
        return left is null || right is null ? null : left.Value * right.Value;
    }

    public static double? Divide(double? left, double? right)
    {
        if (left is null || right is null)
        {
            return null;
        }

        if (right.Value == 0.0)
        {
            throw new DivideByZeroException("Floating-point division by zero in ALU.");
        }

        return left.Value / right.Value;
    }

    public static double? SafeDivide(double? left, double? right)
    {
        if (left is null || right is null || right.Value == 0.0)
        {
            return null;
        }

        return left.Value / right.Value;
    }

    public static double? Modulo(double? left, double? right)
    {
        if (left is null || right is null)
        {
            return null;
        }

        if (right.Value == 0.0)
        {
            throw new DivideByZeroException("Floating-point modulo by zero in ALU.");
        }

        return left.Value % right.Value;
    }

    public static double? Negate(double? value)
    {
        return value is null ? null : -value.Value;
    }

    public static long? Evaluate(AluNumericOp op, long? left, long? right)
    {
        return op switch
        {
            AluNumericOp.Add => Add(left, right),
            AluNumericOp.Subtract => Subtract(left, right),
            AluNumericOp.Multiply => Multiply(left, right),
            AluNumericOp.Divide => Divide(left, right),
            AluNumericOp.Modulo => Modulo(left, right),
            _ => throw new ArgumentOutOfRangeException(nameof(op), op, "Unsupported numeric operation.")
        };
    }

    public static double? Evaluate(AluNumericOp op, double? left, double? right)
    {
        return op switch
        {
            AluNumericOp.Add => Add(left, right),
            AluNumericOp.Subtract => Subtract(left, right),
            AluNumericOp.Multiply => Multiply(left, right),
            AluNumericOp.Divide => Divide(left, right),
            AluNumericOp.Modulo => Modulo(left, right),
            _ => throw new ArgumentOutOfRangeException(nameof(op), op, "Unsupported numeric operation.")
        };
    }

    public static object? EvaluateNumericDynamic(AluNumericOp op, object? left, object? right)
    {
        if (left is null || right is null)
        {
            return null;
        }

        if (left is long li && right is long ri)
        {
            return Evaluate(op, li, ri);
        }

        if (left is int ii && right is int ir)
        {
            return Evaluate(op, (long)ii, (long)ir);
        }

        double ld = ConvertToDouble(left);
        double rd = ConvertToDouble(right);
        return Evaluate(op, ld, rd);
    }

    public static bool? And(bool? left, bool? right)
    {
        if (left == false || right == false)
        {
            return false;
        }

        if (left == true && right == true)
        {
            return true;
        }

        return null;
    }

    public static bool? Or(bool? left, bool? right)
    {
        if (left == true || right == true)
        {
            return true;
        }

        if (left == false && right == false)
        {
            return false;
        }

        return null;
    }

    public static bool? Not(bool? value)
    {
        return value is null ? null : !value.Value;
    }

    public static int? CompareValues(object? left, object? right)
    {
        if (left is null || right is null)
        {
            return null;
        }

        if (left is string ls && right is string rs)
        {
            return string.Compare(ls, rs, StringComparison.Ordinal);
        }

        if (left is bool lb && right is bool rb)
        {
            return lb.CompareTo(rb);
        }

        if (IsNumeric(left) && IsNumeric(right))
        {
            if (left is long ll && right is long rl)
            {
                return ll.CompareTo(rl);
            }

            if (left is int li && right is int ri)
            {
                return li.CompareTo(ri);
            }

            double ld = ConvertToDouble(left);
            double rd = ConvertToDouble(right);
            return ld.CompareTo(rd);
        }

        if (left is IComparable comparable && left.GetType() == right.GetType())
        {
            return comparable.CompareTo(right);
        }

        throw new InvalidOperationException(
            $"Cannot compare incompatible operand types '{left.GetType().Name}' and '{right.GetType().Name}'.");
    }

    public static bool? Compare(AluCompareOp op, object? left, object? right)
    {
        int? cmp = CompareValues(left, right);
        if (cmp is null)
        {
            return null;
        }

        return op switch
        {
            AluCompareOp.Equal => cmp.Value == 0,
            AluCompareOp.NotEqual => cmp.Value != 0,
            AluCompareOp.LessThan => cmp.Value < 0,
            AluCompareOp.LessThanOrEqual => cmp.Value <= 0,
            AluCompareOp.GreaterThan => cmp.Value > 0,
            AluCompareOp.GreaterThanOrEqual => cmp.Value >= 0,
            _ => throw new ArgumentOutOfRangeException(nameof(op), op, "Unsupported comparison operation.")
        };
    }

    public static bool IsDistinctFrom(object? left, object? right)
    {
        if (left is null && right is null)
        {
            return false;
        }

        if (left is null || right is null)
        {
            return true;
        }

        return CompareValues(left, right) != 0;
    }

    public static bool IsNotDistinctFrom(object? left, object? right)
    {
        return !IsDistinctFrom(left, right);
    }

    public static bool? Between(object? value, object? low, object? high)
    {
        bool? ge = Compare(AluCompareOp.GreaterThanOrEqual, value, low);
        bool? le = Compare(AluCompareOp.LessThanOrEqual, value, high);
        return And(ge, le);
    }

    public static T? Coalesce<T>(IEnumerable<T?> values) where T : class
    {
        ArgumentNullException.ThrowIfNull(values);
        foreach (T? value in values)
        {
            if (value is not null)
            {
                return value;
            }
        }

        return null;
    }

    public static object? CoalesceObject(object? left, object? right)
    {
        return left ?? right;
    }

    public static object? NullIf(object? left, object? right)
    {
        bool? eq = Compare(AluCompareOp.Equal, left, right);
        return eq == true ? null : left;
    }

    public static string? Concat(string? left, string? right)
    {
        return left is null || right is null ? null : string.Concat(left, right);
    }

    public static int? Length(string? value)
    {
        return value?.Length;
    }

    private static bool IsNumeric(object value)
    {
        return value is sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal;
    }

    private static double ConvertToDouble(object value)
    {
        return value switch
        {
            double d => d,
            float f => f,
            decimal m => (double)m,
            long l => l,
            int i => i,
            short s => s,
            byte b => b,
            sbyte sb => sb,
            uint ui => ui,
            ulong ul => ul,
            ushort us => us,
            _ => throw new InvalidOperationException($"Operand of type '{value.GetType().Name}' is not numeric.")
        };
    }
}
