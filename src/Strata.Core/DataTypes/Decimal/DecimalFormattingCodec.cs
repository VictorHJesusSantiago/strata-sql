using System;
using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Text;
using Strata.Core.Storage;

namespace Strata.Core.DataTypes.Decimal;

public sealed record DecimalParseOptions(
    bool AllowGroupingSeparators = false,
    bool AllowScientificNotation = true,
    bool AllowRoundingOnScaleOverflow = false,
    SqlRoundingMode RoundingMode = SqlRoundingMode.HalfAwayFromZero,
    char GroupingSeparator = ',',
    char DecimalSeparator = '.');

public sealed record DecimalFormatOptions(
    bool UseGrouping = false,
    char GroupingSeparator = ',',
    char DecimalSeparator = '.',
    int? FixedFractionDigits = null,
    bool TrimTrailingZeros = false,
    bool AlwaysShowPlusSign = false);

/// <summary>
/// Codec textual e binário para Decimal128: realiza parsing exato de até 38 dígitos e
/// notação científica, formatação padronizada/agrupada, serialização fixa de 17 bytes e
/// codificação binária preservadora de ordem lexicográfica para índices B+.
/// </summary>
public sealed class DecimalFormattingCodec
{
    public const int FixedBinaryByteCount = 17;
    private const byte SortTagNegative = 0x00;
    private const byte SortTagZero = 0x01;
    private const byte SortTagPositive = 0x02;
    private const int SortExponentBias = 64;

    private readonly NumericOverflowGuard _guard;
    private readonly RoundingModePolicy _rounding;

    public DecimalFormattingCodec(
        NumericOverflowGuard? guard = null,
        RoundingModePolicy? rounding = null)
    {
        _guard = guard ?? new NumericOverflowGuard();
        _rounding = rounding ?? RoundingModePolicy.StandardSql;
    }

    public Decimal128 Parse(
        string text,
        DecimalPrecisionSpec? targetSpec = null,
        DecimalParseOptions? options = null)
    {
        if (text is null)
        {
            throw new ArgumentNullException(nameof(text));
        }

        DecimalParseOptions opts = options ?? new DecimalParseOptions();
        if (opts.GroupingSeparator == opts.DecimalSeparator)
        {
            throw new StrataStorageException("ST2630", "Separador de milhar e separador decimal não podem ser idênticos.");
        }

        ReadOnlySpan<char> span = text.AsSpan().Trim();
        if (span.IsEmpty)
        {
            throw new StrataStorageException("ST2631", "Literal Decimal128 não pode ser vazio.");
        }

        int idx = 0;
        bool isNegative = false;
        if (span[idx] == '+' || span[idx] == '-')
        {
            isNegative = span[idx] == '-';
            idx++;
        }

        StringBuilder digits = new(Math.Min(span.Length, 48));
        bool sawDigit = false;
        bool sawDecimal = false;
        int fracDigits = 0;
        int exponent = 0;
        bool lastWasGroupSep = false;

        for (; idx < span.Length; idx++)
        {
            char ch = span[idx];
            if (ch >= '0' && ch <= '9')
            {
                digits.Append(ch);
                sawDigit = true;
                lastWasGroupSep = false;
                if (sawDecimal)
                {
                    fracDigits++;
                }
            }
            else if (ch == opts.DecimalSeparator && !sawDecimal && !lastWasGroupSep)
            {
                sawDecimal = true;
            }
            else if (opts.AllowGroupingSeparators && !sawDecimal && sawDigit && !lastWasGroupSep && ch == opts.GroupingSeparator)
            {
                lastWasGroupSep = true;
            }
            else if (opts.AllowScientificNotation && (ch == 'e' || ch == 'E') && sawDigit && !lastWasGroupSep)
            {
                exponent = ParseExponent(span[(idx + 1)..]);
                idx = span.Length;
                break;
            }
            else
            {
                throw new StrataStorageException("ST2632", $"Caractere inválido '{ch}' no literal decimal '{text}'.");
            }
        }

        if (!sawDigit || lastWasGroupSep)
        {
            throw new StrataStorageException("ST2633", $"Formato decimal inválido: '{text}'.");
        }

        string rawDigits = digits.ToString();
        int firstNonZero = 0;
        while (firstNonZero < rawDigits.Length && rawDigits[firstNonZero] == '0')
        {
            firstNonZero++;
        }

        if (firstNonZero == rawDigits.Length)
        {
            byte zeroScale = targetSpec?.Scale ?? (byte)Math.Min(fracDigits, Decimal128.MaxScale);
            return new Decimal128(Int128.Zero, zeroScale);
        }

        string significantDigits = rawDigits[firstNonZero..];
        long rawScale = (long)fracDigits - exponent;
        if (significantDigits.Length - rawScale > Decimal128.MaxScale)
        {
            throw new StrataStorageException(
                "ST2634",
                $"Overflow numérico ao interpretar '{text}': excede {Decimal128.MaxScale} dígitos inteiros.");
        }

        BigInteger mantissa = BigInteger.Parse(significantDigits, CultureInfo.InvariantCulture);
        if (isNegative)
        {
            mantissa = -mantissa;
        }

        byte finalScale;
        if (rawScale < 0)
        {
            long power = -rawScale;
            if (power > Decimal128.MaxScale)
            {
                throw new StrataStorageException("ST2634", $"Overflow de escala negativa em '{text}'.");
            }
            mantissa *= _guard.GetPowerOf10Big((int)power);
            finalScale = 0;
        }
        else if (rawScale > Decimal128.MaxScale)
        {
            byte roundTarget = targetSpec?.Scale ?? Decimal128.MaxScale;
            if (!opts.AllowRoundingOnScaleOverflow && targetSpec is null)
            {
                throw new StrataStorageException(
                    "ST2635",
                    $"Escala efetiva ({rawScale}) de '{text}' excede o máximo {Decimal128.MaxScale}.");
            }
            mantissa = ScaleHugePositiveShift(mantissa, rawScale, roundTarget, opts.RoundingMode);
            finalScale = roundTarget;
        }
        else
        {
            finalScale = (byte)rawScale;
        }

        if (targetSpec.HasValue)
        {
            RoundingModePolicy castPolicy = new(new RoundingPolicyConfig(CastMode: opts.RoundingMode));
            return _guard.EnforceSpec(mantissa, finalScale, targetSpec.Value, castPolicy);
        }

        Int128 checkedMantissa = _guard.EnsureFitsDecimal128Mantissa(mantissa, "Parse");
        return new Decimal128(checkedMantissa, finalScale);
    }

    public bool TryParse(
        string? text,
        out Decimal128 result,
        DecimalPrecisionSpec? targetSpec = null,
        DecimalParseOptions? options = null)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            result = Decimal128.Zero;
            return false;
        }

        try
        {
            result = Parse(text, targetSpec, options);
            return true;
        }
        catch (StrataStorageException)
        {
            result = Decimal128.Zero;
            return false;
        }
    }

    public static string FormatCanonicalValue(Decimal128 value, bool trimTrailingZeros = false)
    {
        return FormatWithOptions(value, new DecimalFormatOptions(TrimTrailingZeros: trimTrailingZeros));
    }

    public string FormatCanonical(Decimal128 value, bool trimTrailingZeros = false)
    {
        return FormatCanonicalValue(value, trimTrailingZeros);
    }

    public string FormatDisplay(Decimal128 value, DecimalFormatOptions? options = null)
    {
        return FormatWithOptions(value, options ?? new DecimalFormatOptions());
    }

    public string FormatScientific(Decimal128 value, int significantDigits = 6)
    {
        if (significantDigits < 1 || significantDigits > Decimal128.MaxScale)
        {
            throw new StrataStorageException(
                "ST2636",
                $"Número de dígitos significativos ({significantDigits}) deve estar entre 1 e {Decimal128.MaxScale}.");
        }

        if (value.IsZero)
        {
            return significantDigits == 1
                ? "0E+00"
                : $"0.{new string('0', significantDigits - 1)}E+00";
        }

        bool negative = value.Mantissa < Int128.Zero;
        string raw = BigInteger.Abs(value.Mantissa).ToString(CultureInfo.InvariantCulture);
        int exp = raw.Length - 1 - value.Scale;

        string padded = raw.Length >= significantDigits
            ? raw
            : raw + new string('0', significantDigits - raw.Length);

        if (padded.Length > significantDigits)
        {
            int dropCount = padded.Length - significantDigits;
            BigInteger head = BigInteger.Parse(padded, CultureInfo.InvariantCulture);
            BigInteger rounded = _rounding.ScaleAndRound(head, dropCount, 0, SqlRoundingMode.HalfAwayFromZero);
            string roundedStr = rounded.ToString(CultureInfo.InvariantCulture);
            if (roundedStr.Length > significantDigits)
            {
                exp++;
                roundedStr = roundedStr[..significantDigits];
            }
            padded = roundedStr;
        }
        else
        {
            padded = padded[..significantDigits];
        }

        string mantissaText = significantDigits == 1
            ? padded
            : $"{padded[0]}.{padded[1..]}";
        string signPrefix = negative ? "-" : string.Empty;
        string expSign = exp >= 0 ? "+" : "-";
        int absExp = Math.Abs(exp);
        return $"{signPrefix}{mantissaText}E{expSign}{absExp:D2}";
    }

    public byte[] EncodeFixed17(Decimal128 value)
    {
        byte[] buffer = new byte[FixedBinaryByteCount];
        WriteFixed17(value, buffer);
        return buffer;
    }

    public void WriteFixed17(Decimal128 value, Span<byte> destination)
    {
        if (destination.Length < FixedBinaryByteCount)
        {
            throw new StrataStorageException(
                "ST2637",
                $"Buffer insuficiente para Decimal128 fixo: esperados {FixedBinaryByteCount} bytes, recebidos {destination.Length}.");
        }

        destination[0] = value.Scale;
        UInt128 bits = unchecked((UInt128)value.Mantissa);
        ulong lo = unchecked((ulong)bits);
        ulong hi = unchecked((ulong)(bits >> 64));
        BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(1, 8), lo);
        BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(9, 8), hi);
    }

    public Decimal128 DecodeFixed17(ReadOnlySpan<byte> source)
    {
        if (source.Length < FixedBinaryByteCount)
        {
            throw new StrataStorageException(
                "ST2638",
                $"Dados truncados ao decodificar Decimal128 fixo: esperados {FixedBinaryByteCount} bytes, recebidos {source.Length}.");
        }

        byte scale = source[0];
        ulong lo = BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(1, 8));
        ulong hi = BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(9, 8));
        UInt128 bits = ((UInt128)hi << 64) | lo;
        Int128 mantissa = unchecked((Int128)bits);
        return new Decimal128(mantissa, scale);
    }

    public byte[] EncodeSortableKey(Decimal128 value)
    {
        Decimal128 norm = value.Normalize();
        if (norm.IsZero)
        {
            return new[] { SortTagZero };
        }

        bool isNegative = norm.Mantissa < Int128.Zero;
        string allDigits = BigInteger.Abs(norm.Mantissa).ToString(CultureInfo.InvariantCulture);
        int exponent = allDigits.Length - norm.Scale;
        string significant = allDigits.TrimEnd('0');
        byte biasedExp = (byte)(exponent + SortExponentBias);

        byte[] key = new byte[3 + significant.Length];
        if (isNegative)
        {
            key[0] = SortTagNegative;
            key[1] = (byte)(255 - biasedExp);
            for (int i = 0; i < significant.Length; i++)
            {
                key[2 + i] = (byte)(255 - (byte)significant[i]);
            }
            key[^1] = 0xFF;
        }
        else
        {
            key[0] = SortTagPositive;
            key[1] = biasedExp;
            for (int i = 0; i < significant.Length; i++)
            {
                key[2 + i] = (byte)significant[i];
            }
            key[^1] = 0x00;
        }
        return key;
    }

    public Decimal128 DecodeSortableKey(ReadOnlySpan<byte> key)
    {
        if (key.Length == 0)
        {
            throw new StrataStorageException("ST2639", "Chave ordenável Decimal128 não pode ser vazia.");
        }

        byte tag = key[0];
        if (tag == SortTagZero)
        {
            if (key.Length != 1)
            {
                throw new StrataStorageException("ST2639", "Chave ordenável para zero deve conter exatamente 1 byte.");
            }
            return Decimal128.Zero;
        }

        if (tag != SortTagNegative && tag != SortTagPositive)
        {
            throw new StrataStorageException("ST2639", $"Tag de chave ordenável inválida: 0x{tag:X2}.");
        }
        if (key.Length < 4)
        {
            throw new StrataStorageException("ST2639", "Chave ordenável Decimal128 truncada.");
        }

        bool isNegative = tag == SortTagNegative;
        byte expectedTerminator = isNegative ? (byte)0xFF : (byte)0x00;
        if (key[^1] != expectedTerminator)
        {
            throw new StrataStorageException("ST2639", "Terminador inválido na chave ordenável Decimal128.");
        }

        byte biasedExp = isNegative ? (byte)(255 - key[1]) : key[1];
        int exponent = biasedExp - SortExponentBias;
        if (exponent < -37 || exponent > 38)
        {
            throw new StrataStorageException("ST2639", $"Expoente fora de faixa ({exponent}) na chave ordenável.");
        }

        int digitCount = key.Length - 3;
        char[] digitChars = new char[digitCount];
        for (int i = 0; i < digitCount; i++)
        {
            byte raw = key[2 + i];
            char ch = (char)(isNegative ? 255 - raw : raw);
            if (ch < '0' || ch > '9')
            {
                throw new StrataStorageException("ST2639", "Dígito corrompido na chave ordenável Decimal128.");
            }
            digitChars[i] = ch;
        }

        BigInteger digitsVal = BigInteger.Parse(new string(digitChars), CultureInfo.InvariantCulture);
        int rawScale = digitCount - exponent;
        byte scale;
        if (rawScale < 0)
        {
            digitsVal *= _guard.GetPowerOf10Big(-rawScale);
            scale = 0;
        }
        else if (rawScale > Decimal128.MaxScale)
        {
            throw new StrataStorageException("ST2639", $"Escala decodificada ({rawScale}) excede limite.");
        }
        else
        {
            scale = (byte)rawScale;
        }

        if (isNegative)
        {
            digitsVal = -digitsVal;
        }
        Int128 mantissa = _guard.EnsureFitsDecimal128Mantissa(digitsVal, nameof(DecodeSortableKey));
        return new Decimal128(mantissa, scale);
    }

    public int CompareSortableKeys(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        return left.SequenceCompareTo(right);
    }

    private BigInteger ScaleHugePositiveShift(BigInteger mantissa, long rawScale, byte targetScale, SqlRoundingMode mode)
    {
        long drop = rawScale - targetScale;
        if (drop > 200)
        {
            return BigInteger.Zero;
        }
        BigInteger divisor = BigInteger.Pow(10, (int)drop);
        (BigInteger q, BigInteger r) = BigInteger.DivRem(mantissa, divisor);
        return _rounding.RoundRemainder(q, r, divisor, mode);
    }

    private static int ParseExponent(ReadOnlySpan<char> expSpan)
    {
        if (expSpan.IsEmpty)
        {
            throw new StrataStorageException("ST2633", "Expoente vazio após 'E' no literal decimal.");
        }
        int start = 0;
        bool neg = false;
        if (expSpan[0] == '+' || expSpan[0] == '-')
        {
            neg = expSpan[0] == '-';
            start = 1;
        }
        if (start >= expSpan.Length)
        {
            throw new StrataStorageException("ST2633", "Expoente sem dígitos após sinal no literal decimal.");
        }

        long acc = 0;
        for (int i = start; i < expSpan.Length; i++)
        {
            char c = expSpan[i];
            if (c < '0' || c > '9')
            {
                throw new StrataStorageException("ST2632", $"Dígito inválido '{c}' no expoente do literal decimal.");
            }
            acc = (acc * 10) + (c - '0');
            if (acc > 1_000_000)
            {
                throw new StrataStorageException("ST2634", "Expoente excede limite aceitável para Decimal128.");
            }
        }
        return (int)(neg ? -acc : acc);
    }

    private static string FormatWithOptions(Decimal128 value, DecimalFormatOptions opts)
    {
        Decimal128 effective = value;
        if (opts.FixedFractionDigits.HasValue)
        {
            int targetScale = opts.FixedFractionDigits.Value;
            if (targetScale < 0 || targetScale > Decimal128.MaxScale)
            {
                throw new StrataStorageException(
                    "ST2636",
                    $"Casas decimais fixas ({targetScale}) fora do intervalo [0, {Decimal128.MaxScale}].");
            }
            Decimal128Arithmetic arith = new();
            effective = arith.Rescale(value, (byte)targetScale);
        }

        bool negative = effective.Mantissa < Int128.Zero;
        string digits = BigInteger.Abs(effective.Mantissa).ToString(CultureInfo.InvariantCulture);

        string intPart;
        string fracPart;
        if (effective.Scale == 0)
        {
            intPart = digits;
            fracPart = string.Empty;
        }
        else if (digits.Length <= effective.Scale)
        {
            intPart = "0";
            fracPart = new string('0', effective.Scale - digits.Length) + digits;
        }
        else
        {
            int split = digits.Length - effective.Scale;
            intPart = digits[..split];
            fracPart = digits[split..];
        }

        if (opts.TrimTrailingZeros && fracPart.Length > 0)
        {
            fracPart = fracPart.TrimEnd('0');
        }

        if (opts.UseGrouping && intPart.Length > 3)
        {
            intPart = ApplyThousandsGrouping(intPart, opts.GroupingSeparator);
        }

        StringBuilder sb = new(intPart.Length + fracPart.Length + 4);
        if (negative && !effective.IsZero)
        {
            sb.Append('-');
        }
        else if (opts.AlwaysShowPlusSign && effective.Sign > 0)
        {
            sb.Append('+');
        }

        sb.Append(intPart);
        if (fracPart.Length > 0)
        {
            sb.Append(opts.DecimalSeparator);
            sb.Append(fracPart);
        }
        return sb.ToString();
    }

    private static string ApplyThousandsGrouping(string intPart, char separator)
    {
        StringBuilder sb = new(intPart.Length + (intPart.Length / 3));
        int firstGroupLen = intPart.Length % 3;
        if (firstGroupLen == 0)
        {
            firstGroupLen = 3;
        }

        sb.Append(intPart, 0, firstGroupLen);
        for (int i = firstGroupLen; i < intPart.Length; i += 3)
        {
            sb.Append(separator);
            sb.Append(intPart, i, 3);
        }
        return sb.ToString();
    }
}
