using System;
using System.Collections.Generic;
using System.Globalization;

namespace Strata.Core.Programmability.Udf;

public enum LambdaOperator
{
    Add,
    Subtract,
    Multiply,
    Divide,
    Modulo,
    Equal,
    NotEqual,
    LessThan,
    LessOrEqual,
    GreaterThan,
    GreaterOrEqual,
    And,
    Or,
    Coalesce,
    Concat
}

public enum LambdaUnaryOperator
{
    Negate,
    Not,
    IsNull,
    IsNotNull
}

public abstract record LambdaExpr;

public sealed record LiteralExpr(object? Value) : LambdaExpr;

public sealed record ParamExpr(string Name) : LambdaExpr;

public sealed record UnaryExpr(LambdaUnaryOperator Operator, LambdaExpr Operand) : LambdaExpr;

public sealed record BinaryExpr(LambdaOperator Operator, LambdaExpr Left, LambdaExpr Right) : LambdaExpr;

public sealed record ConditionalExpr(LambdaExpr Condition, LambdaExpr WhenTrue, LambdaExpr WhenFalse) : LambdaExpr;

public sealed record BoundLambda(
    IReadOnlyList<string> Parameters,
    LambdaExpr Body,
    IReadOnlySet<string> ReferencedParameters,
    Func<IReadOnlyDictionary<string, object?>, object?> Evaluator);

public sealed class LambdaExpressionBinder
{
    public BoundLambda Bind(
        IReadOnlyList<string> parameters,
        LambdaExpr body,
        IReadOnlyDictionary<string, object?>? outerScope = null)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(body);

        var paramSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var normalizedParams = new List<string>(parameters.Count);

        foreach (string parameter in parameters)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(parameter);
            if (!paramSet.Add(parameter))
            {
                throw new ArgumentException($"Duplicate lambda parameter '{parameter}'.");
            }
            normalizedParams.Add(parameter);
        }

        IReadOnlySet<string> referenced = CollectParameters(body);
        var captured = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        foreach (string identifier in referenced)
        {
            if (paramSet.Contains(identifier))
            {
                continue;
            }

            if (outerScope is not null && outerScope.TryGetValue(identifier, out object? outerValue))
            {
                captured[identifier] = outerValue;
                continue;
            }

            throw new InvalidOperationException(
                $"Unbound identifier '{identifier}' in lambda expression.");
        }

        LambdaExpr folded = FoldConstants(body);

        object? Evaluator(IReadOnlyDictionary<string, object?> arguments)
        {
            ArgumentNullException.ThrowIfNull(arguments);
            var env = new Dictionary<string, object?>(captured, StringComparer.OrdinalIgnoreCase);
            foreach (string param in normalizedParams)
            {
                if (!arguments.TryGetValue(param, out object? argValue))
                {
                    throw new ArgumentException($"Missing argument for lambda parameter '{param}'.");
                }
                env[param] = argValue;
            }

            return Evaluate(folded, env);
        }

        return new BoundLambda(normalizedParams, folded, referenced, Evaluator);
    }

    public static IReadOnlySet<string> CollectParameters(LambdaExpr expr)
    {
        ArgumentNullException.ThrowIfNull(expr);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectRecursive(expr, names);
        return names;
    }

    public static LambdaExpr FoldConstants(LambdaExpr expr)
    {
        ArgumentNullException.ThrowIfNull(expr);

        return expr switch
        {
            LiteralExpr or ParamExpr => expr,
            UnaryExpr unary => FoldUnary(unary),
            BinaryExpr binary => FoldBinary(binary),
            ConditionalExpr conditional => FoldConditional(conditional),
            _ => throw new NotSupportedException($"Unsupported expression node '{expr.GetType().Name}'.")
        };
    }

    public static object? Evaluate(LambdaExpr expr, IReadOnlyDictionary<string, object?> environment)
    {
        ArgumentNullException.ThrowIfNull(expr);
        ArgumentNullException.ThrowIfNull(environment);

        return expr switch
        {
            LiteralExpr literal => literal.Value,
            ParamExpr param => ResolveParam(param, environment),
            UnaryExpr unary => EvaluateUnary(unary.Operator, Evaluate(unary.Operand, environment)),
            BinaryExpr binary => EvaluateBinary(binary, environment),
            ConditionalExpr conditional => EvaluateConditional(conditional, environment),
            _ => throw new NotSupportedException($"Unsupported expression node '{expr.GetType().Name}'.")
        };
    }

    private static void CollectRecursive(LambdaExpr expr, HashSet<string> names)
    {
        switch (expr)
        {
            case ParamExpr param:
                names.Add(param.Name);
                break;
            case UnaryExpr unary:
                CollectRecursive(unary.Operand, names);
                break;
            case BinaryExpr binary:
                CollectRecursive(binary.Left, names);
                CollectRecursive(binary.Right, names);
                break;
            case ConditionalExpr conditional:
                CollectRecursive(conditional.Condition, names);
                CollectRecursive(conditional.WhenTrue, names);
                CollectRecursive(conditional.WhenFalse, names);
                break;
        }
    }

    private static LambdaExpr FoldUnary(UnaryExpr unary)
    {
        LambdaExpr operand = FoldConstants(unary.Operand);
        if (operand is LiteralExpr lit)
        {
            return new LiteralExpr(EvaluateUnary(unary.Operator, lit.Value));
        }
        return new UnaryExpr(unary.Operator, operand);
    }

    private static LambdaExpr FoldBinary(BinaryExpr binary)
    {
        LambdaExpr left = FoldConstants(binary.Left);
        LambdaExpr right = FoldConstants(binary.Right);

        if (left is LiteralExpr leftLit && right is LiteralExpr rightLit)
        {
            bool isDivByZero = binary.Operator is LambdaOperator.Divide or LambdaOperator.Modulo
                && rightLit.Value is not null
                && ToDouble(rightLit.Value) == 0.0;
            if (!isDivByZero)
            {
                return new LiteralExpr(ApplyBinaryValues(binary.Operator, leftLit.Value, rightLit.Value));
            }
        }

        return new BinaryExpr(binary.Operator, left, right);
    }

    private static LambdaExpr FoldConditional(ConditionalExpr conditional)
    {
        LambdaExpr cond = FoldConstants(conditional.Condition);
        LambdaExpr whenTrue = FoldConstants(conditional.WhenTrue);
        LambdaExpr whenFalse = FoldConstants(conditional.WhenFalse);

        if (cond is LiteralExpr condLit)
        {
            return ToNullableBool(condLit.Value) == true ? whenTrue : whenFalse;
        }

        return new ConditionalExpr(cond, whenTrue, whenFalse);
    }

    private static object? ResolveParam(ParamExpr param, IReadOnlyDictionary<string, object?> environment)
    {
        if (!environment.TryGetValue(param.Name, out object? value))
        {
            throw new InvalidOperationException($"Parameter '{param.Name}' is not present in evaluation scope.");
        }
        return value;
    }

    private static object? EvaluateConditional(ConditionalExpr conditional, IReadOnlyDictionary<string, object?> environment)
    {
        bool? condition = ToNullableBool(Evaluate(conditional.Condition, environment));
        return condition == true
            ? Evaluate(conditional.WhenTrue, environment)
            : Evaluate(conditional.WhenFalse, environment);
    }

    private static object? EvaluateUnary(LambdaUnaryOperator op, object? value) => op switch
    {
        LambdaUnaryOperator.IsNull => value is null,
        LambdaUnaryOperator.IsNotNull => value is not null,
        LambdaUnaryOperator.Negate => value is null ? null : -ToDouble(value),
        LambdaUnaryOperator.Not => value is null ? null : !ToNullableBool(value)!.Value,
        _ => throw new NotSupportedException($"Unsupported unary operator '{op}'.")
    };

    private static object? EvaluateBinary(BinaryExpr binary, IReadOnlyDictionary<string, object?> environment)
    {
        object? left = Evaluate(binary.Left, environment);
        if (binary.Operator == LambdaOperator.Coalesce && left is not null)
        {
            return left;
        }

        object? right = Evaluate(binary.Right, environment);
        return ApplyBinaryValues(binary.Operator, left, right);
    }

    private static object? ApplyBinaryValues(LambdaOperator op, object? left, object? right)
    {
        if (op == LambdaOperator.Coalesce)
        {
            return left ?? right;
        }

        if (op == LambdaOperator.Concat)
        {
            if (left is null || right is null)
            {
                return null;
            }
            return string.Concat(Convert.ToString(left, CultureInfo.InvariantCulture), Convert.ToString(right, CultureInfo.InvariantCulture));
        }

        if (op == LambdaOperator.And)
        {
            bool? l = ToNullableBool(left);
            bool? r = ToNullableBool(right);
            if (l == false || r == false)
            {
                return false;
            }
            return l == true && r == true ? true : null;
        }

        if (op == LambdaOperator.Or)
        {
            bool? l = ToNullableBool(left);
            bool? r = ToNullableBool(right);
            if (l == true || r == true)
            {
                return true;
            }
            return l == false && r == false ? false : null;
        }

        if (left is null || right is null)
        {
            return null;
        }

        return op switch
        {
            LambdaOperator.Add => ToDouble(left) + ToDouble(right),
            LambdaOperator.Subtract => ToDouble(left) - ToDouble(right),
            LambdaOperator.Multiply => ToDouble(left) * ToDouble(right),
            LambdaOperator.Divide => DivideChecked(ToDouble(left), ToDouble(right)),
            LambdaOperator.Modulo => ModuloChecked(ToDouble(left), ToDouble(right)),
            LambdaOperator.Equal => CompareValues(left, right) == 0,
            LambdaOperator.NotEqual => CompareValues(left, right) != 0,
            LambdaOperator.LessThan => CompareValues(left, right) < 0,
            LambdaOperator.LessOrEqual => CompareValues(left, right) <= 0,
            LambdaOperator.GreaterThan => CompareValues(left, right) > 0,
            LambdaOperator.GreaterOrEqual => CompareValues(left, right) >= 0,
            _ => throw new NotSupportedException($"Unsupported binary operator '{op}'.")
        };
    }

    private static double DivideChecked(double left, double right)
    {
        if (right == 0.0)
        {
            throw new DivideByZeroException("Division by zero in lambda expression.");
        }
        return left / right;
    }

    private static double ModuloChecked(double left, double right)
    {
        if (right == 0.0)
        {
            throw new DivideByZeroException("Modulo by zero in lambda expression.");
        }
        return left % right;
    }

    private static double ToDouble(object value) => value switch
    {
        double d => d,
        float f => f,
        int i => i,
        long l => l,
        short s => s,
        decimal m => (double)m,
        _ => throw new InvalidOperationException($"Expected numeric operand but received '{value.GetType().Name}'.")
    };

    private static bool? ToNullableBool(object? value) => value switch
    {
        null => null,
        bool b => b,
        _ => throw new InvalidOperationException($"Expected boolean operand but received '{value.GetType().Name}'.")
    };

    private static int CompareValues(object left, object right)
    {
        if (left is string ls && right is string rs)
        {
            return string.Compare(ls, rs, StringComparison.Ordinal);
        }

        if (left is bool lb && right is bool rb)
        {
            return lb.CompareTo(rb);
        }

        return ToDouble(left).CompareTo(ToDouble(right));
    }
}
