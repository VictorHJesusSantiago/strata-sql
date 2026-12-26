using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text;
using Strata.Core.Storage;

namespace Strata.Core.Functions.Math;

/// <summary>
/// Biblioteca de funções escalares bit a bit SQL para inteiros de 64 bits e buffers binários:
/// álgebra booleana, deslocamentos validados, rotações, manipulação de campos de bits,
/// contagem populacional (BIT_COUNT), varredura de zeros e conversão binária.
/// </summary>
public static class BitwiseScalarFunctions
{
    public const int BitWidthInt64 = 64;

    public static long BitwiseAnd(long left, long right) => left & right;

    public static long? BitwiseAnd(long? left, long? right) => left.HasValue && right.HasValue ? left.Value & right.Value : null;

    public static long BitwiseOr(long left, long right) => left | right;

    public static long? BitwiseOr(long? left, long? right) => left.HasValue && right.HasValue ? left.Value | right.Value : null;

    public static long BitwiseXor(long left, long right) => left ^ right;

    public static long? BitwiseXor(long? left, long? right) => left.HasValue && right.HasValue ? left.Value ^ right.Value : null;

    public static long BitwiseNot(long value) => ~value;

    public static long? BitwiseNot(long? value) => value.HasValue ? ~value.Value : null;

    public static long ShiftLeft(long value, int shift)
    {
        ValidateShiftAmount(shift);
        return value << shift;
    }

    public static long? ShiftLeft(long? value, int? shift) =>
        value.HasValue && shift.HasValue ? ShiftLeft(value.Value, shift.Value) : null;

    public static long ShiftRightArithmetic(long value, int shift)
    {
        ValidateShiftAmount(shift);
        return value >> shift;
    }

    public static long? ShiftRightArithmetic(long? value, int? shift) =>
        value.HasValue && shift.HasValue ? ShiftRightArithmetic(value.Value, shift.Value) : null;

    public static long ShiftRightLogical(long value, int shift)
    {
        ValidateShiftAmount(shift);
        return unchecked((long)((ulong)value >> shift));
    }

    public static long? ShiftRightLogical(long? value, int? shift) =>
        value.HasValue && shift.HasValue ? ShiftRightLogical(value.Value, shift.Value) : null;

    public static long RotateLeft(long value, int distance)
    {
        int offset = NormalizeRotationDistance(distance);
        return unchecked((long)BitOperations.RotateLeft((ulong)value, offset));
    }

    public static long RotateRight(long value, int distance)
    {
        int offset = NormalizeRotationDistance(distance);
        return unchecked((long)BitOperations.RotateRight((ulong)value, offset));
    }

    public static int GetBit(long value, int bitIndex)
    {
        ValidateBitIndex(bitIndex);
        return (int)(((ulong)value >> bitIndex) & 1UL);
    }

    public static long SetBit(long value, int bitIndex, int bitValue)
    {
        ValidateBitIndex(bitIndex);
        if (bitValue != 0 && bitValue != 1)
        {
            throw new StrataStorageException("ST4332", $"Valor de bit deve ser 0 ou 1 em SET_BIT() (recebido {bitValue}).");
        }

        ulong mask = 1UL << bitIndex;
        ulong updated = bitValue == 1 ? ((ulong)value | mask) : ((ulong)value & ~mask);
        return unchecked((long)updated);
    }

    public static long ClearBit(long value, int bitIndex)
    {
        ValidateBitIndex(bitIndex);
        return unchecked((long)((ulong)value & ~(1UL << bitIndex)));
    }

    public static long ToggleBit(long value, int bitIndex)
    {
        ValidateBitIndex(bitIndex);
        return unchecked((long)((ulong)value ^ (1UL << bitIndex)));
    }

    public static long ExtractBitField(long value, int offset, int width)
    {
        ValidateBitFieldRange(offset, width);
        ulong shifted = (ulong)value >> offset;
        ulong mask = width == BitWidthInt64 ? ulong.MaxValue : ((1UL << width) - 1UL);
        return unchecked((long)(shifted & mask));
    }

    public static long InsertBitField(long target, int offset, int width, long fieldValue)
    {
        ValidateBitFieldRange(offset, width);
        ulong mask = width == BitWidthInt64 ? ulong.MaxValue : ((1UL << width) - 1UL);
        ulong positionedMask = mask << offset;
        ulong cleared = (ulong)target & ~positionedMask;
        ulong inserted = ((ulong)fieldValue & mask) << offset;
        return unchecked((long)(cleared | inserted));
    }

    public static int BitCount(long value) => BitOperations.PopCount((ulong)value);

    public static int? BitCount(long? value) => value.HasValue ? BitCount(value.Value) : null;

    public static long BitCountBytes(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        long total = 0L;
        for (int i = 0; i < bytes.Length; i++)
        {
            total += BitOperations.PopCount(bytes[i]);
        }
        return total;
    }

    public static int LeadingZeroCount(long value) => BitOperations.LeadingZeroCount((ulong)value);

    public static int TrailingZeroCount(long value) => BitOperations.TrailingZeroCount((ulong)value);

    public static int HighestSetBitIndex(long value)
    {
        if (value == 0L)
        {
            return -1;
        }
        return (BitWidthInt64 - 1) - BitOperations.LeadingZeroCount((ulong)value);
    }

    public static int LowestSetBitIndex(long value)
    {
        if (value == 0L)
        {
            return -1;
        }
        return BitOperations.TrailingZeroCount((ulong)value);
    }

    public static bool IsPowerOfTwo(long value) => value > 0L && BitOperations.IsPow2(value);

    public static long ReverseBits(long value)
    {
        ulong x = (ulong)value;
        x = ((x & 0x5555_5555_5555_5555UL) << 1) | ((x >> 1) & 0x5555_5555_5555_5555UL);
        x = ((x & 0x3333_3333_3333_3333UL) << 2) | ((x >> 2) & 0x3333_3333_3333_3333UL);
        x = ((x & 0x0F0F_0F0F_0F0F_0F0FUL) << 4) | ((x >> 4) & 0x0F0F_0F0F_0F0F_0F0FUL);
        x = ((x & 0x00FF_00FF_00FF_00FFUL) << 8) | ((x >> 8) & 0x00FF_00FF_00FF_00FFUL);
        x = ((x & 0x0000_FFFF_0000_FFFFUL) << 16) | ((x >> 16) & 0x0000_FFFF_0000_FFFFUL);
        x = (x << 32) | (x >> 32);
        return unchecked((long)x);
    }

    public static byte[] BitwiseAndBytes(byte[] left, byte[] right)
    {
        ValidateEqualByteArrays(left, right, "BITAND");
        byte[] result = new byte[left.Length];
        for (int i = 0; i < left.Length; i++)
        {
            result[i] = (byte)(left[i] & right[i]);
        }
        return result;
    }

    public static byte[] BitwiseOrBytes(byte[] left, byte[] right)
    {
        ValidateEqualByteArrays(left, right, "BITOR");
        byte[] result = new byte[left.Length];
        for (int i = 0; i < left.Length; i++)
        {
            result[i] = (byte)(left[i] | right[i]);
        }
        return result;
    }

    public static byte[] BitwiseXorBytes(byte[] left, byte[] right)
    {
        ValidateEqualByteArrays(left, right, "BITXOR");
        byte[] result = new byte[left.Length];
        for (int i = 0; i < left.Length; i++)
        {
            result[i] = (byte)(left[i] ^ right[i]);
        }
        return result;
    }

    public static byte[] BitwiseNotBytes(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        byte[] result = new byte[bytes.Length];
        for (int i = 0; i < bytes.Length; i++)
        {
            result[i] = (byte)~bytes[i];
        }
        return result;
    }

    public static string ToBinaryString(long value, int minWidth = 1)
    {
        if (minWidth < 1 || minWidth > BitWidthInt64)
        {
            throw new StrataStorageException("ST4334", $"Largura mínima binária {minWidth} deve estar em [1, 64].");
        }

        ulong u = (ulong)value;
        int highest = u == 0UL ? 0 : (BitWidthInt64 - 1) - BitOperations.LeadingZeroCount(u);
        int width = System.Math.Max(minWidth, highest + 1);
        StringBuilder sb = new(width);
        for (int i = width - 1; i >= 0; i--)
        {
            sb.Append(((u >> i) & 1UL) == 1UL ? '1' : '0');
        }
        return sb.ToString();
    }

    public static long FromBinaryString(string? binary)
    {
        if (string.IsNullOrWhiteSpace(binary))
        {
            throw new StrataStorageException("ST4334", "Cadeia binária não pode ser nula ou vazia.");
        }

        ReadOnlySpan<char> span = binary.AsSpan().Trim();
        if (span.StartsWith("0b", StringComparison.OrdinalIgnoreCase))
        {
            span = span.Slice(2);
        }

        ulong acc = 0UL;
        int bitDigits = 0;
        for (int i = 0; i < span.Length; i++)
        {
            char ch = span[i];
            if (ch == '_')
            {
                continue;
            }
            if (ch != '0' && ch != '1')
            {
                throw new StrataStorageException("ST4334", $"Caractere inválido '{ch}' em literal binário.");
            }
            bitDigits++;
            if (bitDigits > BitWidthInt64)
            {
                throw new StrataStorageException("ST4334", "Literal binário excede a largura máxima de 64 bits.");
            }
            acc = (acc << 1) | (ch == '1' ? 1UL : 0UL);
        }

        if (bitDigits == 0)
        {
            throw new StrataStorageException("ST4334", "Literal binário não contém dígitos 0 ou 1.");
        }
        return unchecked((long)acc);
    }

    public static long? Evaluate(string functionName, IReadOnlyList<long?> arguments)
    {
        if (string.IsNullOrWhiteSpace(functionName))
        {
            throw new StrataStorageException("ST4335", "Nome da função bit a bit não pode ser vazio.");
        }
        ArgumentNullException.ThrowIfNull(arguments);

        string op = functionName.Trim().ToUpperInvariant();
        int expectedArity = op switch
        {
            "BITNOT" or "BIT_COUNT" or "LEADING_ZEROS" or "TRAILING_ZEROS" or "REVERSE_BITS" => 1,
            "BITAND" or "BITOR" or "BITXOR" or "SHL" or "SHR" or "USHR" or "ROTL" or "ROTR" or "GET_BIT" or "CLEAR_BIT" or "TOGGLE_BIT" => 2,
            "SET_BIT" => 3,
            _ => throw new StrataStorageException("ST4335", $"Função bit a bit desconhecida: '{functionName}'.")
        };

        if (arguments.Count != expectedArity)
        {
            throw new StrataStorageException("ST4335", $"Função {op} espera {expectedArity} argumento(s) (recebido {arguments.Count}).");
        }

        for (int i = 0; i < arguments.Count; i++)
        {
            if (!arguments[i].HasValue)
            {
                return null;
            }
        }

        long a = arguments[0]!.Value;
        return op switch
        {
            "BITNOT" => BitwiseNot(a),
            "BIT_COUNT" => BitCount(a),
            "LEADING_ZEROS" => LeadingZeroCount(a),
            "TRAILING_ZEROS" => TrailingZeroCount(a),
            "REVERSE_BITS" => ReverseBits(a),
            "BITAND" => BitwiseAnd(a, arguments[1]!.Value),
            "BITOR" => BitwiseOr(a, arguments[1]!.Value),
            "BITXOR" => BitwiseXor(a, arguments[1]!.Value),
            "SHL" => ShiftLeft(a, ToCheckedInt32(arguments[1]!.Value, op)),
            "SHR" => ShiftRightArithmetic(a, ToCheckedInt32(arguments[1]!.Value, op)),
            "USHR" => ShiftRightLogical(a, ToCheckedInt32(arguments[1]!.Value, op)),
            "ROTL" => RotateLeft(a, ToCheckedInt32(arguments[1]!.Value, op)),
            "ROTR" => RotateRight(a, ToCheckedInt32(arguments[1]!.Value, op)),
            "GET_BIT" => GetBit(a, ToCheckedInt32(arguments[1]!.Value, op)),
            "CLEAR_BIT" => ClearBit(a, ToCheckedInt32(arguments[1]!.Value, op)),
            "TOGGLE_BIT" => ToggleBit(a, ToCheckedInt32(arguments[1]!.Value, op)),
            "SET_BIT" => SetBit(a, ToCheckedInt32(arguments[1]!.Value, op), ToCheckedInt32(arguments[2]!.Value, op)),
            _ => throw new StrataStorageException("ST4335", $"Função bit a bit desconhecida: '{functionName}'.")
        };
    }

    private static void ValidateShiftAmount(int shift)
    {
        if (shift < 0 || shift >= BitWidthInt64)
        {
            throw new StrataStorageException("ST4330", $"Deslocamento de bits {shift} fora do intervalo válido [0, {BitWidthInt64 - 1}].");
        }
    }

    private static void ValidateBitIndex(int bitIndex)
    {
        if (bitIndex < 0 || bitIndex >= BitWidthInt64)
        {
            throw new StrataStorageException("ST4331", $"Índice de bit {bitIndex} fora do intervalo válido [0, {BitWidthInt64 - 1}].");
        }
    }

    private static void ValidateBitFieldRange(int offset, int width)
    {
        if (offset < 0 || offset >= BitWidthInt64 || width < 1 || (offset + width) > BitWidthInt64)
        {
            throw new StrataStorageException(
                "ST4331",
                $"Campo de bits (offset={offset}, width={width}) fora dos limites de 64 bits.");
        }
    }

    private static void ValidateEqualByteArrays(byte[] left, byte[] right, string op)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        if (left.Length != right.Length)
        {
            throw new StrataStorageException(
                "ST4333",
                $"Buffers binários em {op} devem ter o mesmo comprimento ({left.Length} != {right.Length}).");
        }
    }

    private static int NormalizeRotationDistance(int distance)
    {
        int rem = distance % BitWidthInt64;
        return rem < 0 ? rem + BitWidthInt64 : rem;
    }

    private static int ToCheckedInt32(long value, string op)
    {
        if (value < int.MinValue || value > int.MaxValue)
        {
            throw new StrataStorageException("ST4330", $"Parâmetro inteiro '{value}' fora dos limites de Int32 em {op}().");
        }
        return (int)value;
    }
}
