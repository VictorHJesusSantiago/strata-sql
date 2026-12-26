using System;
using System.Numerics;
using Strata.Core.Storage;

namespace Strata.Core.DataTypes.Decimal;

public enum DecimalBinaryOp
{
    Add = 1,
    Subtract = 2,
    Multiply = 3,
    Divide = 4
}

public readonly record struct DecimalPrecisionSpec
{
    public const byte MaxPrecision = 38;

    public byte Precision { get; }
    public byte Scale { get; }

    public int IntegerDigits => Precision - Scale;

    public static DecimalPrecisionSpec Default => new(MaxPrecision, 10);

    public DecimalPrecisionSpec(byte precision, byte scale)
    {
        if (precision < 1 || precision > MaxPrecision)
        {
            throw new StrataStorageException(
                "ST2610",
                $"Precisão DECIMAL({precision}, {scale}) fora do intervalo permitido [1, {MaxPrecision}].");
        }
        if (scale > precision)
        {
            throw new StrataStorageException(
                "ST2611",
                $"Escala ({scale}) não pode exceder a precisão ({precision}) em DECIMAL({precision}, {scale}).");
        }
        Precision = precision;
        Scale = scale;
    }

    public override string ToString() => $"DECIMAL({Precision}, {Scale})";
}

public sealed record OverflowCheckReport(
    bool Succeeded,
    string? ViolationCode,
    string? Reason,
    int RequiredDigits,
    byte TargetPrecision,
    byte TargetScale);

/// <summary>
/// Guarda de overflow numérico para DECIMAL(p, s) e Int128: mantém tabelas pré-computadas
/// de potências de 10, deriva precisão/escala em expressões SQL e valida conversão e limites.
/// </summary>
public sealed class NumericOverflowGuard
{
    public const byte MaxPrecision = DecimalPrecisionSpec.MaxPrecision;
    public const int MaxBigPower = 76;

    private static readonly Int128[] Pow10Int128 = BuildPow10Int128Table();
    private static readonly BigInteger[] Pow10Big = BuildPow10BigTable();

    public static Int128 MaxDecimal128Mantissa => Pow10Int128[MaxPrecision] - Int128.One;
    public static Int128 MinDecimal128Mantissa => -MaxDecimal128Mantissa;

    public Int128 GetPowerOf10Int128(int exponent)
    {
        if (exponent < 0 || exponent > MaxPrecision)
        {
            throw new StrataStorageException(
                "ST2612",
                $"Expoente {exponent} fora dos limites de potência de 10 em Int128 [0, {MaxPrecision}].");
        }
        return Pow10Int128[exponent];
    }

    public BigInteger GetPowerOf10Big(int exponent)
    {
        if (exponent < 0 || exponent > MaxBigPower)
        {
            throw new StrataStorageException(
                "ST2613",
                $"Expoente {exponent} fora dos limites da tabela de potências de 10 [0, {MaxBigPower}].");
        }
        return Pow10Big[exponent];
    }

    public int CountDigits(Int128 value)
    {
        if (value == Int128.Zero)
        {
            return 1;
        }
        if (value == Int128.MinValue)
        {
            return 39;
        }

        Int128 abs = value < Int128.Zero ? -value : value;
        int lo = 1;
        int hi = MaxPrecision;
        int digits = MaxPrecision + 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) / 2);
            if (abs < Pow10Int128[mid])
            {
                digits = mid;
                hi = mid - 1;
            }
            else
            {
                lo = mid + 1;
            }
        }
        return digits;
    }

    public int CountDigits(BigInteger value)
    {
        if (value.IsZero)
        {
            return 1;
        }

        BigInteger abs = BigInteger.Abs(value);
        if (abs <= Pow10Big[MaxPrecision] - BigInteger.One)
        {
            return CountDigits((Int128)abs);
        }

        int digits = MaxPrecision + 1;
        while (digits <= MaxBigPower && abs >= Pow10Big[digits])
        {
            digits++;
        }
        if (digits <= MaxBigPower)
        {
            return digits;
        }

        BigInteger cursor = Pow10Big[MaxBigPower];
        while (abs >= cursor)
        {
            cursor *= 10;
            digits++;
        }
        return digits;
    }

    public Int128 EnsureFitsDecimal128Mantissa(BigInteger mantissa, string context)
    {
        BigInteger abs = BigInteger.Abs(mantissa);
        BigInteger limit = Pow10Big[MaxPrecision] - BigInteger.One;
        if (abs > limit)
        {
            int required = CountDigits(abs);
            throw new StrataStorageException(
                "ST2614",
                $"Overflow numérico de 128 bits em '{context}': valor requer {required} dígitos (máximo suportado: {MaxPrecision}).");
        }
        return (Int128)mantissa;
    }

    public Decimal128 EnforceSpec(
        BigInteger mantissa,
        byte sourceScale,
        DecimalPrecisionSpec targetSpec,
        RoundingModePolicy? roundingPolicy = null)
    {
        if (sourceScale > MaxPrecision)
        {
            throw new StrataStorageException("ST2615", $"Escala de origem {sourceScale} excede o máximo {MaxPrecision}.");
        }

        RoundingModePolicy policy = roundingPolicy ?? RoundingModePolicy.StandardSql;
        BigInteger adjusted = sourceScale == targetSpec.Scale
            ? mantissa
            : policy.ScaleAndRound(mantissa, sourceScale, targetSpec.Scale, operation: RoundingOperation.Cast);

        BigInteger limit = Pow10Big[targetSpec.Precision] - BigInteger.One;
        BigInteger abs = BigInteger.Abs(adjusted);
        if (abs > limit)
        {
            int actualDigits = CountDigits(abs);
            throw new StrataStorageException(
                "ST2616",
                $"Overflow ao ajustar valor para {targetSpec}: mantissa com {actualDigits} dígitos excede precisão {targetSpec.Precision}.");
        }

        return new Decimal128((Int128)adjusted, targetSpec.Scale);
    }

    public OverflowCheckReport AnalyzeFit(BigInteger mantissa, byte sourceScale, DecimalPrecisionSpec targetSpec)
    {
        if (sourceScale > MaxPrecision)
        {
            return new OverflowCheckReport(
                Succeeded: false,
                ViolationCode: "ST2615",
                Reason: $"Escala {sourceScale} acima do limite {MaxPrecision}.",
                RequiredDigits: CountDigits(mantissa),
                TargetPrecision: targetSpec.Precision,
                TargetScale: targetSpec.Scale);
        }

        BigInteger abs = BigInteger.Abs(mantissa);
        int totalDigits = CountDigits(abs);
        int integerDigits = abs.IsZero ? 0 : Math.Max(0, totalDigits - sourceScale);
        int allowedIntegerDigits = targetSpec.IntegerDigits;

        if (integerDigits > allowedIntegerDigits)
        {
            return new OverflowCheckReport(
                Succeeded: false,
                ViolationCode: "ST2616",
                Reason: $"Parte inteira requer {integerDigits} dígitos, mas {targetSpec} comporta no máximo {allowedIntegerDigits}.",
                RequiredDigits: integerDigits + targetSpec.Scale,
                TargetPrecision: targetSpec.Precision,
                TargetScale: targetSpec.Scale);
        }

        if (sourceScale > targetSpec.Scale && RoundingModePolicy.WouldLosePrecision(mantissa, sourceScale, targetSpec.Scale))
        {
            BigInteger rounded = RoundingModePolicy.StandardSql.ScaleAndRound(mantissa, sourceScale, targetSpec.Scale);
            if (BigInteger.Abs(rounded) >= Pow10Big[targetSpec.Precision])
            {
                return new OverflowCheckReport(
                    Succeeded: false,
                    ViolationCode: "ST2616",
                    Reason: $"Arredondamento para escala {targetSpec.Scale} causa transporte que excede {targetSpec}.",
                    RequiredDigits: targetSpec.Precision + 1,
                    TargetPrecision: targetSpec.Precision,
                    TargetScale: targetSpec.Scale);
            }
        }

        return new OverflowCheckReport(
            Succeeded: true,
            ViolationCode: null,
            Reason: null,
            RequiredDigits: integerDigits + Math.Min(sourceScale, targetSpec.Scale),
            TargetPrecision: targetSpec.Precision,
            TargetScale: targetSpec.Scale);
    }

    public DecimalPrecisionSpec DeriveResultSpec(
        DecimalPrecisionSpec left,
        DecimalPrecisionSpec right,
        DecimalBinaryOp operation)
    {
        int rawScale;
        int rawPrecision;

        switch (operation)
        {
            case DecimalBinaryOp.Add:
            case DecimalBinaryOp.Subtract:
                rawScale = Math.Max(left.Scale, right.Scale);
                rawPrecision = Math.Max(left.IntegerDigits, right.IntegerDigits) + 1 + rawScale;
                break;

            case DecimalBinaryOp.Multiply:
                rawScale = left.Scale + right.Scale;
                rawPrecision = left.Precision + right.Precision + 1;
                break;

            case DecimalBinaryOp.Divide:
                rawScale = Math.Max(6, left.Scale + right.Precision + 1);
                rawPrecision = left.IntegerDigits + right.Scale + rawScale;
                break;

            default:
                throw new StrataStorageException("ST2617", $"Operação binária desconhecida: {operation}.");
        }

        if (rawPrecision <= MaxPrecision)
        {
            return new DecimalPrecisionSpec((byte)rawPrecision, (byte)rawScale);
        }

        int integerDigits = rawPrecision - rawScale;
        int minPreservedScale = Math.Min(rawScale, 6);
        int cappedScale = Math.Max(minPreservedScale, MaxPrecision - integerDigits);
        cappedScale = Math.Clamp(cappedScale, 0, MaxPrecision);
        return new DecimalPrecisionSpec(MaxPrecision, (byte)cappedScale);
    }

    public bool TryCheckedAdd(Int128 left, Int128 right, out Int128 result)
    {
        if (right > Int128.Zero && left > Int128.MaxValue - right)
        {
            result = Int128.Zero;
            return false;
        }
        if (right < Int128.Zero && left < Int128.MinValue - right)
        {
            result = Int128.Zero;
            return false;
        }
        result = left + right;
        return true;
    }

    public bool TryCheckedSubtract(Int128 left, Int128 right, out Int128 result)
    {
        if (right < Int128.Zero && left > Int128.MaxValue + right)
        {
            result = Int128.Zero;
            return false;
        }
        if (right > Int128.Zero && left < Int128.MinValue + right)
        {
            result = Int128.Zero;
            return false;
        }
        result = left - right;
        return true;
    }

    public bool TryCheckedMultiply(Int128 left, Int128 right, out Int128 result)
    {
        if (left == Int128.Zero || right == Int128.Zero)
        {
            result = Int128.Zero;
            return true;
        }
        BigInteger product = (BigInteger)left * (BigInteger)right;
        if (product > (BigInteger)Int128.MaxValue || product < (BigInteger)Int128.MinValue)
        {
            result = Int128.Zero;
            return false;
        }
        result = (Int128)product;
        return true;
    }

    private static Int128[] BuildPow10Int128Table()
    {
        Int128[] table = new Int128[MaxPrecision + 1];
        table[0] = Int128.One;
        for (int i = 1; i <= MaxPrecision; i++)
        {
            table[i] = table[i - 1] * (Int128)10;
        }
        return table;
    }

    private static BigInteger[] BuildPow10BigTable()
    {
        BigInteger[] table = new BigInteger[MaxBigPower + 1];
        table[0] = BigInteger.One;
        for (int i = 1; i <= MaxBigPower; i++)
        {
            table[i] = table[i - 1] * 10;
        }
        return table;
    }
}
