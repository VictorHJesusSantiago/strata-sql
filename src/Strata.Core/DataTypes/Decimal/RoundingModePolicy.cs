using System;
using System.Numerics;
using Strata.Core.Storage;

namespace Strata.Core.DataTypes.Decimal;

public enum SqlRoundingMode
{
    HalfAwayFromZero = 1,
    HalfEven = 2,
    HalfTowardZero = 3,
    HalfCeiling = 4,
    HalfFloor = 5,
    TowardZero = 6,
    AwayFromZero = 7,
    Ceiling = 8,
    Floor = 9
}

public enum RoundingOperation
{
    General = 1,
    Division = 2,
    Cast = 3,
    Aggregation = 4
}

public sealed record RoundingPolicyConfig(
    SqlRoundingMode DefaultMode = SqlRoundingMode.HalfAwayFromZero,
    SqlRoundingMode DivisionMode = SqlRoundingMode.HalfAwayFromZero,
    SqlRoundingMode CastMode = SqlRoundingMode.HalfEven,
    SqlRoundingMode AggregationMode = SqlRoundingMode.HalfEven,
    bool FailOnInexact = false);

/// <summary>
/// Política de arredondamento SQL para tipos numéricos exatos de 128 bits,
/// suportando nove modos de arredondamento, detecção de perda de precisão
/// e arredondamento por incremento arbitrário (ex.: múltiplos de 0.05).
/// </summary>
public sealed class RoundingModePolicy
{
    private const int MaxSupportedPower = 76;

    public static RoundingModePolicy StandardSql { get; } = new(new RoundingPolicyConfig(
        DefaultMode: SqlRoundingMode.HalfAwayFromZero,
        DivisionMode: SqlRoundingMode.HalfAwayFromZero,
        CastMode: SqlRoundingMode.HalfAwayFromZero,
        AggregationMode: SqlRoundingMode.HalfAwayFromZero,
        FailOnInexact: false));

    public static RoundingModePolicy FinancialBankers { get; } = new(new RoundingPolicyConfig(
        DefaultMode: SqlRoundingMode.HalfEven,
        DivisionMode: SqlRoundingMode.HalfEven,
        CastMode: SqlRoundingMode.HalfEven,
        AggregationMode: SqlRoundingMode.HalfEven,
        FailOnInexact: false));

    public static RoundingModePolicy StrictExact { get; } = new(new RoundingPolicyConfig(
        DefaultMode: SqlRoundingMode.HalfEven,
        DivisionMode: SqlRoundingMode.HalfEven,
        CastMode: SqlRoundingMode.HalfEven,
        AggregationMode: SqlRoundingMode.HalfEven,
        FailOnInexact: true));

    private readonly RoundingPolicyConfig _config;

    public RoundingModePolicy(RoundingPolicyConfig? config = null)
    {
        _config = config ?? new RoundingPolicyConfig();
        ValidateMode(_config.DefaultMode);
        ValidateMode(_config.DivisionMode);
        ValidateMode(_config.CastMode);
        ValidateMode(_config.AggregationMode);
    }

    public SqlRoundingMode DefaultMode => _config.DefaultMode;
    public SqlRoundingMode DivisionMode => _config.DivisionMode;
    public SqlRoundingMode CastMode => _config.CastMode;
    public SqlRoundingMode AggregationMode => _config.AggregationMode;
    public bool FailOnInexact => _config.FailOnInexact;

    public SqlRoundingMode ResolveMode(RoundingOperation operation, SqlRoundingMode? explicitOverride = null)
    {
        if (explicitOverride.HasValue)
        {
            ValidateMode(explicitOverride.Value);
            return explicitOverride.Value;
        }

        return operation switch
        {
            RoundingOperation.General => _config.DefaultMode,
            RoundingOperation.Division => _config.DivisionMode,
            RoundingOperation.Cast => _config.CastMode,
            RoundingOperation.Aggregation => _config.AggregationMode,
            _ => throw new StrataStorageException("ST2601", $"Operação de arredondamento desconhecida: {operation}.")
        };
    }

    public BigInteger ScaleAndRound(
        BigInteger mantissa,
        int currentScale,
        int targetScale,
        SqlRoundingMode? modeOverride = null,
        RoundingOperation operation = RoundingOperation.General)
    {
        ValidateScaleRange(currentScale, nameof(currentScale));
        ValidateScaleRange(targetScale, nameof(targetScale));

        if (currentScale == targetScale)
        {
            return mantissa;
        }

        if (mantissa.IsZero)
        {
            return BigInteger.Zero;
        }

        if (targetScale > currentScale)
        {
            int grow = targetScale - currentScale;
            return mantissa * PowerOfTen(grow);
        }

        int shrink = currentScale - targetScale;
        BigInteger divisor = PowerOfTen(shrink);
        (BigInteger quotient, BigInteger remainder) = BigInteger.DivRem(mantissa, divisor);
        SqlRoundingMode effectiveMode = ResolveMode(operation, modeOverride);
        return RoundRemainder(quotient, remainder, divisor, effectiveMode);
    }

    public BigInteger RoundRemainder(
        BigInteger quotient,
        BigInteger remainder,
        BigInteger divisor,
        SqlRoundingMode mode)
    {
        ValidateMode(mode);
        if (divisor <= BigInteger.Zero)
        {
            throw new StrataStorageException("ST2602", "Divisor de arredondamento deve ser estritamente positivo.");
        }

        if (remainder.IsZero)
        {
            return quotient;
        }

        if (_config.FailOnInexact)
        {
            throw new StrataStorageException(
                "ST2603",
                "Arredondamento com perda de precisão rejeitado pela política estrita (FailOnInexact).");
        }

        int sign = remainder.Sign;
        BigInteger absRem = BigInteger.Abs(remainder);
        int halfCmp = (absRem * 2).CompareTo(divisor);

        return mode switch
        {
            SqlRoundingMode.TowardZero => quotient,
            SqlRoundingMode.AwayFromZero => quotient + sign,
            SqlRoundingMode.Ceiling => sign > 0 ? quotient + BigInteger.One : quotient,
            SqlRoundingMode.Floor => sign < 0 ? quotient - BigInteger.One : quotient,
            SqlRoundingMode.HalfAwayFromZero => halfCmp >= 0 ? quotient + sign : quotient,
            SqlRoundingMode.HalfTowardZero => halfCmp > 0 ? quotient + sign : quotient,
            SqlRoundingMode.HalfEven => ResolveHalfEven(quotient, sign, halfCmp),
            SqlRoundingMode.HalfCeiling => ResolveHalfDirectional(quotient, sign, halfCmp, favorPositive: true),
            SqlRoundingMode.HalfFloor => ResolveHalfDirectional(quotient, sign, halfCmp, favorPositive: false),
            _ => throw new StrataStorageException("ST2601", $"Modo de arredondamento não suportado: {mode}.")
        };
    }

    public (BigInteger Mantissa, int Scale) RoundToIncrement(
        BigInteger mantissa,
        int currentScale,
        BigInteger incrementMantissa,
        int incrementScale,
        SqlRoundingMode? modeOverride = null)
    {
        ValidateScaleRange(currentScale, nameof(currentScale));
        ValidateScaleRange(incrementScale, nameof(incrementScale));
        if (incrementMantissa <= BigInteger.Zero)
        {
            throw new StrataStorageException("ST2604", "Incremento de arredondamento deve ser estritamente positivo.");
        }

        int commonScale = Math.Max(currentScale, incrementScale);
        BigInteger scaledValue = ScaleAndRound(mantissa, currentScale, commonScale, modeOverride);
        BigInteger scaledIncrement = ScaleAndRound(incrementMantissa, incrementScale, commonScale, modeOverride);

        (BigInteger units, BigInteger remainder) = BigInteger.DivRem(scaledValue, scaledIncrement);
        SqlRoundingMode effectiveMode = ResolveMode(RoundingOperation.General, modeOverride);
        BigInteger roundedUnits = RoundRemainder(units, remainder, scaledIncrement, effectiveMode);
        return (roundedUnits * incrementMantissa, incrementScale);
    }

    public static bool WouldLosePrecision(BigInteger mantissa, int currentScale, int targetScale)
    {
        ValidateScaleRange(currentScale, nameof(currentScale));
        ValidateScaleRange(targetScale, nameof(targetScale));
        if (targetScale >= currentScale || mantissa.IsZero)
        {
            return false;
        }

        int shrink = currentScale - targetScale;
        BigInteger divisor = PowerOfTen(shrink);
        return (mantissa % divisor) != BigInteger.Zero;
    }

    private static BigInteger ResolveHalfEven(BigInteger quotient, int sign, int halfCmp)
    {
        if (halfCmp > 0)
        {
            return quotient + sign;
        }
        if (halfCmp < 0)
        {
            return quotient;
        }
        bool isOdd = (BigInteger.Abs(quotient) & BigInteger.One) == BigInteger.One;
        return isOdd ? quotient + sign : quotient;
    }

    private static BigInteger ResolveHalfDirectional(BigInteger quotient, int sign, int halfCmp, bool favorPositive)
    {
        if (halfCmp > 0)
        {
            return quotient + sign;
        }
        if (halfCmp < 0)
        {
            return quotient;
        }
        if (favorPositive)
        {
            return sign > 0 ? quotient + BigInteger.One : quotient;
        }
        return sign < 0 ? quotient - BigInteger.One : quotient;
    }

    private static void ValidateScaleRange(int scale, string parameterName)
    {
        if (scale < 0 || scale > MaxSupportedPower)
        {
            throw new StrataStorageException(
                "ST2605",
                $"Escala inválida em '{parameterName}': {scale}. Intervalo permitido: [0, {MaxSupportedPower}].");
        }
    }

    private static void ValidateMode(SqlRoundingMode mode)
    {
        if (!Enum.IsDefined(mode))
        {
            throw new StrataStorageException("ST2601", $"Modo de arredondamento inválido: {mode}.");
        }
    }

    private static BigInteger PowerOfTen(int exponent)
    {
        return exponent == 0 ? BigInteger.One : BigInteger.Pow(10, exponent);
    }
}
