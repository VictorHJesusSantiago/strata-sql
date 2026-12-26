using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Strata.Core.Catalog;
using Strata.Core.Engine;
using Strata.Core.Storage;

namespace Strata.Core.DataTypes.Misc;

public enum SqlTypeKind
{
    Null = 0,
    Boolean = 1,
    Int32 = 2,
    Int64 = 3,
    Float64 = 4,
    Decimal128 = 5,
    Text = 6,
    Blob = 7,
    BitString = 8,
    Uuid = 9,
    Date = 10,
    Time = 11,
    Timestamp = 12,
    TimestampTz = 13,
    Interval = 14,
    Jsonb = 15,
    Enum = 16
}

public enum CoercionContext
{
    Implicit = 1,
    Assignment = 2,
    Explicit = 3
}

public enum CoercionSafety
{
    Identity = 0,
    Lossless = 1,
    MayTruncateOrRound = 2,
    FormatValidated = 3,
    Forbidden = 4
}

public sealed record CoercionDecision(
    SqlTypeKind SourceType,
    SqlTypeKind TargetType,
    CoercionContext RequiredContext,
    CoercionSafety Safety,
    int ImplicitCost,
    string Notes)
{
    public bool IsAllowedIn(CoercionContext context)
    {
        return Safety != CoercionSafety.Forbidden && RequiredContext <= context;
    }
}

/// <summary>
/// Matriz de coerção e promoção de tipos SQL estendidos, cobrindo casts implícitos,
/// de atribuição e explícitos, inferência de supertipo comum e compatibilidade de operadores.
/// </summary>
public sealed class TypeCoercionMatrix
{
    private static readonly SqlTypeKind[] AllKinds = Enum.GetValues<SqlTypeKind>();

    public CoercionDecision GetRule(SqlTypeKind source, SqlTypeKind target)
    {
        if (source == target)
        {
            return new CoercionDecision(source, target, CoercionContext.Implicit, CoercionSafety.Identity, 0, "Identidade exata de tipo.");
        }
        if (target == SqlTypeKind.Null)
        {
            return Forbidden(source, target, "Não é permitido converter para NULL não tipado.");
        }
        if (source == SqlTypeKind.Null)
        {
            return new CoercionDecision(source, target, CoercionContext.Implicit, CoercionSafety.Lossless, 1, "NULL implícito compatível com qualquer tipo alvo.");
        }

        if (TryGetNumericDecision(source, target, out CoercionDecision? numeric))
        {
            return numeric;
        }
        if (TryGetTemporalDecision(source, target, out CoercionDecision? temporal))
        {
            return temporal;
        }
        if (TryGetTextAndMiscDecision(source, target, out CoercionDecision? misc))
        {
            return misc;
        }

        return Forbidden(source, target, $"Conversão de {source} para {target} é incompatível.");
    }

    public bool CanCoerce(SqlTypeKind source, SqlTypeKind target, CoercionContext context)
    {
        return GetRule(source, target).IsAllowedIn(context);
    }

    public IReadOnlyList<SqlTypeKind> GetAllowedTargets(SqlTypeKind source, CoercionContext context)
    {
        List<SqlTypeKind> allowed = new();
        foreach (SqlTypeKind candidate in AllKinds)
        {
            if (candidate != SqlTypeKind.Null && CanCoerce(source, candidate, context))
            {
                allowed.Add(candidate);
            }
        }
        return allowed;
    }

    public bool TryResolveCommonSupertype(
        IReadOnlyList<SqlTypeKind> candidateTypes,
        out SqlTypeKind commonType,
        SqlTypeKind allNullFallback = SqlTypeKind.Text)
    {
        ArgumentNullException.ThrowIfNull(candidateTypes);
        if (candidateTypes.Count == 0)
        {
            commonType = SqlTypeKind.Null;
            return false;
        }

        List<SqlTypeKind> nonNull = new(candidateTypes.Count);
        foreach (SqlTypeKind t in candidateTypes)
        {
            if (t != SqlTypeKind.Null && !nonNull.Contains(t))
            {
                nonNull.Add(t);
            }
        }

        if (nonNull.Count == 0)
        {
            commonType = allNullFallback;
            return true;
        }
        if (nonNull.Count == 1)
        {
            commonType = nonNull[0];
            return true;
        }

        SqlTypeKind? bestCandidate = null;
        int bestCost = int.MaxValue;
        foreach (SqlTypeKind target in nonNull)
        {
            int totalCost = 0;
            bool allMatch = true;
            foreach (SqlTypeKind src in nonNull)
            {
                CoercionDecision rule = GetRule(src, target);
                if (!rule.IsAllowedIn(CoercionContext.Implicit))
                {
                    allMatch = false;
                    break;
                }
                totalCost += rule.ImplicitCost;
            }

            if (allMatch && totalCost < bestCost)
            {
                bestCost = totalCost;
                bestCandidate = target;
            }
        }

        if (bestCandidate.HasValue)
        {
            commonType = bestCandidate.Value;
            return true;
        }

        commonType = SqlTypeKind.Null;
        return false;
    }

    public SqlTypeKind ResolveCommonSupertypeOrThrow(
        IReadOnlyList<SqlTypeKind> candidateTypes,
        SqlTypeKind allNullFallback = SqlTypeKind.Text)
    {
        if (!TryResolveCommonSupertype(candidateTypes, out SqlTypeKind resolved, allNullFallback))
        {
            throw new StrataStorageException(
                "ST3801",
                $"Tipos incompatíveis para inferência comum: [{string.Join(", ", candidateTypes)}].");
        }
        return resolved;
    }

    public SqlTypeKind ResolveBinaryOperatorResult(string op, SqlTypeKind left, SqlTypeKind right)
    {
        if (string.IsNullOrWhiteSpace(op))
        {
            throw new StrataStorageException("ST3803", "Operador binário não pode ser vazio.");
        }

        string normalizedOp = op.Trim();
        if (normalizedOp is "=" or "!=" or "<>" or "<" or "<=" or ">" or ">=")
        {
            if (left == SqlTypeKind.Jsonb || right == SqlTypeKind.Jsonb)
            {
                if (normalizedOp is not ("=" or "!=" or "<>"))
                {
                    throw new StrataStorageException("ST3803", $"Operador de ordem '{normalizedOp}' não é suportado para JSONB.");
                }
            }

            _ = ResolveCommonSupertypeOrThrow([left, right]);
            return SqlTypeKind.Boolean;
        }

        if (normalizedOp == "||")
        {
            if ((left == SqlTypeKind.Blob || left == SqlTypeKind.Null) && (right == SqlTypeKind.Blob || right == SqlTypeKind.Null)
                && (left == SqlTypeKind.Blob || right == SqlTypeKind.Blob))
            {
                return SqlTypeKind.Blob;
            }
            if ((left == SqlTypeKind.BitString || left == SqlTypeKind.Null) && (right == SqlTypeKind.BitString || right == SqlTypeKind.Null)
                && (left == SqlTypeKind.BitString || right == SqlTypeKind.BitString))
            {
                return SqlTypeKind.BitString;
            }
            if (CanCoerce(left, SqlTypeKind.Text, CoercionContext.Assignment) && CanCoerce(right, SqlTypeKind.Text, CoercionContext.Assignment)
                && left != SqlTypeKind.Blob && right != SqlTypeKind.Blob)
            {
                return SqlTypeKind.Text;
            }
            throw new StrataStorageException("ST3803", $"Operador '||' incompatível entre {left} e {right}.");
        }

        if (normalizedOp is "&" or "|" or "^" or "<<" or ">>")
        {
            if (normalizedOp is "<<" or ">>")
            {
                if ((left is SqlTypeKind.BitString or SqlTypeKind.Int32 or SqlTypeKind.Int64) && (right is SqlTypeKind.Int32 or SqlTypeKind.Int64))
                {
                    return left;
                }
                throw new StrataStorageException("ST3803", $"Deslocamento '{normalizedOp}' incompatível entre {left} e {right}.");
            }

            SqlTypeKind commonBit = ResolveCommonSupertypeOrThrow([left, right]);
            if (commonBit is SqlTypeKind.Int32 or SqlTypeKind.Int64 or SqlTypeKind.BitString)
            {
                return commonBit;
            }
            throw new StrataStorageException("ST3803", $"Operador bit a bit '{normalizedOp}' exige tipos inteiros ou BIT, obtido {left} e {right}.");
        }

        if (normalizedOp is "+" or "-" or "*" or "/" or "%")
        {
            if (TryResolveTemporalArithmetic(normalizedOp, left, right, out SqlTypeKind temporalResult))
            {
                return temporalResult;
            }

            if (IsNumericType(left) && IsNumericType(right))
            {
                SqlTypeKind commonNum = ResolveCommonSupertypeOrThrow([left, right]);
                if (normalizedOp == "%" && commonNum == SqlTypeKind.Float64)
                {
                    throw new StrataStorageException("ST3803", "Operador módulo '%' requer tipos exatos (INT, BIGINT ou DECIMAL).");
                }
                return commonNum;
            }

            if (left == SqlTypeKind.Null && IsNumericType(right))
            {
                return right;
            }
            if (right == SqlTypeKind.Null && IsNumericType(left))
            {
                return left;
            }

            throw new StrataStorageException("ST3803", $"Operador aritmético '{normalizedOp}' incompatível entre {left} e {right}.");
        }

        throw new StrataStorageException("ST3803", $"Operador binário desconhecido: '{op}'.");
    }

    public static SqlTypeKind FromColumnType(ColumnType columnType) => columnType switch
    {
        ColumnType.Int => SqlTypeKind.Int64,
        ColumnType.Text => SqlTypeKind.Text,
        ColumnType.Real => SqlTypeKind.Float64,
        ColumnType.Bool => SqlTypeKind.Boolean,
        _ => throw new StrataStorageException("ST3805", $"ColumnType '{columnType}' não mapeado na matriz.")
    };

    public static ColumnType ToColumnType(SqlTypeKind kind) => kind switch
    {
        SqlTypeKind.Int32 or SqlTypeKind.Int64 => ColumnType.Int,
        SqlTypeKind.Float64 => ColumnType.Real,
        SqlTypeKind.Boolean => ColumnType.Bool,
        SqlTypeKind.Text => ColumnType.Text,
        _ => throw new StrataStorageException("ST3805", $"Tipo estendido {kind} não possui mapeamento direto no ColumnType legado.")
    };

    public DbValue CoerceDbValue(DbValue value, SqlTypeKind targetType, CoercionContext context)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (targetType == SqlTypeKind.Null)
        {
            throw new StrataStorageException("ST3802", "Tipo alvo de coerção não pode ser Null.");
        }

        ColumnType targetColumnType = ToColumnType(targetType);
        if (value.IsNull)
        {
            return DbValue.Null(targetColumnType);
        }

        SqlTypeKind sourceKind = FromColumnType(value.Type);
        if (!CanCoerce(sourceKind, targetType, context))
        {
            throw new StrataStorageException(
                "ST3802",
                $"Coerção de {sourceKind} para {targetType} não permitida no contexto {context}.");
        }

        return targetType switch
        {
            SqlTypeKind.Int32 => CoerceToInt32(value, sourceKind),
            SqlTypeKind.Int64 => CoerceToInt64(value, sourceKind),
            SqlTypeKind.Float64 => CoerceToFloat64(value, sourceKind),
            SqlTypeKind.Boolean => CoerceToBoolean(value, sourceKind),
            SqlTypeKind.Text => DbValue.FromText(value.FormatDisplay()),
            _ => throw new StrataStorageException("ST3805", $"Execução em DbValue indisponível para {targetType}.")
        };
    }

    private static DbValue CoerceToInt32(DbValue value, SqlTypeKind sourceKind)
    {
        long v = CoerceToInt64(value, sourceKind).IntValue;
        if (v < int.MinValue || v > int.MaxValue)
        {
            throw new StrataStorageException("ST3804", $"Valor {v} excede faixa de INT32.");
        }
        return DbValue.FromInt(v);
    }

    private static DbValue CoerceToInt64(DbValue value, SqlTypeKind sourceKind)
    {
        switch (sourceKind)
        {
            case SqlTypeKind.Int64:
                return value;
            case SqlTypeKind.Boolean:
                return DbValue.FromInt(value.BoolValue ? 1L : 0L);
            case SqlTypeKind.Float64:
                if (double.IsNaN(value.RealValue) || double.IsInfinity(value.RealValue))
                {
                    throw new StrataStorageException("ST3804", "Não é possível converter NaN ou Infinito para inteiro.");
                }
                double truncated = Math.Truncate(value.RealValue);
                if (truncated < long.MinValue || truncated >= 9223372036854775808.0)
                {
                    throw new StrataStorageException("ST3804", $"Valor real {value.RealValue} excede faixa de INT64.");
                }
                return DbValue.FromInt((long)truncated);
            case SqlTypeKind.Text:
                if (!long.TryParse((value.TextValue ?? string.Empty).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed))
                {
                    throw new StrataStorageException("ST3804", $"Texto '{value.TextValue}' inválido para conversão inteira.");
                }
                return DbValue.FromInt(parsed);
            default:
                throw new StrataStorageException("ST3804", $"Conversão para INT64 não suportada a partir de {sourceKind}.");
        }
    }

    private static DbValue CoerceToFloat64(DbValue value, SqlTypeKind sourceKind) => sourceKind switch
    {
        SqlTypeKind.Float64 => value,
        SqlTypeKind.Int64 => DbValue.FromReal(value.IntValue),
        SqlTypeKind.Text => double.TryParse((value.TextValue ?? string.Empty).Trim(), NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out double d)
            ? DbValue.FromReal(d)
            : throw new StrataStorageException("ST3804", $"Texto '{value.TextValue}' inválido para conversão real."),
        _ => throw new StrataStorageException("ST3804", $"Conversão para FLOAT64 não suportada a partir de {sourceKind}.")
    };

    private static DbValue CoerceToBoolean(DbValue value, SqlTypeKind sourceKind)
    {
        switch (sourceKind)
        {
            case SqlTypeKind.Boolean:
                return value;
            case SqlTypeKind.Int64:
                return DbValue.FromBool(value.IntValue != 0);
            case SqlTypeKind.Text:
                string norm = (value.TextValue ?? string.Empty).Trim().ToUpperInvariant();
                return norm switch
                {
                    "TRUE" or "T" or "1" or "YES" or "ON" => DbValue.FromBool(true),
                    "FALSE" or "F" or "0" or "NO" or "OFF" => DbValue.FromBool(false),
                    _ => throw new StrataStorageException("ST3804", $"Texto '{value.TextValue}' inválido para BOOLEAN.")
                };
            default:
                throw new StrataStorageException("ST3804", $"Conversão para BOOLEAN não suportada a partir de {sourceKind}.");
        }
    }

    private static bool TryGetNumericDecision(
        SqlTypeKind source,
        SqlTypeKind target,
        [NotNullWhen(true)] out CoercionDecision? decision)
    {
        if (!IsNumericType(source) || !IsNumericType(target))
        {
            decision = null;
            return false;
        }

        int srcRank = NumericRank(source);
        int dstRank = NumericRank(target);
        if (srcRank < dstRank)
        {
            bool mayRound = (source == SqlTypeKind.Int64 || source == SqlTypeKind.Decimal128) && target == SqlTypeKind.Float64;
            decision = new CoercionDecision(
                source,
                target,
                CoercionContext.Implicit,
                mayRound ? CoercionSafety.MayTruncateOrRound : CoercionSafety.Lossless,
                dstRank - srcRank,
                "Promoção numérica implícita.");
            return true;
        }

        decision = new CoercionDecision(
            source,
            target,
            CoercionContext.Assignment,
            CoercionSafety.MayTruncateOrRound,
            10 + (srcRank - dstRank),
            "Redução numérica requer atribuição ou CAST explícito.");
        return true;
    }

    private static bool TryGetTemporalDecision(
        SqlTypeKind source,
        SqlTypeKind target,
        [NotNullWhen(true)] out CoercionDecision? decision)
    {
        if (source == SqlTypeKind.Date && target == SqlTypeKind.Timestamp)
        {
            decision = new CoercionDecision(source, target, CoercionContext.Implicit, CoercionSafety.Lossless, 1, "Promoção DATE -> TIMESTAMP.");
            return true;
        }
        if (source == SqlTypeKind.Date && target == SqlTypeKind.TimestampTz)
        {
            decision = new CoercionDecision(source, target, CoercionContext.Implicit, CoercionSafety.Lossless, 2, "Promoção DATE -> TIMESTAMPTZ.");
            return true;
        }
        if (source == SqlTypeKind.Timestamp && target == SqlTypeKind.TimestampTz)
        {
            decision = new CoercionDecision(source, target, CoercionContext.Implicit, CoercionSafety.Lossless, 1, "Promoção TIMESTAMP -> TIMESTAMPTZ.");
            return true;
        }
        if ((source is SqlTypeKind.Timestamp or SqlTypeKind.TimestampTz) && target is SqlTypeKind.Date or SqlTypeKind.Time)
        {
            decision = new CoercionDecision(source, target, CoercionContext.Assignment, CoercionSafety.MayTruncateOrRound, 10, "Extração temporal por atribuição.");
            return true;
        }
        if (source == SqlTypeKind.TimestampTz && target == SqlTypeKind.Timestamp)
        {
            decision = new CoercionDecision(source, target, CoercionContext.Assignment, CoercionSafety.MayTruncateOrRound, 10, "Remoção de fuso por atribuição.");
            return true;
        }

        decision = null;
        return false;
    }

    private static bool TryGetTextAndMiscDecision(
        SqlTypeKind source,
        SqlTypeKind target,
        [NotNullWhen(true)] out CoercionDecision? decision)
    {
        if (source == SqlTypeKind.Enum && target == SqlTypeKind.Text)
        {
            decision = new CoercionDecision(source, target, CoercionContext.Assignment, CoercionSafety.Lossless, 5, "ENUM para TEXT.");
            return true;
        }
        if (target == SqlTypeKind.Text)
        {
            CoercionContext ctx = source == SqlTypeKind.Blob ? CoercionContext.Explicit : CoercionContext.Assignment;
            CoercionSafety safety = source == SqlTypeKind.Blob ? CoercionSafety.FormatValidated : CoercionSafety.Lossless;
            decision = new CoercionDecision(source, target, ctx, safety, 8, "Formatação textual.");
            return true;
        }
        if (source == SqlTypeKind.Text && target != SqlTypeKind.Null)
        {
            CoercionContext ctx = target == SqlTypeKind.Enum ? CoercionContext.Assignment : CoercionContext.Explicit;
            decision = new CoercionDecision(source, target, ctx, CoercionSafety.FormatValidated, 20, "Parsing validado a partir de TEXT.");
            return true;
        }
        if (source == SqlTypeKind.Boolean && target is SqlTypeKind.Int32 or SqlTypeKind.Int64)
        {
            decision = new CoercionDecision(source, target, CoercionContext.Explicit, CoercionSafety.Lossless, 15, "CAST explícito BOOLEAN -> inteiro.");
            return true;
        }
        if (source is SqlTypeKind.Int32 or SqlTypeKind.Int64 && target == SqlTypeKind.Boolean)
        {
            decision = new CoercionDecision(source, target, CoercionContext.Explicit, CoercionSafety.MayTruncateOrRound, 15, "CAST explícito inteiro -> BOOLEAN.");
            return true;
        }
        if ((source is SqlTypeKind.Int32 or SqlTypeKind.Int64 && target == SqlTypeKind.BitString)
            || (source == SqlTypeKind.BitString && target is SqlTypeKind.Int32 or SqlTypeKind.Int64))
        {
            decision = new CoercionDecision(source, target, CoercionContext.Explicit, CoercionSafety.MayTruncateOrRound, 15, "CAST explícito entre inteiro e BIT.");
            return true;
        }
        if ((source == SqlTypeKind.Blob && target == SqlTypeKind.BitString)
            || (source == SqlTypeKind.BitString && target == SqlTypeKind.Blob))
        {
            decision = new CoercionDecision(source, target, CoercionContext.Explicit, CoercionSafety.Lossless, 15, "CAST explícito entre BLOB e BIT.");
            return true;
        }
        if ((source == SqlTypeKind.Blob && target == SqlTypeKind.Uuid)
            || (source == SqlTypeKind.Uuid && target == SqlTypeKind.Blob))
        {
            decision = new CoercionDecision(source, target, CoercionContext.Explicit, CoercionSafety.FormatValidated, 15, "Conversão big-endian 16 bytes BLOB <-> UUID.");
            return true;
        }

        decision = null;
        return false;
    }

    private static bool TryResolveTemporalArithmetic(string op, SqlTypeKind left, SqlTypeKind right, out SqlTypeKind result)
    {
        if (op == "+" && ((left is SqlTypeKind.Date or SqlTypeKind.Timestamp or SqlTypeKind.TimestampTz && right == SqlTypeKind.Interval)
            || (right is SqlTypeKind.Date or SqlTypeKind.Timestamp or SqlTypeKind.TimestampTz && left == SqlTypeKind.Interval)))
        {
            SqlTypeKind baseKind = left == SqlTypeKind.Interval ? right : left;
            result = baseKind == SqlTypeKind.Date ? SqlTypeKind.Timestamp : baseKind;
            return true;
        }
        if (op == "+" && left == SqlTypeKind.Interval && right == SqlTypeKind.Interval)
        {
            result = SqlTypeKind.Interval;
            return true;
        }
        if (op == "-" && left is SqlTypeKind.Date or SqlTypeKind.Timestamp or SqlTypeKind.TimestampTz && right == SqlTypeKind.Interval)
        {
            result = left == SqlTypeKind.Date ? SqlTypeKind.Timestamp : left;
            return true;
        }
        if (op == "-" && left == right && left is SqlTypeKind.Date or SqlTypeKind.Timestamp or SqlTypeKind.TimestampTz or SqlTypeKind.Time or SqlTypeKind.Interval)
        {
            result = SqlTypeKind.Interval;
            return true;
        }

        result = SqlTypeKind.Null;
        return false;
    }

    private static bool IsNumericType(SqlTypeKind kind)
    {
        return kind is SqlTypeKind.Int32 or SqlTypeKind.Int64 or SqlTypeKind.Decimal128 or SqlTypeKind.Float64;
    }

    private static int NumericRank(SqlTypeKind kind) => kind switch
    {
        SqlTypeKind.Int32 => 1,
        SqlTypeKind.Int64 => 2,
        SqlTypeKind.Decimal128 => 3,
        SqlTypeKind.Float64 => 4,
        _ => 0
    };

    private static CoercionDecision Forbidden(SqlTypeKind source, SqlTypeKind target, string notes)
    {
        return new CoercionDecision(source, target, CoercionContext.Explicit, CoercionSafety.Forbidden, int.MaxValue, notes);
    }
}
