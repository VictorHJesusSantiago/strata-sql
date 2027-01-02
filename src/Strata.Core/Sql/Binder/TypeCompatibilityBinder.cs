using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Sql.Binder;

public enum SqlTypeKind
{
    Unknown,
    Null,
    Boolean,
    Int32,
    Int64,
    Decimal,
    Float64,
    Text,
    Date,
    Timestamp,
    Json,
    Binary
}

public enum BinaryOpKind
{
    Add,
    Subtract,
    Multiply,
    Divide,
    Modulo,
    Concat,
    Equal,
    NotEqual,
    LessThan,
    LessOrEqual,
    GreaterThan,
    GreaterOrEqual,
    And,
    Or,
    JsonExtract,
    JsonExtractText
}

public sealed record TypeBindingResult(
    bool IsCompatible,
    SqlTypeKind ResultType,
    bool RequiresLeftCast,
    bool RequiresRightCast,
    string? Diagnostic);

public sealed class TypeCompatibilityBinder
{
    private static int NumericRank(SqlTypeKind type) => type switch
    {
        SqlTypeKind.Int32 => 1,
        SqlTypeKind.Int64 => 2,
        SqlTypeKind.Decimal => 3,
        SqlTypeKind.Float64 => 4,
        _ => 0
    };

    public static bool IsNumeric(SqlTypeKind type) => NumericRank(type) > 0;

    public static bool IsTemporal(SqlTypeKind type) => type is SqlTypeKind.Date or SqlTypeKind.Timestamp;

    public bool CanImplicitlyCast(SqlTypeKind from, SqlTypeKind to)
    {
        if (from == to || from == SqlTypeKind.Null)
        {
            return true;
        }

        if (IsNumeric(from) && IsNumeric(to))
        {
            return NumericRank(from) <= NumericRank(to);
        }

        if (from == SqlTypeKind.Date && to == SqlTypeKind.Timestamp)
        {
            return true;
        }

        return false;
    }

    public SqlTypeKind? GetCommonType(SqlTypeKind left, SqlTypeKind right)
    {
        if (left == right)
        {
            return left;
        }

        if (left == SqlTypeKind.Null)
        {
            return right;
        }

        if (right == SqlTypeKind.Null)
        {
            return left;
        }

        if (IsNumeric(left) && IsNumeric(right))
        {
            return NumericRank(left) >= NumericRank(right) ? left : right;
        }

        if (IsTemporal(left) && IsTemporal(right))
        {
            return SqlTypeKind.Timestamp;
        }

        return null;
    }

    public TypeBindingResult BindBinaryOperator(BinaryOpKind op, SqlTypeKind left, SqlTypeKind right)
    {
        if (op is BinaryOpKind.And or BinaryOpKind.Or)
        {
            return BindLogicalOperator(op, left, right);
        }

        if (op == BinaryOpKind.Concat)
        {
            if (left == SqlTypeKind.Null || right == SqlTypeKind.Null)
            {
                return new TypeBindingResult(true, SqlTypeKind.Text, false, false, null);
            }

            if (left == SqlTypeKind.Text && right == SqlTypeKind.Text)
            {
                return new TypeBindingResult(true, SqlTypeKind.Text, false, false, null);
            }

            return new TypeBindingResult(
                false,
                SqlTypeKind.Unknown,
                false,
                false,
                $"Concatenation operator requires Text operands, got {left} and {right}.");
        }

        if (op is BinaryOpKind.JsonExtract or BinaryOpKind.JsonExtractText)
        {
            if (left != SqlTypeKind.Json && left != SqlTypeKind.Null)
            {
                return new TypeBindingResult(
                    false,
                    SqlTypeKind.Unknown,
                    false,
                    false,
                    $"JSON operator {op} requires Json left operand, got {left}.");
            }

            if (right is not (SqlTypeKind.Text or SqlTypeKind.Int32 or SqlTypeKind.Null))
            {
                return new TypeBindingResult(
                    false,
                    SqlTypeKind.Unknown,
                    false,
                    false,
                    $"JSON operator {op} requires Text or Int32 path operand, got {right}.");
            }

            var result = op == BinaryOpKind.JsonExtract ? SqlTypeKind.Json : SqlTypeKind.Text;
            return new TypeBindingResult(true, result, false, false, null);
        }

        if (op is BinaryOpKind.Add or BinaryOpKind.Subtract or BinaryOpKind.Multiply or BinaryOpKind.Divide or BinaryOpKind.Modulo)
        {
            return BindArithmeticOperator(op, left, right);
        }

        return BindComparisonOperator(op, left, right);
    }

    public TypeBindingResult BindCaseExpression(IEnumerable<SqlTypeKind> branchTypes)
    {
        ArgumentNullException.ThrowIfNull(branchTypes);
        var branches = branchTypes.ToArray();
        if (branches.Length == 0)
        {
            return new TypeBindingResult(false, SqlTypeKind.Unknown, false, false, "CASE expression must have at least one branch.");
        }

        var current = branches[0];
        var anyCast = false;
        for (var i = 1; i < branches.Length; i++)
        {
            var next = branches[i];
            var common = GetCommonType(current, next);
            if (common is null)
            {
                return new TypeBindingResult(
                    false,
                    SqlTypeKind.Unknown,
                    false,
                    false,
                    $"Incompatible CASE branch types: {current} and {next}.");
            }

            if (current != common || next != common)
            {
                anyCast = true;
            }

            current = common.Value;
        }

        return new TypeBindingResult(true, current, anyCast, anyCast, null);
    }

    public IReadOnlyList<TypeBindingResult> BindSetOperation(
        string operationName,
        IReadOnlyList<SqlTypeKind> leftColumns,
        IReadOnlyList<SqlTypeKind> rightColumns)
    {
        ArgumentNullException.ThrowIfNull(leftColumns);
        ArgumentNullException.ThrowIfNull(rightColumns);

        if (leftColumns.Count != rightColumns.Count)
        {
            throw new InvalidOperationException(
                $"{operationName} column count mismatch: left has {leftColumns.Count}, right has {rightColumns.Count}.");
        }

        var results = new List<TypeBindingResult>(leftColumns.Count);
        for (var i = 0; i < leftColumns.Count; i++)
        {
            var left = leftColumns[i];
            var right = rightColumns[i];
            var common = GetCommonType(left, right);
            if (common is null)
            {
                results.Add(new TypeBindingResult(
                    false,
                    SqlTypeKind.Unknown,
                    false,
                    false,
                    $"{operationName} column {i + 1} type mismatch: {left} vs {right}."));
            }
            else
            {
                results.Add(new TypeBindingResult(
                    true,
                    common.Value,
                    left != common.Value && left != SqlTypeKind.Null,
                    right != common.Value && right != SqlTypeKind.Null,
                    null));
            }
        }

        return results;
    }

    public TypeBindingResult BindFunctionCall(string functionName, IReadOnlyList<SqlTypeKind> argTypes)
    {
        if (string.IsNullOrWhiteSpace(functionName))
        {
            throw new ArgumentException("Function name must not be null or whitespace.", nameof(functionName));
        }

        ArgumentNullException.ThrowIfNull(argTypes);
        var upper = functionName.Trim().ToUpperInvariant();

        return upper switch
        {
            "COALESCE" => BindCaseExpression(argTypes),
            "NULLIF" when argTypes.Count == 2 => BindNullIf(argTypes[0], argTypes[1]),
            "JSON_TYPE" when argTypes.Count == 1 && argTypes[0] is SqlTypeKind.Json or SqlTypeKind.Null =>
                new TypeBindingResult(true, SqlTypeKind.Text, false, false, null),
            "JSON_ARRAY" => new TypeBindingResult(true, SqlTypeKind.Json, false, false, null),
            "JSON_OBJECT" when argTypes.Count % 2 == 0 => new TypeBindingResult(true, SqlTypeKind.Json, false, false, null),
            "LENGTH" when argTypes.Count == 1 && argTypes[0] is SqlTypeKind.Text or SqlTypeKind.Binary or SqlTypeKind.Null =>
                new TypeBindingResult(true, SqlTypeKind.Int32, false, false, null),
            "LOWER" or "UPPER" when argTypes.Count == 1 && argTypes[0] is SqlTypeKind.Text or SqlTypeKind.Null =>
                new TypeBindingResult(true, SqlTypeKind.Text, false, false, null),
            "ABS" when argTypes.Count == 1 && (IsNumeric(argTypes[0]) || argTypes[0] == SqlTypeKind.Null) =>
                new TypeBindingResult(true, argTypes[0], false, false, null),
            _ => new TypeBindingResult(
                false,
                SqlTypeKind.Unknown,
                false,
                false,
                $"Function '{upper}' cannot be bound with {argTypes.Count} argument(s) of types [{string.Join(", ", argTypes)}].")
        };
    }

    private TypeBindingResult BindNullIf(SqlTypeKind left, SqlTypeKind right)
    {
        var common = GetCommonType(left, right);
        return common is null
            ? new TypeBindingResult(false, SqlTypeKind.Unknown, false, false, $"NULLIF operands incompatible: {left} and {right}.")
            : new TypeBindingResult(true, left, false, right != common.Value && right != SqlTypeKind.Null, null);
    }

    private static TypeBindingResult BindLogicalOperator(BinaryOpKind op, SqlTypeKind left, SqlTypeKind right)
    {
        if (left is (SqlTypeKind.Boolean or SqlTypeKind.Null) && right is (SqlTypeKind.Boolean or SqlTypeKind.Null))
        {
            return new TypeBindingResult(true, SqlTypeKind.Boolean, false, false, null);
        }

        return new TypeBindingResult(
            false,
            SqlTypeKind.Unknown,
            false,
            false,
            $"Logical operator {op} requires Boolean operands, got {left} and {right}.");
    }

    private TypeBindingResult BindArithmeticOperator(BinaryOpKind op, SqlTypeKind left, SqlTypeKind right)
    {
        if (left == SqlTypeKind.Null || right == SqlTypeKind.Null)
        {
            var nonNull = left == SqlTypeKind.Null ? right : left;
            if (nonNull == SqlTypeKind.Null || IsNumeric(nonNull))
            {
                return new TypeBindingResult(true, nonNull, false, false, null);
            }
        }

        if (!IsNumeric(left) || !IsNumeric(right))
        {
            return new TypeBindingResult(
                false,
                SqlTypeKind.Unknown,
                false,
                false,
                $"Arithmetic operator {op} requires numeric operands, got {left} and {right}.");
        }

        var common = GetCommonType(left, right)!.Value;
        var resultType = op == BinaryOpKind.Divide && common is SqlTypeKind.Int32 or SqlTypeKind.Int64
            ? SqlTypeKind.Float64
            : common;

        return new TypeBindingResult(
            true,
            resultType,
            left != resultType,
            right != resultType,
            null);
    }

    private TypeBindingResult BindComparisonOperator(BinaryOpKind op, SqlTypeKind left, SqlTypeKind right)
    {
        var common = GetCommonType(left, right);
        if (common is null)
        {
            return new TypeBindingResult(
                false,
                SqlTypeKind.Unknown,
                false,
                false,
                $"Comparison operator {op} cannot compare {left} with {right}.");
        }

        return new TypeBindingResult(
            true,
            SqlTypeKind.Boolean,
            left != common.Value && left != SqlTypeKind.Null,
            right != common.Value && right != SqlTypeKind.Null,
            null);
    }
}
