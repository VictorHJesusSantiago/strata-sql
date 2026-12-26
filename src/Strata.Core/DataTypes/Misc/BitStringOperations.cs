using System;
using System.Numerics;
using System.Text;
using Strata.Core.Storage;

namespace Strata.Core.DataTypes.Misc;

/// <summary>
/// Representação imutável de BIT(n) / BIT VARYING(n) empacotada MSB-first com normalização
/// determinística de bits não utilizados no byte final.
/// </summary>
public sealed class BitStringValue : IEquatable<BitStringValue>, IComparable<BitStringValue>
{
    public static readonly BitStringValue Empty = new(Array.Empty<byte>(), 0);

    private readonly byte[] _bytes;

    internal BitStringValue(byte[] normalizedBytes, int bitLength)
    {
        _bytes = normalizedBytes;
        BitLength = bitLength;
    }

    public int BitLength { get; }
    public int ByteLength => _bytes.Length;

    public ReadOnlySpan<byte> AsSpan() => _bytes;

    public byte[] ToByteArray() => (byte[])_bytes.Clone();

    public bool GetBit(int index)
    {
        if (index < 0 || index >= BitLength)
        {
            throw new StrataStorageException("ST3601", $"Índice de bit {index} fora dos limites [0..{BitLength - 1}].");
        }

        int byteIndex = index >> 3;
        int mask = 0x80 >> (index & 7);
        return (_bytes[byteIndex] & mask) != 0;
    }

    public string ToBinaryString()
    {
        if (BitLength == 0)
        {
            return string.Empty;
        }

        StringBuilder sb = new(BitLength);
        for (int i = 0; i < BitLength; i++)
        {
            sb.Append(GetBit(i) ? '1' : '0');
        }
        return sb.ToString();
    }

    public string ToSqlLiteral()
    {
        return $"B'{ToBinaryString()}'";
    }

    public override string ToString()
    {
        return ToBinaryString();
    }

    public bool Equals(BitStringValue? other)
    {
        if (other is null || other.BitLength != BitLength)
        {
            return false;
        }
        return _bytes.AsSpan().SequenceEqual(other._bytes);
    }

    public override bool Equals(object? obj)
    {
        return obj is BitStringValue other && Equals(other);
    }

    public override int GetHashCode()
    {
        HashCode hc = new();
        hc.Add(BitLength);
        hc.AddBytes(_bytes);
        return hc.ToHashCode();
    }

    public int CompareTo(BitStringValue? other)
    {
        if (other is null)
        {
            return 1;
        }
        return BitStringOperations.Compare(this, other);
    }
}

/// <summary>
/// Motor de operações para BIT(n) e VARBIT(n): parsing binário/hex, conversão numérica,
/// álgebra booleana bit a bit, deslocamentos, concatenação, substring e popcount.
/// </summary>
public static class BitStringOperations
{
    public static BitStringValue FromBinaryString(string? input)
    {
        if (input is null)
        {
            throw new StrataStorageException("ST3602", "Literal de cadeia de bits não pode ser nulo.");
        }

        ReadOnlySpan<char> body = input.AsSpan().Trim();
        if (body.StartsWith("B'", StringComparison.OrdinalIgnoreCase))
        {
            if (body.Length < 3 || body[^1] != '\'')
            {
                throw new StrataStorageException("ST3602", $"Literal B'...' não fechado: '{input}'.");
            }
            body = body.Slice(2, body.Length - 3);
        }

        if (body.IsEmpty)
        {
            return BitStringValue.Empty;
        }

        int bitLength = body.Length;
        byte[] bytes = new byte[(bitLength + 7) >> 3];
        for (int i = 0; i < bitLength; i++)
        {
            char ch = body[i];
            if (ch == '1')
            {
                bytes[i >> 3] |= (byte)(0x80 >> (i & 7));
            }
            else if (ch != '0')
            {
                throw new StrataStorageException("ST3602", $"Caractere inválido '{ch}' em cadeia de bits na posição {i}.");
            }
        }

        return new BitStringValue(bytes, bitLength);
    }

    public static BitStringValue FromHexLiteral(string? input)
    {
        if (input is null)
        {
            throw new StrataStorageException("ST3603", "Literal hexadecimal de bits não pode ser nulo.");
        }

        ReadOnlySpan<char> body = input.AsSpan().Trim();
        if (body.StartsWith("X'", StringComparison.OrdinalIgnoreCase))
        {
            if (body.Length < 3 || body[^1] != '\'')
            {
                throw new StrataStorageException("ST3603", $"Literal X'...' de bits não fechado: '{input}'.");
            }
            body = body.Slice(2, body.Length - 3);
        }
        else if (body.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            body = body.Slice(2);
        }

        if (body.IsEmpty)
        {
            return BitStringValue.Empty;
        }

        int bitLength = body.Length * 4;
        byte[] bytes = new byte[(bitLength + 7) >> 3];
        for (int i = 0; i < body.Length; i++)
        {
            int nibble = ParseHexNibble(body[i], i);
            int byteIndex = i >> 1;
            if ((i & 1) == 0)
            {
                bytes[byteIndex] |= (byte)(nibble << 4);
            }
            else
            {
                bytes[byteIndex] |= (byte)nibble;
            }
        }

        return new BitStringValue(bytes, bitLength);
    }

    public static BitStringValue FromBytes(ReadOnlySpan<byte> bigEndianBytes, int bitLength)
    {
        if (bitLength < 0)
        {
            throw new StrataStorageException("ST3601", $"Comprimento de bits não pode ser negativo ({bitLength}).");
        }
        if (bitLength == 0)
        {
            return BitStringValue.Empty;
        }

        int requiredBytes = (bitLength + 7) >> 3;
        if (bigEndianBytes.Length < requiredBytes)
        {
            throw new StrataStorageException(
                "ST3601",
                $"Array de bytes ({bigEndianBytes.Length}) insuficiente para {bitLength} bits (mínimo {requiredBytes} bytes).");
        }

        byte[] copy = bigEndianBytes.Slice(0, requiredBytes).ToArray();
        MaskTrailingUnusedBits(copy, bitLength);
        return new BitStringValue(copy, bitLength);
    }

    public static BitStringValue FromInt64(long value, int bitLength)
    {
        if (bitLength < 1 || bitLength > 64)
        {
            throw new StrataStorageException("ST3601", $"Conversão de inteiro exige bitLength entre 1 e 64 (recebido {bitLength}).");
        }

        ulong raw = unchecked((ulong)value);
        byte[] bytes = new byte[(bitLength + 7) >> 3];
        for (int i = 0; i < bitLength; i++)
        {
            int srcBit = bitLength - 1 - i;
            if (((raw >> srcBit) & 1UL) != 0)
            {
                bytes[i >> 3] |= (byte)(0x80 >> (i & 7));
            }
        }

        return new BitStringValue(bytes, bitLength);
    }

    public static long ToInt64(BitStringValue value, bool signExtend = false)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.BitLength < 1 || value.BitLength > 64)
        {
            throw new StrataStorageException("ST3601", $"Conversão para inteiro exige entre 1 e 64 bits (recebido {value.BitLength}).");
        }

        ulong acc = 0UL;
        for (int i = 0; i < value.BitLength; i++)
        {
            acc = (acc << 1) | (value.GetBit(i) ? 1UL : 0UL);
        }

        if (signExtend && value.BitLength < 64 && value.GetBit(0))
        {
            ulong signMask = ulong.MaxValue << value.BitLength;
            acc |= signMask;
        }

        return unchecked((long)acc);
    }

    public static BitStringValue CastToFixedBit(BitStringValue value, int targetLength, bool allowTruncate = false)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (targetLength < 0)
        {
            throw new StrataStorageException("ST3604", $"Comprimento alvo BIT(n) inválido: {targetLength}.");
        }
        if (value.BitLength == targetLength)
        {
            return value;
        }
        if (value.BitLength > targetLength && !allowTruncate)
        {
            throw new StrataStorageException(
                "ST3604",
                $"Cadeia de {value.BitLength} bits excede BIT({targetLength}) sem truncamento habilitado.");
        }
        if (targetLength == 0)
        {
            return BitStringValue.Empty;
        }

        byte[] result = new byte[(targetLength + 7) >> 3];
        ReadOnlySpan<byte> src = value.AsSpan();
        int copyBytes = Math.Min(src.Length, result.Length);
        src.Slice(0, copyBytes).CopyTo(result);
        MaskTrailingUnusedBits(result, targetLength);
        return new BitStringValue(result, targetLength);
    }

    public static BitStringValue CastToVarBit(BitStringValue value, int maxLength)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (maxLength < 0)
        {
            throw new StrataStorageException("ST3605", $"Comprimento máximo VARBIT(n) inválido: {maxLength}.");
        }
        if (value.BitLength > maxLength)
        {
            throw new StrataStorageException(
                "ST3605",
                $"Cadeia de {value.BitLength} bits excede limite VARBIT({maxLength}).");
        }
        return value;
    }

    public static BitStringValue SetBit(BitStringValue value, int index, bool bitValue)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (index < 0 || index >= value.BitLength)
        {
            throw new StrataStorageException("ST3601", $"Índice de bit {index} fora dos limites [0..{value.BitLength - 1}].");
        }

        byte[] copy = value.ToByteArray();
        int byteIdx = index >> 3;
        byte mask = (byte)(0x80 >> (index & 7));
        if (bitValue)
        {
            copy[byteIdx] |= mask;
        }
        else
        {
            copy[byteIdx] &= (byte)~mask;
        }

        return new BitStringValue(copy, value.BitLength);
    }

    public static BitStringValue And(BitStringValue left, BitStringValue right)
    {
        return CombineBinary(left, right, static (a, b) => (byte)(a & b));
    }

    public static BitStringValue Or(BitStringValue left, BitStringValue right)
    {
        return CombineBinary(left, right, static (a, b) => (byte)(a | b));
    }

    public static BitStringValue Xor(BitStringValue left, BitStringValue right)
    {
        return CombineBinary(left, right, static (a, b) => (byte)(a ^ b));
    }

    public static BitStringValue Not(BitStringValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.BitLength == 0)
        {
            return BitStringValue.Empty;
        }

        ReadOnlySpan<byte> src = value.AsSpan();
        byte[] result = new byte[src.Length];
        for (int i = 0; i < src.Length; i++)
        {
            result[i] = (byte)~src[i];
        }

        MaskTrailingUnusedBits(result, value.BitLength);
        return new BitStringValue(result, value.BitLength);
    }

    public static BitStringValue ShiftLeft(BitStringValue value, int shift)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (shift < 0)
        {
            throw new StrataStorageException("ST3608", $"Deslocamento à esquerda não pode ser negativo ({shift}).");
        }
        if (value.BitLength == 0 || shift == 0)
        {
            return value;
        }

        byte[] result = new byte[value.ByteLength];
        if (shift >= value.BitLength)
        {
            return new BitStringValue(result, value.BitLength);
        }

        int limit = value.BitLength - shift;
        for (int i = 0; i < limit; i++)
        {
            if (value.GetBit(i + shift))
            {
                result[i >> 3] |= (byte)(0x80 >> (i & 7));
            }
        }

        return new BitStringValue(result, value.BitLength);
    }

    public static BitStringValue ShiftRight(BitStringValue value, int shift)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (shift < 0)
        {
            throw new StrataStorageException("ST3608", $"Deslocamento à direita não pode ser negativo ({shift}).");
        }
        if (value.BitLength == 0 || shift == 0)
        {
            return value;
        }

        byte[] result = new byte[value.ByteLength];
        if (shift >= value.BitLength)
        {
            return new BitStringValue(result, value.BitLength);
        }

        int limit = value.BitLength - shift;
        for (int i = 0; i < limit; i++)
        {
            if (value.GetBit(i))
            {
                int target = i + shift;
                result[target >> 3] |= (byte)(0x80 >> (target & 7));
            }
        }

        return new BitStringValue(result, value.BitLength);
    }

    public static BitStringValue Concat(BitStringValue left, BitStringValue right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        if (left.BitLength == 0)
        {
            return right;
        }
        if (right.BitLength == 0)
        {
            return left;
        }

        int totalBits = left.BitLength + right.BitLength;
        byte[] result = new byte[(totalBits + 7) >> 3];
        left.AsSpan().CopyTo(result);

        for (int i = 0; i < right.BitLength; i++)
        {
            if (right.GetBit(i))
            {
                int dstBit = left.BitLength + i;
                result[dstBit >> 3] |= (byte)(0x80 >> (dstBit & 7));
            }
        }

        return new BitStringValue(result, totalBits);
    }

    public static BitStringValue Substring(BitStringValue value, int oneBasedStart, int length)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (oneBasedStart < 1)
        {
            throw new StrataStorageException("ST3607", $"Posição inicial SQL de bits deve ser >= 1 (recebido {oneBasedStart}).");
        }
        if (length < 0)
        {
            throw new StrataStorageException("ST3607", $"Comprimento de SUBSTRING de bits não pode ser negativo ({length}).");
        }

        int zeroStart = oneBasedStart - 1;
        if (zeroStart >= value.BitLength || length == 0)
        {
            return BitStringValue.Empty;
        }

        int actualLen = Math.Min(length, value.BitLength - zeroStart);
        byte[] result = new byte[(actualLen + 7) >> 3];
        for (int i = 0; i < actualLen; i++)
        {
            if (value.GetBit(zeroStart + i))
            {
                result[i >> 3] |= (byte)(0x80 >> (i & 7));
            }
        }

        return new BitStringValue(result, actualLen);
    }

    public static int PopCount(BitStringValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        int count = 0;
        foreach (byte b in value.AsSpan())
        {
            count += BitOperations.PopCount(b);
        }
        return count;
    }

    public static int LeadingZeros(BitStringValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        ReadOnlySpan<byte> span = value.AsSpan();
        int remaining = value.BitLength;
        int zeros = 0;

        for (int i = 0; i < span.Length && remaining > 0; i++)
        {
            int bitsInByte = Math.Min(8, remaining);
            byte current = span[i];
            if (bitsInByte == 8 && current == 0)
            {
                zeros += 8;
                remaining -= 8;
                continue;
            }

            for (int bit = 0; bit < bitsInByte; bit++)
            {
                if ((current & (0x80 >> bit)) != 0)
                {
                    return zeros;
                }
                zeros++;
            }
            remaining -= bitsInByte;
        }

        return zeros;
    }

    public static int Compare(BitStringValue left, BitStringValue right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);

        int commonBytes = Math.Min(left.ByteLength, right.ByteLength);
        ReadOnlySpan<byte> leftSpan = left.AsSpan();
        ReadOnlySpan<byte> rightSpan = right.AsSpan();

        int byteCmp = leftSpan.Slice(0, commonBytes).SequenceCompareTo(rightSpan.Slice(0, commonBytes));
        if (byteCmp != 0)
        {
            return byteCmp;
        }

        return left.BitLength.CompareTo(right.BitLength);
    }

    private static BitStringValue CombineBinary(BitStringValue left, BitStringValue right, Func<byte, byte, byte> op)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        if (left.BitLength != right.BitLength)
        {
            throw new StrataStorageException(
                "ST3606",
                $"Operações bit a bit exigem cadeias de mesmo comprimento (esquerdo={left.BitLength}, direito={right.BitLength}).");
        }
        if (left.BitLength == 0)
        {
            return BitStringValue.Empty;
        }

        ReadOnlySpan<byte> lSpan = left.AsSpan();
        ReadOnlySpan<byte> rSpan = right.AsSpan();
        byte[] result = new byte[left.ByteLength];
        for (int i = 0; i < result.Length; i++)
        {
            result[i] = op(lSpan[i], rSpan[i]);
        }

        MaskTrailingUnusedBits(result, left.BitLength);
        return new BitStringValue(result, left.BitLength);
    }

    private static void MaskTrailingUnusedBits(byte[] bytes, int bitLength)
    {
        int remainder = bitLength & 7;
        if (remainder != 0 && bytes.Length > 0)
        {
            byte mask = (byte)(0xFF << (8 - remainder));
            bytes[^1] &= mask;
        }
    }

    private static int ParseHexNibble(char ch, int position)
    {
        if (ch is >= '0' and <= '9')
        {
            return ch - '0';
        }
        if (ch is >= 'a' and <= 'f')
        {
            return 10 + (ch - 'a');
        }
        if (ch is >= 'A' and <= 'F')
        {
            return 10 + (ch - 'A');
        }
        throw new StrataStorageException("ST3603", $"Dígito hexadecimal inválido '{ch}' na posição {position}.");
    }
}
