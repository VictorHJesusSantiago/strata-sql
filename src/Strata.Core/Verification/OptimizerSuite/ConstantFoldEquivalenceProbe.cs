using System;
using System.Collections.Generic;
using System.Globalization;

namespace Strata.Core.Verification.OptimizerSuite;

public abstract record ExprNode;

public sealed record LiteralExpr(double Value) : ExprNode;

public sealed record VariableExpr(string Name) : ExprNode;

public sealed record UnaryExpr(string Operator, ExprNode Operand) : ExprNode;

public sealed record BinaryExpr(string Operator, ExprNode Left, ExprNode Right) : ExprNode;

public sealed record FoldProbeReport(
    string ExpressionText,
    ExprNode Original,
    ExprNode Folded,
    int NodesRemoved,
    int SamplesTested,
    bool AllEquivalent,
    string? CounterExample);

public sealed class ConstantFoldEquivalenceProbe
{
    public ExprNode Fold(ExprNode node)
    {
        ArgumentNullException.ThrowIfNull(node);

        return node switch
        {
            LiteralExpr lit => lit,
            VariableExpr varExpr => varExpr,
            UnaryExpr unary => FoldUnary(unary),
            BinaryExpr binary => FoldBinary(binary),
            _ => throw new NotSupportedException($"Unsupported expression node type: {node.GetType().Name}.")
        };
    }

    public double Evaluate(ExprNode node, IReadOnlyDictionary<string, double> env)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(env);

        return node switch
        {
            LiteralExpr lit => lit.Value,
            VariableExpr varExpr => env.TryGetValue(varExpr.Name, out double val)
                ? val
                : throw new KeyNotFoundException($"Missing variable '{varExpr.Name}' in evaluation environment."),
            UnaryExpr unary => EvalUnary(unary.Operator, Evaluate(unary.Operand, env)),
            BinaryExpr binary => EvalBinary(binary.Operator, Evaluate(binary.Left, env), Evaluate(binary.Right, env)),
            _ => throw new NotSupportedException($"Unsupported expression node type: {node.GetType().Name}.")
        };
    }

    public int CountNodes(ExprNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        return node switch
        {
            LiteralExpr or VariableExpr => 1,
            UnaryExpr unary => 1 + CountNodes(unary.Operand),
            BinaryExpr binary => 1 + CountNodes(binary.Left) + CountNodes(binary.Right),
            _ => 1
        };
    }

    public string Format(ExprNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        return node switch
        {
            LiteralExpr lit => lit.Value.ToString("G", CultureInfo.InvariantCulture),
            VariableExpr varExpr => varExpr.Name,
            UnaryExpr unary => $"({unary.Operator}{Format(unary.Operand)})",
            BinaryExpr binary => $"({Format(binary.Left)} {binary.Operator} {Format(binary.Right)})",
            _ => node.ToString() ?? string.Empty
        };
    }

    public FoldProbeReport ProbeEquivalence(
        ExprNode expression,
        IReadOnlyList<IReadOnlyDictionary<string, double>> samples,
        double tolerance = 1e-9)
    {
        ArgumentNullException.ThrowIfNull(expression);
        ArgumentNullException.ThrowIfNull(samples);
        if (tolerance < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(tolerance), "Tolerance cannot be negative.");
        }

        ExprNode folded = Fold(expression);
        int nodesRemoved = CountNodes(expression) - CountNodes(folded);
        bool equivalent = true;
        string? counterExample = null;

        for (int i = 0; i < samples.Count; i++)
        {
            var env = samples[i];
            double? origVal = null;
            double? foldVal = null;
            string? origErr = null;
            string? foldErr = null;

            try { origVal = Evaluate(expression, env); } catch (Exception ex) { origErr = ex.GetType().Name; }
            try { foldVal = Evaluate(folded, env); } catch (Exception ex) { foldErr = ex.GetType().Name; }

            if (origErr is not null || foldErr is not null)
            {
                if (!string.Equals(origErr, foldErr, StringComparison.Ordinal))
                {
                    equivalent = false;
                    counterExample = $"Sample[{i}]: error mismatch ({origErr ?? "ok"} vs {foldErr ?? "ok"})";
                    break;
                }

                continue;
            }

            if (!ValuesClose(origVal!.Value, foldVal!.Value, tolerance))
            {
                equivalent = false;
                counterExample = $"Sample[{i}]: value mismatch ({origVal.Value} vs {foldVal.Value})";
                break;
            }
        }

        return new FoldProbeReport(
            Format(expression),
            expression,
            folded,
            nodesRemoved,
            samples.Count,
            equivalent,
            counterExample);
    }

    private ExprNode FoldUnary(UnaryExpr unary)
    {
        ExprNode inner = Fold(unary.Operand);
        if (inner is LiteralExpr lit)
        {
            return new LiteralExpr(EvalUnary(unary.Operator, lit.Value));
        }

        if (inner is UnaryExpr nested && nested.Operator == unary.Operator &&
            (unary.Operator == "-" || unary.Operator == "!"))
        {
            return nested.Operand;
        }

        return new UnaryExpr(unary.Operator, inner);
    }

    private ExprNode FoldBinary(BinaryExpr binary)
    {
        ExprNode left = Fold(binary.Left);
        ExprNode right = Fold(binary.Right);

        if (left is LiteralExpr lLit && right is LiteralExpr rLit)
        {
            if ((binary.Operator == "/" || binary.Operator == "%") && Math.Abs(rLit.Value) < double.Epsilon)
            {
                return new BinaryExpr(binary.Operator, left, right);
            }

            return new LiteralExpr(EvalBinary(binary.Operator, lLit.Value, rLit.Value));
        }

        if (binary.Operator == "+" && right is LiteralExpr { Value: 0.0 }) return left;
        if (binary.Operator == "+" && left is LiteralExpr { Value: 0.0 }) return right;
        if (binary.Operator == "-" && right is LiteralExpr { Value: 0.0 }) return left;
        if (binary.Operator == "*" && right is LiteralExpr { Value: 1.0 }) return left;
        if (binary.Operator == "*" && left is LiteralExpr { Value: 1.0 }) return right;
        if (binary.Operator == "/" && right is LiteralExpr { Value: 1.0 }) return left;

        return new BinaryExpr(binary.Operator, left, right);
    }

    private static double EvalUnary(string op, double value)
    {
        return op switch
        {
            "-" => -value,
            "!" => value == 0.0 ? 1.0 : 0.0,
            _ => throw new NotSupportedException($"Unsupported unary operator '{op}'.")
        };
    }

    private static double EvalBinary(string op, double left, double right)
    {
        return op switch
        {
            "+" => left + right,
            "-" => left - right,
            "*" => left * right,
            "/" => right == 0.0 ? throw new DivideByZeroException("Division by zero.") : left / right,
            "%" => right == 0.0 ? throw new DivideByZeroException("Modulo by zero.") : left % right,
            "==" => Math.Abs(left - right) < 1e-12 ? 1.0 : 0.0,
            "!=" => Math.Abs(left - right) >= 1e-12 ? 1.0 : 0.0,
            "<" => left < right ? 1.0 : 0.0,
            ">" => left > right ? 1.0 : 0.0,
            "&&" => left != 0.0 && right != 0.0 ? 1.0 : 0.0,
            "||" => left != 0.0 || right != 0.0 ? 1.0 : 0.0,
            _ => throw new NotSupportedException($"Unsupported binary operator '{op}'.")
        };
    }

    private static bool ValuesClose(double a, double b, double tolerance)
    {
        if (double.IsNaN(a) && double.IsNaN(b)) return true;
        if (double.IsInfinity(a) || double.IsInfinity(b)) return a == b;
        return Math.Abs(a - b) <= tolerance;
    }
}
