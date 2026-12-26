using System;
using System.IO;
using System.Numerics;
using Strata.Core.Storage;

namespace Strata.Core.Storage.Codecs;

public enum VarIntDecodeStatus
{
    Success = 0,
    Truncated = 1,
    Overflow = 2,
    NonCanonicalOverlong = 3
}

/// <summary>
/// Serializador e desserializador LEB128 (Little-Endian Base 128) para inteiros de 32 e 64 bits
/// sem sinal e com sinal (via codificação ZigZag), com validação estrita contra truncamento,
/// estouro de largura de bits e codificações redundantes (overlong).
/// </summary>
public static class VarIntLeb128Serializer
{
    public const int MaxBytes32 = 5;
    public const int MaxBytes64 = 10;
    public const int DefaultMaxPrefixedBytes = 16 * 1024 * 1024;

    public static int GetEncodedLength(ulong value)
    {
        if (value == 0UL)
        {
            return 1;
        }
        int activeBits = 64 - BitOperations.LeadingZeroCount(value);
        return (activeBits + 6) / 7;
    }

    public static int GetEncodedLength(uint value)
    {
        return GetEncodedLength((ulong)value);
    }

    public static int GetSignedEncodedLength(long value)
    {
        return GetEncodedLength(EncodeZigZag64(value));
    }

    public static int GetSignedEncodedLength(int value)
    {
        return GetEncodedLength(EncodeZigZag32(value));
    }

    public static ulong EncodeZigZag64(long value)
    {
        return unchecked((ulong)((value << 1) ^ (value >> 63)));
    }

    public static long DecodeZigZag64(ulong encoded)
    {
        return unchecked((long)(encoded >> 1) ^ -(long)(encoded & 1UL));
    }

    public static uint EncodeZigZag32(int value)
    {
        return unchecked((uint)((value << 1) ^ (value >> 31)));
    }

    public static int DecodeZigZag32(uint encoded)
    {
        return unchecked((int)(encoded >> 1) ^ -(int)(encoded & 1U));
    }

    public static bool TryWriteUInt64(Span<byte> destination, ulong value, out int bytesWritten)
    {
        int needed = GetEncodedLength(value);
        if (destination.Length < needed)
        {
            bytesWritten = 0;
            return false;
        }

        ulong remaining = value;
        int pos = 0;
        while (remaining >= 0x80UL)
        {
            destination[pos++] = (byte)((remaining & 0x7FUL) | 0x80UL);
            remaining >>= 7;
        }
        destination[pos++] = (byte)remaining;
        bytesWritten = pos;
        return true;
    }

    public static bool TryWriteUInt32(Span<byte> destination, uint value, out int bytesWritten)
    {
        return TryWriteUInt64(destination, value, out bytesWritten);
    }

    public static bool TryWriteInt64(Span<byte> destination, long value, out int bytesWritten)
    {
        return TryWriteUInt64(destination, EncodeZigZag64(value), out bytesWritten);
    }

    public static bool TryWriteInt32(Span<byte> destination, int value, out int bytesWritten)
    {
        return TryWriteUInt64(destination, EncodeZigZag32(value), out bytesWritten);
    }

    public static int WriteUInt64(Span<byte> destination, ulong value)
    {
        if (!TryWriteUInt64(destination, value, out int written))
        {
            int needed = GetEncodedLength(value);
            throw new StrataStorageException(
                "ST6001",
                $"Buffer de destino insuficiente para varint UInt64: necessário {needed} byte(s), disponível {destination.Length}.");
        }
        return written;
    }

    public static int WriteUInt32(Span<byte> destination, uint value)
    {
        return WriteUInt64(destination, value);
    }

    public static int WriteInt64(Span<byte> destination, long value)
    {
        return WriteUInt64(destination, EncodeZigZag64(value));
    }

    public static int WriteInt32(Span<byte> destination, int value)
    {
        return WriteUInt64(destination, EncodeZigZag32(value));
    }

    public static byte[] EncodeUInt64(ulong value)
    {
        byte[] buffer = new byte[GetEncodedLength(value)];
        _ = WriteUInt64(buffer, value);
        return buffer;
    }

    public static byte[] EncodeUInt32(uint value)
    {
        byte[] buffer = new byte[GetEncodedLength(value)];
        _ = WriteUInt32(buffer, value);
        return buffer;
    }

    public static byte[] EncodeInt64(long value)
    {
        return EncodeUInt64(EncodeZigZag64(value));
    }

    public static byte[] EncodeInt32(int value)
    {
        return EncodeUInt32(EncodeZigZag32(value));
    }

    public static VarIntDecodeStatus TryReadUInt64(
        ReadOnlySpan<byte> source,
        out ulong value,
        out int bytesRead,
        bool rejectOverlong = true)
    {
        value = 0UL;
        bytesRead = 0;
        if (source.IsEmpty)
        {
            return VarIntDecodeStatus.Truncated;
        }

        ulong accumulator = 0UL;
        int limit = Math.Min(source.Length, MaxBytes64);
        for (int i = 0; i < limit; i++)
        {
            byte b = source[i];
            bool hasContinuation = (b & 0x80) != 0;
            if (i == MaxBytes64 - 1 && (hasContinuation || b > 0x01))
            {
                return VarIntDecodeStatus.Overflow;
            }
            if (rejectOverlong && !hasContinuation && i > 0 && b == 0)
            {
                return VarIntDecodeStatus.NonCanonicalOverlong;
            }

            accumulator |= (ulong)(b & 0x7F) << (i * 7);
            if (!hasContinuation)
            {
                value = accumulator;
                bytesRead = i + 1;
                return VarIntDecodeStatus.Success;
            }
        }

        return source.Length < MaxBytes64
            ? VarIntDecodeStatus.Truncated
            : VarIntDecodeStatus.Overflow;
    }

    public static VarIntDecodeStatus TryReadUInt32(
        ReadOnlySpan<byte> source,
        out uint value,
        out int bytesRead,
        bool rejectOverlong = true)
    {
        value = 0U;
        bytesRead = 0;
        if (source.IsEmpty)
        {
            return VarIntDecodeStatus.Truncated;
        }

        uint accumulator = 0U;
        int limit = Math.Min(source.Length, MaxBytes32);
        for (int i = 0; i < limit; i++)
        {
            byte b = source[i];
            bool hasContinuation = (b & 0x80) != 0;
            if (i == MaxBytes32 - 1 && (hasContinuation || b > 0x0F))
            {
                return VarIntDecodeStatus.Overflow;
            }
            if (rejectOverlong && !hasContinuation && i > 0 && b == 0)
            {
                return VarIntDecodeStatus.NonCanonicalOverlong;
            }

            accumulator |= (uint)(b & 0x7F) << (i * 7);
            if (!hasContinuation)
            {
                value = accumulator;
                bytesRead = i + 1;
                return VarIntDecodeStatus.Success;
            }
        }

        return source.Length < MaxBytes32
            ? VarIntDecodeStatus.Truncated
            : VarIntDecodeStatus.Overflow;
    }

    public static VarIntDecodeStatus TryReadInt64(
        ReadOnlySpan<byte> source,
        out long value,
        out int bytesRead,
        bool rejectOverlong = true)
    {
        VarIntDecodeStatus status = TryReadUInt64(source, out ulong raw, out bytesRead, rejectOverlong);
        value = status == VarIntDecodeStatus.Success ? DecodeZigZag64(raw) : 0L;
        return status;
    }

    public static VarIntDecodeStatus TryReadInt32(
        ReadOnlySpan<byte> source,
        out int value,
        out int bytesRead,
        bool rejectOverlong = true)
    {
        VarIntDecodeStatus status = TryReadUInt32(source, out uint raw, out bytesRead, rejectOverlong);
        value = status == VarIntDecodeStatus.Success ? DecodeZigZag32(raw) : 0;
        return status;
    }

    public static ulong ReadUInt64(ReadOnlySpan<byte> source, out int bytesRead, bool rejectOverlong = true)
    {
        VarIntDecodeStatus status = TryReadUInt64(source, out ulong value, out bytesRead, rejectOverlong);
        EnsureDecodeSucceeded(status, "UInt64");
        return value;
    }

    public static uint ReadUInt32(ReadOnlySpan<byte> source, out int bytesRead, bool rejectOverlong = true)
    {
        VarIntDecodeStatus status = TryReadUInt32(source, out uint value, out bytesRead, rejectOverlong);
        EnsureDecodeSucceeded(status, "UInt32");
        return value;
    }

    public static long ReadInt64(ReadOnlySpan<byte> source, out int bytesRead, bool rejectOverlong = true)
    {
        VarIntDecodeStatus status = TryReadInt64(source, out long value, out bytesRead, rejectOverlong);
        EnsureDecodeSucceeded(status, "Int64");
        return value;
    }

    public static int ReadInt32(ReadOnlySpan<byte> source, out int bytesRead, bool rejectOverlong = true)
    {
        VarIntDecodeStatus status = TryReadInt32(source, out int value, out bytesRead, rejectOverlong);
        EnsureDecodeSucceeded(status, "Int32");
        return value;
    }

    public static int MeasureVarIntSpan(ReadOnlySpan<byte> source, bool rejectOverlong = true)
    {
        _ = ReadUInt64(source, out int bytesRead, rejectOverlong);
        return bytesRead;
    }

    public static byte[] EncodeSequenceUInt64(ReadOnlySpan<ulong> values)
    {
        int totalBytes = 0;
        for (int i = 0; i < values.Length; i++)
        {
            totalBytes += GetEncodedLength(values[i]);
        }

        byte[] output = new byte[totalBytes];
        int offset = 0;
        for (int i = 0; i < values.Length; i++)
        {
            offset += WriteUInt64(output.AsSpan(offset), values[i]);
        }
        return output;
    }

    public static ulong[] DecodeSequenceUInt64(
        ReadOnlySpan<byte> source,
        int expectedCount,
        out int totalBytesRead,
        bool rejectOverlong = true)
    {
        if (expectedCount < 0)
        {
            throw new StrataStorageException("ST6005", $"Quantidade esperada de varints inválida: {expectedCount}.");
        }

        ulong[] values = new ulong[expectedCount];
        int offset = 0;
        for (int i = 0; i < expectedCount; i++)
        {
            values[i] = ReadUInt64(source[offset..], out int step, rejectOverlong);
            offset += step;
        }
        totalBytesRead = offset;
        return values;
    }

    public static int WriteLengthPrefixedBytes(Span<byte> destination, ReadOnlySpan<byte> payload)
    {
        int lenPrefixBytes = GetEncodedLength((uint)payload.Length);
        int totalRequired = lenPrefixBytes + payload.Length;
        if (destination.Length < totalRequired)
        {
            throw new StrataStorageException(
                "ST6006",
                $"Buffer insuficiente para gravar payload prefixado ({totalRequired} bytes necessários, {destination.Length} disponíveis).");
        }

        int written = WriteUInt32(destination, (uint)payload.Length);
        payload.CopyTo(destination[written..]);
        return written + payload.Length;
    }

    public static ReadOnlySpan<byte> ReadLengthPrefixedBytes(
        ReadOnlySpan<byte> source,
        out int totalBytesConsumed,
        int maxPayloadLength = DefaultMaxPrefixedBytes,
        bool rejectOverlong = true)
    {
        if (maxPayloadLength < 0)
        {
            throw new StrataStorageException("ST6007", $"Limite máximo de payload inválido: {maxPayloadLength}.");
        }

        uint length = ReadUInt32(source, out int prefixBytes, rejectOverlong);
        if (length > (uint)maxPayloadLength)
        {
            throw new StrataStorageException(
                "ST6008",
                $"Comprimento prefixado ({length} bytes) excede o máximo permitido ({maxPayloadLength}).");
        }

        int intLen = (int)length;
        if (source.Length - prefixBytes < intLen)
        {
            throw new StrataStorageException(
                "ST6009",
                $"Payload prefixado truncado: esperado {intLen} byte(s), disponível {source.Length - prefixBytes}.");
        }

        totalBytesConsumed = prefixBytes + intLen;
        return source.Slice(prefixBytes, intLen);
    }

    public static int WriteToStream(Stream stream, ulong value)
    {
        ArgumentNullException.ThrowIfNull(stream);
        Span<byte> scratch = stackalloc byte[MaxBytes64];
        int written = WriteUInt64(scratch, value);
        stream.Write(scratch[..written]);
        return written;
    }

    public static ulong ReadFromStream(Stream stream, out int bytesRead, bool rejectOverlong = true)
    {
        ArgumentNullException.ThrowIfNull(stream);
        Span<byte> collected = stackalloc byte[MaxBytes64];
        int count = 0;

        while (count < MaxBytes64)
        {
            int nextByte = stream.ReadByte();
            if (nextByte < 0)
            {
                throw new StrataStorageException("ST6002", "Fim inesperado do stream ao ler varint LEB128.");
            }
            collected[count++] = (byte)nextByte;
            if ((nextByte & 0x80) == 0)
            {
                return ReadUInt64(collected[..count], out bytesRead, rejectOverlong);
            }
        }

        throw new StrataStorageException("ST6003", "Varint LEB128 excede o máximo de 10 bytes (overflow de 64 bits).");
    }

    private static void EnsureDecodeSucceeded(VarIntDecodeStatus status, string targetTypeName)
    {
        switch (status)
        {
            case VarIntDecodeStatus.Success:
                return;
            case VarIntDecodeStatus.Truncated:
                throw new StrataStorageException("ST6002", $"Varint LEB128 para {targetTypeName} está truncado.");
            case VarIntDecodeStatus.Overflow:
                throw new StrataStorageException("ST6003", $"Varint LEB128 excede a largura máxima de {targetTypeName}.");
            case VarIntDecodeStatus.NonCanonicalOverlong:
                throw new StrataStorageException("ST6004", $"Varint LEB128 para {targetTypeName} possui codificação overlong não canônica.");
            default:
                throw new StrataStorageException("ST6004", $"Falha desconhecida ao decodificar varint LEB128 ({status}).");
        }
    }
}
