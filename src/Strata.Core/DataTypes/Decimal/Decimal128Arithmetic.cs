using System;
using System.Collections.Generic;
using System.Numerics;
using Strata.Core.Storage;

namespace Strata.Core.DataTypes.Decimal;

public readonly struct Decimal128 : IEquatable<Decimal128>, IComparable<Decimal128>
{
    public const byte MaxScale = DecimalPrecisionSpec.MaxPrecision;

    public static readonly Int128 MaxMantissa = ComputeMaxMantissa();
    public static readonly Int128 MinMantissa = -MaxMantissa;

    public static Decimal128 Zero => new(Int128.Zero, 0);
    public static Decimal128 One => new(Int128.One, 0);
    public static Decimal128 MinusOne => new(-Int128.One, 0);

    public Int128 Mantissa { get; }
    public byte Scale { get; }

    public bool IsZero => Mantissa == Int128.Zero;
    public int Sign => Mantissa == Int128.Zero ? 0 : (Mantissa > Int128.Zero ? 1 : -1);

    public Decimal128(Int128 mantissa, byte scale)
    {
        if (scale > MaxScale)
        {
            throw new StrataStorageException(
                "ST2620",
                $"Escala {scale} inválida para Decimal128 (máximo suportado: {MaxScale}).");
        }
        if (mantissa > MaxMantissa || mantissa < MinMantissa)
        {
            throw new StrataStorageException(
                "ST2621",
                "Mantissa excede o limite de 38 dígitos decimais do Decimal128.");
        }
        Mantissa = mantissa;
        Scale = scale;
    }

    public Decimal128 Normalize()
    {
        if (Mantissa == Int128.Zero)
        {
            return Zero;
        }

        Int128 m = Mantissa;
        byte s = Scale;
        Int128 ten = 10;
        while (s > 0 && (m % ten) == Int128.Zero)
        {
            m /= ten;
            s--;
        }
        return new Decimal128(m, s);
    }

    public int CompareTo(Decimal128 other)
    {
        if (Scale == other.Scale)
        {
            return Mantissa.CompareTo(other.Mantissa);
        }
        if (Sign != other.Sign)
        {
            return Sign.CompareTo(other.Sign);
        }
        if (IsZero && other.IsZero)
        {
            return 0;
        }

        if (Scale < other.Scale)
        {
            BigInteger scaledLeft = (BigInteger)Mantissa * BigInteger.Pow(10, other.Scale - Scale);
            return scaledLeft.CompareTo((BigInteger)other.Mantissa);
        }

        BigInteger scaledRight = (BigInteger)other.Mantissa * BigInteger.Pow(10, Scale - other.Scale);
        return ((BigInteger)Mantissa).CompareTo(scaledRight);
    }

    public bool Equals(Decimal128 other) => CompareTo(other) == 0;

    public override bool Equals(object? obj) => obj is Decimal128 other && Equals(other);

    public override int GetHashCode()
    {
        Decimal128 norm = Normalize();
        return HashCode.Combine(norm.Mantissa, norm.Scale);
    }

    public override string ToString() => DecimalFormattingCodec.FormatCanonicalValue(this, trimTrailingZeros: false);

    public static bool operator ==(Decimal128 left, Decimal128 right) => left.Equals(right);
    public static bool operator !=(Decimal128 left, Decimal128 right) => !left.Equals(right);
    public static bool operator <(Decimal128 left, Decimal128 right) => left.CompareTo(right) < 0;
    public static bool operator <=(Decimal128 left, Decimal128 right) => left.CompareTo(right) <= 0;
    public static bool operator >(Decimal128 left, Decimal128 right) => left.CompareTo(right) > 0;
    public static bool operator >=(Decimal128 left, Decimal128 right) => left.CompareTo(right) >= 0;
    public static Decimal128 operator +(Decimal128 value) => value;
    public static Decimal128 operator -(Decimal128 value) => new(-value.Mantissa, value.Scale);

    private static Int128 ComputeMaxMantissa()
    {
        Int128 tenPow38 = Int128.One;
        for (int i = 0; i < MaxScale; i++)
        {
            tenPow38 *= 10;
        }
        return tenPow38 - Int128.One;
    }
}

/// <summary>
/// Motor aritmético de precisão exata em 128 bits para operações SQL (+, -, *, /, %,
/// potência, arredondamentos, agregações e conversões) com proteção contra overflow.
/// </summary>
public sealed class Decimal128Arithmetic
{
    public const byte DefaultDivisionScale = 12;

    private readonly NumericOverflowGuard _guard;
    private readonly RoundingModePolicy _rounding;

    public Decimal128Arithmetic(
        NumericOverflowGuard? overflowGuard = null,
        RoundingModePolicy? roundingPolicy = null)
    {
        _guard = overflowGuard ?? new NumericOverflowGuard();
        _rounding = roundingPolicy ?? RoundingModePolicy.StandardSql;
    }

    public NumericOverflowGuard Guard => _guard;
    public RoundingModePolicy Rounding => _rounding;

    public static Decimal128 FromInt64(long value, byte scale = 0)
    {
        if (scale > Decimal128.MaxScale)
        {
            throw new StrataStorageException("ST2620", $"Escala {scale} inválida para Decimal128.");
        }
        if (scale == 0 || value == 0)
        {
            return new Decimal128(value, scale);
        }
        BigInteger scaled = (BigInteger)value * BigInteger.Pow(10, scale);
        NumericOverflowGuard guard = new();
        Int128 checkedMantissa = guard.EnsureFitsDecimal128Mantissa(scaled, nameof(FromInt64));
        return new Decimal128(checkedMantissa, scale);
    }

    public static Decimal128 FromDecimal(decimal value)
    {
        Span<int> bits = stackalloc int[4];
        decimal.GetBits(value, bits);
        uint lo = unchecked((uint)bits[0]);
        uint mid = unchecked((uint)bits[1]);
        uint hi = unchecked((uint)bits[2]);
        int flags = bits[3];
        byte scale = (byte)((flags >> 16) & 0x7F);
        bool negative = (flags & unchecked((int)0x80000000)) != 0;

        UInt128 magnitude = ((UInt128)hi << 64) | ((UInt128)mid << 32) | lo;
        Int128 mantissa = negative ? -(Int128)magnitude : (Int128)magnitude;
        return new Decimal128(mantissa, scale);
    }

    public static decimal ToDecimal(Decimal128 value)
    {
        Decimal128 norm = value.Scale > 28 ? value.Normalize() : value;
        if (norm.Scale > 28)
        {
            throw new StrataStorageException(
                "ST2622",
                $"Escala {norm.Scale} excede o máximo de 28 suportado por System.Decimal.");
        }

        UInt128 mag = norm.Mantissa < Int128.Zero
            ? (UInt128)(-norm.Mantissa)
            : (UInt128)norm.Mantissa;
        if ((mag >> 96) != UInt128.Zero)
        {
            throw new StrataStorageException(
                "ST2623",
                "Magnitude do Decimal128 excede 96 bits suportados por System.Decimal.");
        }

        int lo = unchecked((int)(uint)mag);
        int mid = unchecked((int)(uint)(mag >> 32));
        int hi = unchecked((int)(uint)(mag >> 64));
        return new decimal(lo, mid, hi, norm.Mantissa < Int128.Zero, norm.Scale);
    }

    public Decimal128 Negate(Decimal128 value) => -value;

    public Decimal128 Abs(Decimal128 value) => value.Mantissa < Int128.Zero ? -value : value;

    public int Compare(Decimal128 left, Decimal128 right) => left.CompareTo(right);

    public Decimal128 Add(Decimal128 left, Decimal128 right, DecimalPrecisionSpec? targetSpec = null)
    {
        byte commonScale = Math.Max(left.Scale, right.Scale);
        if (left.Scale == right.Scale && targetSpec is null &&
            _guard.TryCheckedAdd(left.Mantissa, right.Mantissa, out Int128 directSum) &&
            directSum <= Decimal128.MaxMantissa && directSum >= Decimal128.MinMantissa)
        {
            return new Decimal128(directSum, commonScale);
        }

        BigInteger lhs = (BigInteger)left.Mantissa * _guard.GetPowerOf10Big(commonScale - left.Scale);
        BigInteger rhs = (BigInteger)right.Mantissa * _guard.GetPowerOf10Big(commonScale - right.Scale);
        BigInteger sum = lhs + rhs;

        return FinalizeBinaryResult(sum, commonScale, targetSpec, "Add");
    }

    public Decimal128 Subtract(Decimal128 left, Decimal128 right, DecimalPrecisionSpec? targetSpec = null)
    {
        return Add(left, -right, targetSpec);
    }

    public Decimal128 Multiply(Decimal128 left, Decimal128 right, DecimalPrecisionSpec? targetSpec = null)
    {
        if (left.IsZero || right.IsZero)
        {
            byte zeroScale = targetSpec?.Scale ?? (byte)Math.Min(Decimal128.MaxScale, left.Scale + right.Scale);
            return new Decimal128(Int128.Zero, zeroScale);
        }

        int rawScale = left.Scale + right.Scale;
        BigInteger product = (BigInteger)left.Mantissa * (BigInteger)right.Mantissa;

        if (targetSpec.HasValue)
        {
            BigInteger scaled = _rounding.ScaleAndRound(
                product,
                rawScale,
                targetSpec.Value.Scale,
                operation: RoundingOperation.General);
            return _guard.EnforceSpec(scaled, targetSpec.Value.Scale, targetSpec.Value, _rounding);
        }

        if (rawScale <= Decimal128.MaxScale)
        {
            Int128 checkedMantissa = _guard.EnsureFitsDecimal128Mantissa(product, "Multiply");
            return new Decimal128(checkedMantissa, (byte)rawScale);
        }

        BigInteger reduced = _rounding.ScaleAndRound(
            product,
            rawScale,
            Decimal128.MaxScale,
            operation: RoundingOperation.General);
        Int128 finalMantissa = _guard.EnsureFitsDecimal128Mantissa(reduced, "Multiply");
        return new Decimal128(finalMantissa, Decimal128.MaxScale);
    }

    public Decimal128 Divide(
        Decimal128 dividend,
        Decimal128 divisor,
        byte? resultScale = null,
        DecimalPrecisionSpec? targetSpec = null)
    {
        if (divisor.IsZero)
        {
            throw new StrataStorageException("ST2624", "Divisão por zero em expressão Decimal128.");
        }

        byte targetScale = ResolveDivisionScale(dividend, divisor, resultScale, targetSpec);
        if (dividend.IsZero)
        {
            return new Decimal128(Int128.Zero, targetScale);
        }

        int expShift = targetScale + divisor.Scale - dividend.Scale;
        BigInteger numerator;
        BigInteger denominator;

        if (expShift >= 0)
        {
            numerator = (BigInteger)dividend.Mantissa * _guard.GetPowerOf10Big(expShift);
            denominator = (BigInteger)divisor.Mantissa;
        }
        else
        {
            numerator = (BigInteger)dividend.Mantissa;
            denominator = (BigInteger)divisor.Mantissa * _guard.GetPowerOf10Big(-expShift);
        }

        if (denominator.Sign < 0)
        {
            numerator = -numerator;
            denominator = -denominator;
        }

        (BigInteger quotient, BigInteger remainder) = BigInteger.DivRem(numerator, denominator);
        BigInteger rounded = _rounding.RoundRemainder(quotient, remainder, denominator, _rounding.DivisionMode);
        return FinalizeBinaryResult(rounded, targetScale, targetSpec, "Divide");
    }

    public Decimal128 Modulo(Decimal128 dividend, Decimal128 divisor)
    {
        if (divisor.IsZero)
        {
            throw new StrataStorageException("ST2624", "Operação módulo (%) por zero em Decimal128.");
        }

        byte commonScale = Math.Max(dividend.Scale, divisor.Scale);
        BigInteger lhs = (BigInteger)dividend.Mantissa * _guard.GetPowerOf10Big(commonScale - dividend.Scale);
        BigInteger rhs = (BigInteger)divisor.Mantissa * _guard.GetPowerOf10Big(commonScale - divisor.Scale);
        BigInteger remainder = lhs % rhs;
        Int128 mantissa = _guard.EnsureFitsDecimal128Mantissa(remainder, "Modulo");
        return new Decimal128(mantissa, commonScale);
    }

    public Decimal128 Rescale(Decimal128 value, byte targetScale, SqlRoundingMode? modeOverride = null)
    {
        if (targetScale > Decimal128.MaxScale)
        {
            throw new StrataStorageException("ST2620", $"Escala {targetScale} inválida para Decimal128.");
        }
        if (value.Scale == targetScale)
        {
            return value;
        }

        BigInteger adjusted = _rounding.ScaleAndRound(
            value.Mantissa,
            value.Scale,
            targetScale,
            modeOverride,
            RoundingOperation.Cast);
        Int128 mantissa = _guard.EnsureFitsDecimal128Mantissa(adjusted, "Rescale");
        return new Decimal128(mantissa, targetScale);
    }

    public Decimal128 Round(Decimal128 value, int decimalPlaces, SqlRoundingMode? modeOverride = null)
    {
        if (decimalPlaces >= value.Scale)
        {
            return decimalPlaces > Decimal128.MaxScale
                ? Rescale(value, Decimal128.MaxScale, modeOverride)
                : value;
        }

        if (decimalPlaces >= 0)
        {
            return Rescale(value, (byte)decimalPlaces, modeOverride);
        }

        int integerRoundDigits = -decimalPlaces;
        if (integerRoundDigits > Decimal128.MaxScale)
        {
            return Decimal128.Zero;
        }

        BigInteger intVal = _rounding.ScaleAndRound(value.Mantissa, value.Scale, 0, modeOverride);
        BigInteger divisor = _guard.GetPowerOf10Big(integerRoundDigits);
        (BigInteger q, BigInteger r) = BigInteger.DivRem(intVal, divisor);
        SqlRoundingMode mode = _rounding.ResolveMode(RoundingOperation.General, modeOverride);
        BigInteger roundedInt = _rounding.RoundRemainder(q, r, divisor, mode) * divisor;
        Int128 finalMantissa = _guard.EnsureFitsDecimal128Mantissa(roundedInt, "Round");
        return new Decimal128(finalMantissa, 0);
    }

    public Decimal128 Truncate(Decimal128 value, int decimalPlaces)
    {
        return Round(value, decimalPlaces, SqlRoundingMode.TowardZero);
    }

    public Decimal128 Ceiling(Decimal128 value)
    {
        return Rescale(value, 0, SqlRoundingMode.Ceiling);
    }

    public Decimal128 Floor(Decimal128 value)
    {
        return Rescale(value, 0, SqlRoundingMode.Floor);
    }

    public Decimal128 Power(Decimal128 baseValue, int exponent, byte? maxScale = null)
    {
        if (exponent == int.MinValue)
        {
            throw new StrataStorageException("ST2625", "Expoente fora dos limites suportados em Power.");
        }
        if (exponent == 0)
        {
            return Decimal128.One;
        }
        if (baseValue.IsZero)
        {
            if (exponent < 0)
            {
                throw new StrataStorageException("ST2624", "Divisão por zero: potência negativa de zero.");
            }
            return Decimal128.Zero;
        }
        if (baseValue == Decimal128.One)
        {
            return Decimal128.One;
        }
        if (baseValue == Decimal128.MinusOne)
        {
            return (exponent & 1) == 0 ? Decimal128.One : Decimal128.MinusOne;
        }

        if (exponent < 0)
        {
            Decimal128 positive = Power(baseValue, -exponent, maxScale);
            return Divide(Decimal128.One, positive, maxScale);
        }

        byte effectiveMaxScale = maxScale ?? 18;
        if (effectiveMaxScale > Decimal128.MaxScale)
        {
            throw new StrataStorageException("ST2620", $"Escala máxima {effectiveMaxScale} inválida em Power.");
        }

        Decimal128 result = Decimal128.One;
        Decimal128 current = baseValue.Normalize();
        int exp = exponent;

        while (exp > 0)
        {
            if ((exp & 1) == 1)
            {
                result = MultiplyWithScaleCap(result, current, effectiveMaxScale);
            }
            exp >>= 1;
            if (exp > 0)
            {
                current = MultiplyWithScaleCap(current, current, effectiveMaxScale);
            }
        }
        return result;
    }

    public Decimal128 Sum(IEnumerable<Decimal128> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        byte maxScale = 0;
        BigInteger scaledSum = BigInteger.Zero;

        foreach (Decimal128 item in values)
        {
            if (item.Scale > maxScale)
            {
                scaledSum *= _guard.GetPowerOf10Big(item.Scale - maxScale);
                maxScale = item.Scale;
            }
            scaledSum += (BigInteger)item.Mantissa * _guard.GetPowerOf10Big(maxScale - item.Scale);
        }

        Int128 mantissa = _guard.EnsureFitsDecimal128Mantissa(scaledSum, "Sum");
        return new Decimal128(mantissa, maxScale);
    }

    public Decimal128 Average(IEnumerable<Decimal128> values, byte resultScale = 6)
    {
        ArgumentNullException.ThrowIfNull(values);
        byte maxScale = 0;
        BigInteger scaledSum = BigInteger.Zero;
        long count = 0;

        foreach (Decimal128 item in values)
        {
            if (item.Scale > maxScale)
            {
                scaledSum *= _guard.GetPowerOf10Big(item.Scale - maxScale);
                maxScale = item.Scale;
            }
            scaledSum += (BigInteger)item.Mantissa * _guard.GetPowerOf10Big(maxScale - item.Scale);
            count++;
        }

        if (count == 0)
        {
            throw new StrataStorageException("ST2626", "Não é possível calcular média de uma sequência vazia.");
        }

        Decimal128 total = new(_guard.EnsureFitsDecimal128Mantissa(scaledSum, "Average"), maxScale);
        return Divide(total, FromInt64(count), resultScale);
    }

    public bool TryAdd(Decimal128 left, Decimal128 right, out Decimal128 result, out string? errorCode)
    {
        try
        {
            result = Add(left, right);
            errorCode = null;
            return true;
        }
        catch (StrataStorageException ex)
        {
            result = Decimal128.Zero;
            errorCode = ex.Code;
            return false;
        }
    }

    public bool TryDivide(
        Decimal128 dividend,
        Decimal128 divisor,
        out Decimal128 result,
        out string? errorCode,
        byte? resultScale = null)
    {
        try
        {
            result = Divide(dividend, divisor, resultScale);
            errorCode = null;
            return true;
        }
        catch (StrataStorageException ex)
        {
            result = Decimal128.Zero;
            errorCode = ex.Code;
            return false;
        }
    }

    private Decimal128 MultiplyWithScaleCap(Decimal128 left, Decimal128 right, byte maxScale)
    {
        int rawScale = left.Scale + right.Scale;
        BigInteger product = (BigInteger)left.Mantissa * (BigInteger)right.Mantissa;
        byte targetScale = (byte)Math.Min(rawScale, maxScale);
        BigInteger adjusted = rawScale == targetScale
            ? product
            : _rounding.ScaleAndRound(product, rawScale, targetScale, operation: RoundingOperation.General);
        Int128 mantissa = _guard.EnsureFitsDecimal128Mantissa(adjusted, "Power");
        return new Decimal128(mantissa, targetScale);
    }

    private Decimal128 FinalizeBinaryResult(
        BigInteger mantissa,
        byte scale,
        DecimalPrecisionSpec? targetSpec,
        string context)
    {
        if (targetSpec.HasValue)
        {
            return _guard.EnforceSpec(mantissa, scale, targetSpec.Value, _rounding);
        }
        Int128 checkedMantissa = _guard.EnsureFitsDecimal128Mantissa(mantissa, context);
        return new Decimal128(checkedMantissa, scale);
    }

    private byte ResolveDivisionScale(
        Decimal128 dividend,
        Decimal128 divisor,
        byte? explicitScale,
        DecimalPrecisionSpec? targetSpec)
    {
        if (targetSpec.HasValue)
        {
            return targetSpec.Value.Scale;
        }
        if (explicitScale.HasValue)
        {
            if (explicitScale.Value > Decimal128.MaxScale)
            {
                throw new StrataStorageException("ST2620", $"Escala {explicitScale.Value} inválida para Decimal128.");
            }
            return explicitScale.Value;
        }

        int dividendNetDigits = _guard.CountDigits(dividend.Mantissa) - dividend.Scale;
        int divisorNetDigits = _guard.CountDigits(divisor.Mantissa) - divisor.Scale;
        int estimatedIntDigits = Math.Max(1, dividendNetDigits - divisorNetDigits + 1);
        int maxFractionBudget = Math.Max(0, Decimal128.MaxScale - estimatedIntDigits);
        int desiredScale = Math.Max((int)dividend.Scale, DefaultDivisionScale);
        return (byte)Math.Min(desiredScale, maxFractionBudget);
    }
}
