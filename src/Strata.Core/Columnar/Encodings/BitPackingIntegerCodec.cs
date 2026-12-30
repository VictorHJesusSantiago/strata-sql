using System;
using System.IO;
using System.Numerics;

namespace Strata.Core.Columnar.Encodings;

public static class BitPackingIntegerCodec
{
    public const byte MagicByte = 0xB1;
    public const byte FormatVersion = 0x01;
    public const int HeaderSize = 7;

    public static int ComputeBitWidth(ulong maxValue)
    {
        if (maxValue == 0)
        {
            return 0;
        }

        return BitOperations.Log2(maxValue) + 1;
    }

    public static int ComputeBitWidth(ReadOnlySpan<ulong> values)
    {
        ulong combined = 0;
        for (int i = 0; i < values.Length; i++)
        {
            combined |= values[i];
        }

        return ComputeBitWidth(combined);
    }

    public static int CalculatePackedByteLength(int count, int bitWidth)
    {
        if (count < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(count), "Count must be non-negative.");
        }

        ValidateBitWidth(bitWidth);
        long totalBits = (long)count * bitWidth;
        long payloadBytes = (totalBits + 7) / 8;
        return checked(HeaderSize + (int)payloadBytes);
    }

    public static byte[] Encode(ReadOnlySpan<ulong> values, int? forcedBitWidth = null)
    {
        int bitWidth = forcedBitWidth ?? ComputeBitWidth(values);
        ValidateBitWidth(bitWidth);

        if (forcedBitWidth.HasValue && bitWidth < 64)
        {
            ulong maxAllowed = bitWidth == 0 ? 0UL : (1UL << bitWidth) - 1UL;
            for (int i = 0; i < values.Length; i++)
            {
                if (values[i] > maxAllowed)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(forcedBitWidth),
                        $"Value {values[i]} at index {i} exceeds maximum for bit width {bitWidth}.");
                }
            }
        }

        int totalBytes = CalculatePackedByteLength(values.Length, bitWidth);
        byte[] buffer = new byte[totalBytes];
        buffer[0] = MagicByte;
        buffer[1] = FormatVersion;
        buffer[2] = (byte)bitWidth;
        WriteInt32LittleEndian(buffer.AsSpan(3, 4), values.Length);

        if (values.Length > 0 && bitWidth > 0)
        {
            PackBits(values, bitWidth, buffer.AsSpan(HeaderSize));
        }

        return buffer;
    }

    public static ulong[] Decode(ReadOnlySpan<byte> data)
    {
        ReadHeader(data, out int count, out int bitWidth, out int payloadBytes);
        if (data.Length != HeaderSize + payloadBytes)
        {
            throw new InvalidDataException(
                $"Invalid packed buffer length: expected {HeaderSize + payloadBytes}, got {data.Length}.");
        }

        ulong[] result = new ulong[count];
        if (count > 0 && bitWidth > 0)
        {
            UnpackBits(data.Slice(HeaderSize, payloadBytes), bitWidth, result);
        }

        return result;
    }

    public static int DecodeInto(ReadOnlySpan<byte> data, Span<ulong> destination)
    {
        ReadHeader(data, out int count, out int bitWidth, out int payloadBytes);
        if (data.Length < HeaderSize + payloadBytes)
        {
            throw new InvalidDataException(
                $"Truncated packed buffer: expected at least {HeaderSize + payloadBytes}, got {data.Length}.");
        }

        if (destination.Length < count)
        {
            throw new ArgumentException(
                $"Destination span length ({destination.Length}) is smaller than decoded count ({count}).",
                nameof(destination));
        }

        Span<ulong> target = destination.Slice(0, count);
        if (count == 0)
        {
            return 0;
        }

        if (bitWidth == 0)
        {
            target.Clear();
            return count;
        }

        UnpackBits(data.Slice(HeaderSize, payloadBytes), bitWidth, target);
        return count;
    }

    public static byte[] EncodeSigned(ReadOnlySpan<long> values)
    {
        ulong[] zigzag = new ulong[values.Length];
        for (int i = 0; i < values.Length; i++)
        {
            zigzag[i] = ZigZagEncode(values[i]);
        }

        return Encode(zigzag);
    }

    public static long[] DecodeSigned(ReadOnlySpan<byte> data)
    {
        ulong[] unsignedValues = Decode(data);
        long[] result = new long[unsignedValues.Length];
        for (int i = 0; i < unsignedValues.Length; i++)
        {
            result[i] = ZigZagDecode(unsignedValues[i]);
        }

        return result;
    }

    public static ulong ZigZagEncode(long value)
    {
        return unchecked((ulong)((value << 1) ^ (value >> 63)));
    }

    public static long ZigZagDecode(ulong value)
    {
        return unchecked((long)(value >> 1) ^ -(long)(value & 1UL));
    }

    public static byte[] EncodeRaw(ReadOnlySpan<ulong> values, int bitWidth)
    {
        ValidateBitWidth(bitWidth);
        if (values.Length == 0 || bitWidth == 0)
        {
            return Array.Empty<byte>();
        }

        int payloadBytes = (int)(((long)values.Length * bitWidth + 7) / 8);
        byte[] payload = new byte[payloadBytes];
        PackBits(values, bitWidth, payload);
        return payload;
    }

    public static void DecodeRaw(ReadOnlySpan<byte> payload, int bitWidth, Span<ulong> destination)
    {
        ValidateBitWidth(bitWidth);
        if (destination.Length == 0)
        {
            return;
        }

        if (bitWidth == 0)
        {
            destination.Clear();
            return;
        }

        int requiredBytes = (int)(((long)destination.Length * bitWidth + 7) / 8);
        if (payload.Length < requiredBytes)
        {
            throw new InvalidDataException(
                $"Truncated raw bit-packed payload: expected at least {requiredBytes} bytes, got {payload.Length}.");
        }

        UnpackBits(payload.Slice(0, requiredBytes), bitWidth, destination);
    }

    public static double ComputeCompressionRatio(int count, int encodedByteLength)
    {
        if (count < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(count), "Count must be non-negative.");
        }

        if (encodedByteLength <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(encodedByteLength), "Encoded byte length must be positive.");
        }

        if (count == 0)
        {
            return 0.0;
        }

        return (count * 8.0) / encodedByteLength;
    }

    private static void ReadHeader(
        ReadOnlySpan<byte> data,
        out int count,
        out int bitWidth,
        out int payloadBytes)
    {
        if (data.Length < HeaderSize)
        {
            throw new InvalidDataException($"Header too short: expected {HeaderSize} bytes, got {data.Length}.");
        }

        if (data[0] != MagicByte)
        {
            throw new InvalidDataException($"Invalid magic byte: expected 0x{MagicByte:X2}, got 0x{data[0]:X2}.");
        }

        if (data[1] != FormatVersion)
        {
            throw new InvalidDataException($"Unsupported format version: {data[1]}.");
        }

        bitWidth = data[2];
        if (bitWidth > 64)
        {
            throw new InvalidDataException($"Invalid bit width in header: {bitWidth}.");
        }

        count = ReadInt32LittleEndian(data.Slice(3, 4));
        if (count < 0)
        {
            throw new InvalidDataException($"Negative element count in header: {count}.");
        }

        long totalBits = (long)count * bitWidth;
        payloadBytes = checked((int)((totalBits + 7) / 8));
    }

    private static void PackBits(ReadOnlySpan<ulong> values, int bitWidth, Span<byte> destination)
    {
        int bitOffset = 0;
        for (int i = 0; i < values.Length; i++)
        {
            ulong value = values[i];
            int remaining = bitWidth;
            while (remaining > 0)
            {
                int byteIndex = bitOffset >> 3;
                int bitInByte = bitOffset & 7;
                int writable = Math.Min(remaining, 8 - bitInByte);
                int mask = (1 << writable) - 1;
                byte chunk = (byte)((value & (ulong)mask) << bitInByte);
                destination[byteIndex] |= chunk;

                value >>= writable;
                remaining -= writable;
                bitOffset += writable;
            }
        }
    }

    private static void UnpackBits(ReadOnlySpan<byte> source, int bitWidth, Span<ulong> destination)
    {
        int bitOffset = 0;
        for (int i = 0; i < destination.Length; i++)
        {
            ulong value = 0;
            int valueShift = 0;
            int remaining = bitWidth;
            while (remaining > 0)
            {
                int byteIndex = bitOffset >> 3;
                int bitInByte = bitOffset & 7;
                int readable = Math.Min(remaining, 8 - bitInByte);
                int mask = (1 << readable) - 1;
                ulong chunk = (ulong)((source[byteIndex] >> bitInByte) & mask);
                value |= chunk << valueShift;

                valueShift += readable;
                remaining -= readable;
                bitOffset += readable;
            }

            destination[i] = value;
        }
    }

    private static void ValidateBitWidth(int bitWidth)
    {
        if (bitWidth < 0 || bitWidth > 64)
        {
            throw new ArgumentOutOfRangeException(nameof(bitWidth), "Bit width must be between 0 and 64.");
        }
    }

    private static void WriteInt32LittleEndian(Span<byte> destination, int value)
    {
        uint u = (uint)value;
        destination[0] = (byte)u;
        destination[1] = (byte)(u >> 8);
        destination[2] = (byte)(u >> 16);
        destination[3] = (byte)(u >> 24);
    }

    private static int ReadInt32LittleEndian(ReadOnlySpan<byte> source)
    {
        uint u = (uint)source[0]
            | ((uint)source[1] << 8)
            | ((uint)source[2] << 16)
            | ((uint)source[3] << 24);
        return (int)u;
    }
}
