using System;
using System.Collections.Generic;
using System.IO;

namespace Strata.Core.Columnar.Encodings;

public static class FrameOfReferenceEncoder
{
    public const byte MagicByte = 0xF0;
    public const byte FormatVersion = 0x01;
    public const byte FlagDelta = 0x01;
    public const byte FlagBlockwise = 0x02;
    public const int SingleFrameHeaderSize = 16;
    public const int DeltaFrameHeaderSize = 24;
    public const int BlockwiseHeaderSize = 12;

    public static byte[] Encode(ReadOnlySpan<long> values)
    {
        if (values.Length == 0)
        {
            byte[] empty = new byte[SingleFrameHeaderSize];
            WriteCommonHeader(empty, flags: 0, bitWidth: 0, count: 0);
            WriteInt64LittleEndian(empty.AsSpan(8, 8), 0);
            return empty;
        }

        long minValue = values[0];
        for (int i = 1; i < values.Length; i++)
        {
            if (values[i] < minValue)
            {
                minValue = values[i];
            }
        }

        ulong[] offsets = new ulong[values.Length];
        ulong combined = 0;
        for (int i = 0; i < values.Length; i++)
        {
            ulong offset = unchecked((ulong)values[i] - (ulong)minValue);
            offsets[i] = offset;
            combined |= offset;
        }

        int bitWidth = BitPackingIntegerCodec.ComputeBitWidth(combined);
        byte[] payload = BitPackingIntegerCodec.EncodeRaw(offsets, bitWidth);
        byte[] result = new byte[SingleFrameHeaderSize + payload.Length];
        WriteCommonHeader(result, flags: 0, bitWidth: bitWidth, count: values.Length);
        WriteInt64LittleEndian(result.AsSpan(8, 8), minValue);
        payload.CopyTo(result.AsSpan(SingleFrameHeaderSize));
        return result;
    }

    public static long[] Decode(ReadOnlySpan<byte> data)
    {
        ReadCommonHeader(data, out byte flags, out int bitWidth, out int count);
        if ((flags & FlagBlockwise) != 0)
        {
            return DecodeBlockwise(data);
        }

        if ((flags & FlagDelta) != 0)
        {
            return DecodeDelta(data);
        }

        if (data.Length < SingleFrameHeaderSize)
        {
            throw new InvalidDataException($"Truncated FOR header: {data.Length} bytes.");
        }

        long minValue = ReadInt64LittleEndian(data.Slice(8, 8));
        if (count == 0)
        {
            return Array.Empty<long>();
        }

        int expectedPayload = (int)(((long)count * bitWidth + 7) / 8);
        if (data.Length != SingleFrameHeaderSize + expectedPayload)
        {
            throw new InvalidDataException(
                $"Invalid FOR buffer length: expected {SingleFrameHeaderSize + expectedPayload}, got {data.Length}.");
        }

        ulong[] offsets = new ulong[count];
        BitPackingIntegerCodec.DecodeRaw(data.Slice(SingleFrameHeaderSize, expectedPayload), bitWidth, offsets);

        long[] result = new long[count];
        for (int i = 0; i < count; i++)
        {
            result[i] = unchecked((long)((ulong)minValue + offsets[i]));
        }

        return result;
    }

    public static byte[] EncodeDelta(ReadOnlySpan<long> values)
    {
        if (values.Length == 0)
        {
            byte[] empty = new byte[DeltaFrameHeaderSize];
            WriteCommonHeader(empty, flags: FlagDelta, bitWidth: 0, count: 0);
            WriteInt64LittleEndian(empty.AsSpan(8, 8), 0);
            WriteInt64LittleEndian(empty.AsSpan(16, 8), 0);
            return empty;
        }

        long firstValue = values[0];
        if (values.Length == 1)
        {
            byte[] single = new byte[DeltaFrameHeaderSize];
            WriteCommonHeader(single, flags: FlagDelta, bitWidth: 0, count: 1);
            WriteInt64LittleEndian(single.AsSpan(8, 8), firstValue);
            WriteInt64LittleEndian(single.AsSpan(16, 8), 0);
            return single;
        }

        int deltaCount = values.Length - 1;
        long[] deltas = new long[deltaCount];
        long minDelta = long.MaxValue;
        for (int i = 0; i < deltaCount; i++)
        {
            long d = unchecked(values[i + 1] - values[i]);
            deltas[i] = d;
            if (d < minDelta)
            {
                minDelta = d;
            }
        }

        ulong[] offsets = new ulong[deltaCount];
        ulong combined = 0;
        for (int i = 0; i < deltaCount; i++)
        {
            ulong offset = unchecked((ulong)deltas[i] - (ulong)minDelta);
            offsets[i] = offset;
            combined |= offset;
        }

        int bitWidth = BitPackingIntegerCodec.ComputeBitWidth(combined);
        byte[] payload = BitPackingIntegerCodec.EncodeRaw(offsets, bitWidth);
        byte[] result = new byte[DeltaFrameHeaderSize + payload.Length];
        WriteCommonHeader(result, flags: FlagDelta, bitWidth: bitWidth, count: values.Length);
        WriteInt64LittleEndian(result.AsSpan(8, 8), firstValue);
        WriteInt64LittleEndian(result.AsSpan(16, 8), minDelta);
        payload.CopyTo(result.AsSpan(DeltaFrameHeaderSize));
        return result;
    }

    public static long[] DecodeDelta(ReadOnlySpan<byte> data)
    {
        ReadCommonHeader(data, out byte flags, out int bitWidth, out int count);
        if ((flags & FlagDelta) == 0 || (flags & FlagBlockwise) != 0)
        {
            throw new InvalidDataException("Buffer is not encoded as delta Frame-of-Reference.");
        }

        if (data.Length < DeltaFrameHeaderSize)
        {
            throw new InvalidDataException($"Truncated delta FOR header: {data.Length} bytes.");
        }

        if (count == 0)
        {
            return Array.Empty<long>();
        }

        long firstValue = ReadInt64LittleEndian(data.Slice(8, 8));
        long minDelta = ReadInt64LittleEndian(data.Slice(16, 8));
        long[] result = new long[count];
        result[0] = firstValue;
        if (count == 1)
        {
            return result;
        }

        int deltaCount = count - 1;
        int expectedPayload = (int)(((long)deltaCount * bitWidth + 7) / 8);
        if (data.Length != DeltaFrameHeaderSize + expectedPayload)
        {
            throw new InvalidDataException(
                $"Invalid delta FOR length: expected {DeltaFrameHeaderSize + expectedPayload}, got {data.Length}.");
        }

        ulong[] offsets = new ulong[deltaCount];
        BitPackingIntegerCodec.DecodeRaw(data.Slice(DeltaFrameHeaderSize, expectedPayload), bitWidth, offsets);

        long current = firstValue;
        for (int i = 0; i < deltaCount; i++)
        {
            long delta = unchecked((long)((ulong)minDelta + offsets[i]));
            current = unchecked(current + delta);
            result[i + 1] = current;
        }

        return result;
    }

    public static byte[] EncodeBlockwise(ReadOnlySpan<long> values, int blockSize = 64)
    {
        if (blockSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(blockSize), "Block size must be positive.");
        }

        List<byte[]> blocks = new List<byte[]>();
        int totalBlockBytes = 0;
        for (int offset = 0; offset < values.Length; offset += blockSize)
        {
            int len = Math.Min(blockSize, values.Length - offset);
            byte[] block = Encode(values.Slice(offset, len));
            blocks.Add(block);
            totalBlockBytes += block.Length;
        }

        byte[] result = new byte[BlockwiseHeaderSize + totalBlockBytes];
        WriteCommonHeader(result, flags: FlagBlockwise, bitWidth: 0, count: values.Length);
        WriteInt32LittleEndian(result.AsSpan(8, 4), blockSize);

        int cursor = BlockwiseHeaderSize;
        for (int i = 0; i < blocks.Count; i++)
        {
            blocks[i].CopyTo(result.AsSpan(cursor));
            cursor += blocks[i].Length;
        }

        return result;
    }

    public static long[] DecodeBlockwise(ReadOnlySpan<byte> data)
    {
        ReadCommonHeader(data, out byte flags, out _, out int count);
        if ((flags & FlagBlockwise) == 0)
        {
            throw new InvalidDataException("Buffer is not encoded as blockwise Frame-of-Reference.");
        }

        if (data.Length < BlockwiseHeaderSize)
        {
            throw new InvalidDataException($"Truncated blockwise FOR header: {data.Length} bytes.");
        }

        int blockSize = ReadInt32LittleEndian(data.Slice(8, 4));
        if (blockSize <= 0)
        {
            throw new InvalidDataException($"Invalid block size in header: {blockSize}.");
        }

        long[] result = new long[count];
        int cursor = BlockwiseHeaderSize;
        int outIndex = 0;
        while (outIndex < count)
        {
            if (cursor + SingleFrameHeaderSize > data.Length)
            {
                throw new InvalidDataException("Truncated block header inside blockwise FOR buffer.");
            }

            ReadCommonHeader(data.Slice(cursor), out byte blockFlags, out int blockBitWidth, out int blockCount);
            if (blockFlags != 0 || blockCount <= 0 || blockCount > blockSize)
            {
                throw new InvalidDataException("Corrupt inner block metadata inside blockwise FOR buffer.");
            }

            int payloadBytes = (int)(((long)blockCount * blockBitWidth + 7) / 8);
            int totalBlockBytes = SingleFrameHeaderSize + payloadBytes;
            if (cursor + totalBlockBytes > data.Length)
            {
                throw new InvalidDataException("Truncated block payload inside blockwise FOR buffer.");
            }

            long[] decodedBlock = Decode(data.Slice(cursor, totalBlockBytes));
            decodedBlock.CopyTo(result.AsSpan(outIndex));
            outIndex += decodedBlock.Length;
            cursor += totalBlockBytes;
        }

        if (cursor != data.Length)
        {
            throw new InvalidDataException("Trailing bytes detected in blockwise FOR buffer.");
        }

        return result;
    }

    public static long[] ReadRange(ReadOnlySpan<byte> data, int startIndex, int length)
    {
        ReadCommonHeader(data, out byte flags, out int bitWidth, out int count);
        if (flags != 0)
        {
            throw new NotSupportedException("Random-access ReadRange supports only single-frame FOR buffers.");
        }

        if (startIndex < 0 || length < 0 || startIndex > count - length)
        {
            throw new ArgumentOutOfRangeException(
                nameof(startIndex),
                $"Range [{startIndex}, {startIndex + length}) is outside buffer count {count}.");
        }

        if (length == 0)
        {
            return Array.Empty<long>();
        }

        long minValue = ReadInt64LittleEndian(data.Slice(8, 8));
        ReadOnlySpan<byte> payload = data.Slice(SingleFrameHeaderSize);
        long[] result = new long[length];

        if (bitWidth == 0)
        {
            Array.Fill(result, minValue);
            return result;
        }

        for (int i = 0; i < length; i++)
        {
            ulong offset = ReadBitsAt(payload, (long)(startIndex + i) * bitWidth, bitWidth);
            result[i] = unchecked((long)((ulong)minValue + offset));
        }

        return result;
    }

    public static bool TryGetStatistics(
        ReadOnlySpan<byte> data,
        out long minOrBaseValue,
        out int count,
        out int bitWidth,
        out bool isDelta)
    {
        minOrBaseValue = 0;
        count = 0;
        bitWidth = 0;
        isDelta = false;

        if (data.Length < SingleFrameHeaderSize || data[0] != MagicByte || data[1] != FormatVersion)
        {
            return false;
        }

        byte flags = data[2];
        bitWidth = data[3];
        count = ReadInt32LittleEndian(data.Slice(4, 4));
        if (bitWidth > 64 || count < 0 || (flags & FlagBlockwise) != 0)
        {
            return false;
        }

        isDelta = (flags & FlagDelta) != 0;
        minOrBaseValue = ReadInt64LittleEndian(data.Slice(8, 8));
        return true;
    }

    private static ulong ReadBitsAt(ReadOnlySpan<byte> payload, long bitOffset, int bitWidth)
    {
        ulong value = 0;
        int valueShift = 0;
        int remaining = bitWidth;
        long cursor = bitOffset;
        while (remaining > 0)
        {
            int byteIndex = (int)(cursor >> 3);
            int bitInByte = (int)(cursor & 7);
            int readable = Math.Min(remaining, 8 - bitInByte);
            int mask = (1 << readable) - 1;
            ulong chunk = (ulong)((payload[byteIndex] >> bitInByte) & mask);
            value |= chunk << valueShift;

            valueShift += readable;
            remaining -= readable;
            cursor += readable;
        }

        return value;
    }

    private static void WriteCommonHeader(Span<byte> dest, byte flags, int bitWidth, int count)
    {
        dest[0] = MagicByte;
        dest[1] = FormatVersion;
        dest[2] = flags;
        dest[3] = (byte)bitWidth;
        WriteInt32LittleEndian(dest.Slice(4, 4), count);
    }

    private static void ReadCommonHeader(
        ReadOnlySpan<byte> data,
        out byte flags,
        out int bitWidth,
        out int count)
    {
        if (data.Length < 8)
        {
            throw new InvalidDataException($"FOR header too short: {data.Length} bytes.");
        }

        if (data[0] != MagicByte)
        {
            throw new InvalidDataException($"Invalid FOR magic byte: 0x{data[0]:X2}.");
        }

        if (data[1] != FormatVersion)
        {
            throw new InvalidDataException($"Unsupported FOR version: {data[1]}.");
        }

        flags = data[2];
        bitWidth = data[3];
        if (bitWidth > 64)
        {
            throw new InvalidDataException($"Invalid FOR bit width: {bitWidth}.");
        }

        count = ReadInt32LittleEndian(data.Slice(4, 4));
        if (count < 0)
        {
            throw new InvalidDataException($"Negative FOR count: {count}.");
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

    private static void WriteInt64LittleEndian(Span<byte> destination, long value)
    {
        ulong u = (ulong)value;
        for (int i = 0; i < 8; i++)
        {
            destination[i] = (byte)(u >> (i * 8));
        }
    }

    private static long ReadInt64LittleEndian(ReadOnlySpan<byte> source)
    {
        ulong u = 0;
        for (int i = 0; i < 8; i++)
        {
            u |= (ulong)source[i] << (i * 8);
        }

        return unchecked((long)u);
    }
}
