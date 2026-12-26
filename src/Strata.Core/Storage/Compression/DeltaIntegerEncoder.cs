using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Numerics;
using Strata.Core.Storage;

namespace Strata.Core.Storage.Compression;

public enum DeltaEncodingMode : byte
{
    Auto = 0,
    DeltaZigZag = 1,
    DeltaOfDelta = 2,
    FrameOfReferenceBitPacked = 3
}

public sealed record DeltaEncodedStats(
    DeltaEncodingMode Mode,
    int ElementCount,
    int EncodedBytes,
    int RawBytes,
    int BitWidth,
    double CompressionRatio,
    bool IsChecksumValid);

/// <summary>
/// Codificador para sequências de inteiros de 64 bits suportando Delta+ZigZag,
/// Delta-of-Delta (ideal para timestamps/LSNs) e Frame-of-Reference bit-packed com acesso O(1).
/// </summary>
public sealed class DeltaIntegerEncoder
{
    private const int HeaderSize = 10;
    private const int TrailerSize = 4;
    private const byte FormatVersion = 0x01;
    private static readonly byte[] Magic = [0x53, 0x44, 0x4C, 0x54];

    public byte[] EncodeList(IReadOnlyList<long> values, DeltaEncodingMode mode = DeltaEncodingMode.Auto)
    {
        ArgumentNullException.ThrowIfNull(values);

        if (values is long[] array)
        {
            return Encode(array.AsSpan(), mode);
        }

        long[] buffer = new long[values.Count];
        for (int i = 0; i < values.Count; i++)
        {
            buffer[i] = values[i];
        }
        return Encode(buffer.AsSpan(), mode);
    }

    public byte[] Encode(ReadOnlySpan<long> values, DeltaEncodingMode mode = DeltaEncodingMode.Auto)
    {
        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), $"Unknown delta encoding mode: {mode}.");
        }

        if (values.Length == 0)
        {
            DeltaEncodingMode resolvedEmpty = mode == DeltaEncodingMode.Auto ? DeltaEncodingMode.DeltaZigZag : mode;
            return BuildFrame(resolvedEmpty, 0, Array.Empty<byte>());
        }

        if (mode == DeltaEncodingMode.DeltaZigZag)
        {
            return BuildFrame(DeltaEncodingMode.DeltaZigZag, values.Length, EncodeDeltaZigZag(values));
        }

        if (mode == DeltaEncodingMode.DeltaOfDelta)
        {
            return BuildFrame(DeltaEncodingMode.DeltaOfDelta, values.Length, EncodeDeltaOfDelta(values));
        }

        if (mode == DeltaEncodingMode.FrameOfReferenceBitPacked)
        {
            return BuildFrame(
                DeltaEncodingMode.FrameOfReferenceBitPacked,
                values.Length,
                EncodeFrameOfReference(values));
        }

        byte[] forPayload = EncodeFrameOfReference(values);
        byte[] dzPayload = EncodeDeltaZigZag(values);
        byte[] dodPayload = EncodeDeltaOfDelta(values);

        DeltaEncodingMode bestMode = DeltaEncodingMode.FrameOfReferenceBitPacked;
        byte[] bestPayload = forPayload;

        if (dzPayload.Length < bestPayload.Length)
        {
            bestMode = DeltaEncodingMode.DeltaZigZag;
            bestPayload = dzPayload;
        }
        if (dodPayload.Length < bestPayload.Length)
        {
            bestMode = DeltaEncodingMode.DeltaOfDelta;
            bestPayload = dodPayload;
        }

        return BuildFrame(bestMode, values.Length, bestPayload);
    }

    public long[] Decode(ReadOnlySpan<byte> encoded)
    {
        ParseAndValidate(
            encoded,
            verifyChecksum: true,
            out DeltaEncodingMode mode,
            out int count,
            out ReadOnlySpan<byte> payload,
            out _);

        if (count == 0)
        {
            return Array.Empty<long>();
        }

        return mode switch
        {
            DeltaEncodingMode.DeltaZigZag => DecodeDeltaZigZag(payload, count),
            DeltaEncodingMode.DeltaOfDelta => DecodeDeltaOfDelta(payload, count),
            DeltaEncodingMode.FrameOfReferenceBitPacked => DecodeFrameOfReference(payload, count),
            _ => throw new StrataStorageException("ST6641", $"Unsupported delta mode {mode}.")
        };
    }

    public long GetAt(ReadOnlySpan<byte> encoded, int index)
    {
        ParseAndValidate(
            encoded,
            verifyChecksum: true,
            out DeltaEncodingMode mode,
            out int count,
            out ReadOnlySpan<byte> payload,
            out _);

        if (index < 0 || index >= count)
        {
            throw new ArgumentOutOfRangeException(
                nameof(index),
                $"Index {index} is out of bounds for element count {count}.");
        }

        return mode switch
        {
            DeltaEncodingMode.FrameOfReferenceBitPacked => GetFrameOfReferenceAt(payload, count, index),
            DeltaEncodingMode.DeltaZigZag => GetDeltaZigZagAt(payload, index),
            DeltaEncodingMode.DeltaOfDelta => GetDeltaOfDeltaAt(payload, index),
            _ => throw new StrataStorageException("ST6641", $"Unsupported delta mode {mode}.")
        };
    }

    public int BinarySearch(ReadOnlySpan<byte> encoded, long target)
    {
        ParseAndValidate(
            encoded,
            verifyChecksum: true,
            out DeltaEncodingMode mode,
            out int count,
            out ReadOnlySpan<byte> payload,
            out _);

        if (count == 0)
        {
            return ~0;
        }

        if (mode == DeltaEncodingMode.FrameOfReferenceBitPacked)
        {
            ValidateFrameOfReferencePayload(payload, count, out long minVal, out byte bitWidth, out ReadOnlySpan<byte> packed);
            int lo = 0;
            int hi = count - 1;
            while (lo <= hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                long val = ReadForPackedElement(packed, minVal, bitWidth, mid);
                if (val == target)
                {
                    return mid;
                }
                if (val < target)
                {
                    lo = mid + 1;
                }
                else
                {
                    hi = mid - 1;
                }
            }
            return ~lo;
        }

        if (mode == DeltaEncodingMode.DeltaZigZag)
        {
            int pos = 0;
            long prev = DecodeZigZag64(ReadVarUInt64(payload, ref pos));
            if (prev == target)
            {
                return 0;
            }
            if (prev > target)
            {
                return ~0;
            }

            for (int i = 1; i < count; i++)
            {
                long delta = DecodeZigZag64(ReadVarUInt64(payload, ref pos));
                long curr = unchecked(prev + delta);
                if (curr < prev)
                {
                    throw new StrataStorageException(
                        "ST6646",
                        $"Delta-encoded sequence is not monotonically non-decreasing at index {i}.");
                }
                if (curr == target)
                {
                    return i;
                }
                if (curr > target)
                {
                    return ~i;
                }
                prev = curr;
            }
            return ~count;
        }

        int dPos = 0;
        long v0 = DecodeZigZag64(ReadVarUInt64(payload, ref dPos));
        if (v0 == target)
        {
            return 0;
        }
        if (v0 > target)
        {
            return ~0;
        }
        if (count == 1)
        {
            return ~1;
        }

        long delta1 = DecodeZigZag64(ReadVarUInt64(payload, ref dPos));
        long v1 = unchecked(v0 + delta1);
        if (v1 < v0)
        {
            throw new StrataStorageException("ST6646", "Delta-of-Delta sequence is not non-decreasing at index 1.");
        }
        if (v1 == target)
        {
            return 1;
        }
        if (v1 > target)
        {
            return ~1;
        }

        long prevValue = v1;
        long prevDelta = delta1;
        for (int i = 2; i < count; i++)
        {
            long dod = DecodeZigZag64(ReadVarUInt64(payload, ref dPos));
            long curDelta = unchecked(prevDelta + dod);
            long curr = unchecked(prevValue + curDelta);
            if (curr < prevValue)
            {
                throw new StrataStorageException(
                    "ST6646",
                    $"Delta-of-Delta sequence is not non-decreasing at index {i}.");
            }
            if (curr == target)
            {
                return i;
            }
            if (curr > target)
            {
                return ~i;
            }
            prevDelta = curDelta;
            prevValue = curr;
        }

        return ~count;
    }

    public DeltaEncodedStats Inspect(ReadOnlySpan<byte> encoded)
    {
        ParseAndValidate(
            encoded,
            verifyChecksum: false,
            out DeltaEncodingMode mode,
            out int count,
            out ReadOnlySpan<byte> payload,
            out bool checksumValid);

        int bitWidth = 64;
        if (mode == DeltaEncodingMode.FrameOfReferenceBitPacked && count > 0 && payload.Length >= 9)
        {
            bitWidth = payload[8];
        }

        int rawBytes = count * sizeof(long);
        double ratio = encoded.Length > 0 ? (double)Math.Max(1, rawBytes) / encoded.Length : 1.0;
        return new DeltaEncodedStats(mode, count, encoded.Length, rawBytes, bitWidth, ratio, checksumValid);
    }

    public static bool IsMonotonicNonDecreasing(ReadOnlySpan<long> values)
    {
        for (int i = 1; i < values.Length; i++)
        {
            if (values[i] < values[i - 1])
            {
                return false;
            }
        }
        return true;
    }

    public static ulong EncodeZigZag64(long value)
    {
        return unchecked((ulong)((value << 1) ^ (value >> 63)));
    }

    public static long DecodeZigZag64(ulong encoded)
    {
        return (long)(encoded >> 1) ^ -(long)(encoded & 1UL);
    }

    private static byte[] EncodeDeltaZigZag(ReadOnlySpan<long> values)
    {
        List<byte> output = new(values.Length * 2);
        WriteVarUInt64(output, EncodeZigZag64(values[0]));
        for (int i = 1; i < values.Length; i++)
        {
            long delta = unchecked(values[i] - values[i - 1]);
            WriteVarUInt64(output, EncodeZigZag64(delta));
        }
        return output.ToArray();
    }

    private static byte[] EncodeDeltaOfDelta(ReadOnlySpan<long> values)
    {
        List<byte> output = new(values.Length * 2);
        WriteVarUInt64(output, EncodeZigZag64(values[0]));
        if (values.Length == 1)
        {
            return output.ToArray();
        }

        long prevDelta = unchecked(values[1] - values[0]);
        WriteVarUInt64(output, EncodeZigZag64(prevDelta));
        for (int i = 2; i < values.Length; i++)
        {
            long curDelta = unchecked(values[i] - values[i - 1]);
            long dod = unchecked(curDelta - prevDelta);
            WriteVarUInt64(output, EncodeZigZag64(dod));
            prevDelta = curDelta;
        }
        return output.ToArray();
    }

    private static byte[] EncodeFrameOfReference(ReadOnlySpan<long> values)
    {
        long minVal = values[0];
        for (int i = 1; i < values.Length; i++)
        {
            if (values[i] < minVal)
            {
                minVal = values[i];
            }
        }

        ulong maxOffset = 0;
        for (int i = 0; i < values.Length; i++)
        {
            ulong offset = unchecked((ulong)values[i] - (ulong)minVal);
            if (offset > maxOffset)
            {
                maxOffset = offset;
            }
        }

        byte bitWidth = maxOffset == 0 ? (byte)0 : (byte)(64 - BitOperations.LeadingZeroCount(maxOffset));
        long totalBits = (long)values.Length * bitWidth;
        long packedBytesLong = (totalBits + 7) / 8;
        if (packedBytesLong > int.MaxValue - 16)
        {
            throw new StrataStorageException("ST6644", "Frame-of-Reference payload exceeds buffer capacity.");
        }

        int packedBytes = (int)packedBytesLong;
        byte[] payload = new byte[9 + packedBytes];
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(0, 8), minVal);
        payload[8] = bitWidth;

        if (bitWidth > 0)
        {
            Span<byte> packed = payload.AsSpan(9, packedBytes);
            long bitOffset = 0;
            for (int i = 0; i < values.Length; i++)
            {
                ulong val = unchecked((ulong)values[i] - (ulong)minVal);
                int rem = bitWidth;
                while (rem > 0)
                {
                    int byteIdx = (int)(bitOffset >> 3);
                    int bitInByte = (int)(bitOffset & 7);
                    int take = Math.Min(rem, 8 - bitInByte);
                    ulong mask = (1UL << take) - 1UL;
                    packed[byteIdx] |= (byte)((val & mask) << bitInByte);
                    val >>= take;
                    bitOffset += take;
                    rem -= take;
                }
            }
        }

        return payload;
    }

    private static long[] DecodeDeltaZigZag(ReadOnlySpan<byte> payload, int count)
    {
        long[] result = new long[count];
        int pos = 0;
        long prev = DecodeZigZag64(ReadVarUInt64(payload, ref pos));
        result[0] = prev;

        for (int i = 1; i < count; i++)
        {
            long delta = DecodeZigZag64(ReadVarUInt64(payload, ref pos));
            prev = unchecked(prev + delta);
            result[i] = prev;
        }

        if (pos != payload.Length)
        {
            throw new StrataStorageException("ST6642", "DeltaZigZag payload has trailing unconsumed bytes.");
        }
        return result;
    }

    private static long[] DecodeDeltaOfDelta(ReadOnlySpan<byte> payload, int count)
    {
        long[] result = new long[count];
        int pos = 0;
        long v0 = DecodeZigZag64(ReadVarUInt64(payload, ref pos));
        result[0] = v0;

        if (count > 1)
        {
            long prevDelta = DecodeZigZag64(ReadVarUInt64(payload, ref pos));
            long prevVal = unchecked(v0 + prevDelta);
            result[1] = prevVal;

            for (int i = 2; i < count; i++)
            {
                long dod = DecodeZigZag64(ReadVarUInt64(payload, ref pos));
                long curDelta = unchecked(prevDelta + dod);
                long curr = unchecked(prevVal + curDelta);
                result[i] = curr;
                prevDelta = curDelta;
                prevVal = curr;
            }
        }

        if (pos != payload.Length)
        {
            throw new StrataStorageException("ST6642", "DeltaOfDelta payload has trailing unconsumed bytes.");
        }
        return result;
    }

    private static long[] DecodeFrameOfReference(ReadOnlySpan<byte> payload, int count)
    {
        ValidateFrameOfReferencePayload(payload, count, out long minVal, out byte bitWidth, out ReadOnlySpan<byte> packed);
        long[] result = new long[count];

        if (bitWidth == 0)
        {
            Array.Fill(result, minVal);
            return result;
        }

        long bitOffset = 0;
        for (int i = 0; i < count; i++)
        {
            ulong val = 0;
            int shift = 0;
            int rem = bitWidth;
            while (rem > 0)
            {
                int byteIdx = (int)(bitOffset >> 3);
                int bitInByte = (int)(bitOffset & 7);
                int take = Math.Min(rem, 8 - bitInByte);
                ulong mask = (1UL << take) - 1UL;
                ulong chunk = ((ulong)packed[byteIdx] >> bitInByte) & mask;
                val |= chunk << shift;
                bitOffset += take;
                shift += take;
                rem -= take;
            }
            result[i] = unchecked((long)((ulong)minVal + val));
        }

        return result;
    }

    private static long GetFrameOfReferenceAt(ReadOnlySpan<byte> payload, int count, int index)
    {
        ValidateFrameOfReferencePayload(payload, count, out long minVal, out byte bitWidth, out ReadOnlySpan<byte> packed);
        return ReadForPackedElement(packed, minVal, bitWidth, index);
    }

    private static long GetDeltaZigZagAt(ReadOnlySpan<byte> payload, int index)
    {
        int pos = 0;
        long current = DecodeZigZag64(ReadVarUInt64(payload, ref pos));
        for (int i = 1; i <= index; i++)
        {
            long delta = DecodeZigZag64(ReadVarUInt64(payload, ref pos));
            current = unchecked(current + delta);
        }
        return current;
    }

    private static long GetDeltaOfDeltaAt(ReadOnlySpan<byte> payload, int index)
    {
        int pos = 0;
        long current = DecodeZigZag64(ReadVarUInt64(payload, ref pos));
        if (index == 0)
        {
            return current;
        }

        long prevDelta = DecodeZigZag64(ReadVarUInt64(payload, ref pos));
        current = unchecked(current + prevDelta);
        for (int i = 2; i <= index; i++)
        {
            long dod = DecodeZigZag64(ReadVarUInt64(payload, ref pos));
            prevDelta = unchecked(prevDelta + dod);
            current = unchecked(current + prevDelta);
        }
        return current;
    }

    private static void ValidateFrameOfReferencePayload(
        ReadOnlySpan<byte> payload,
        int count,
        out long minVal,
        out byte bitWidth,
        out ReadOnlySpan<byte> packed)
    {
        if (payload.Length < 9)
        {
            throw new StrataStorageException("ST6643", "Frame-of-Reference payload is truncated.");
        }

        minVal = BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(0, 8));
        bitWidth = payload[8];
        if (bitWidth > 64)
        {
            throw new StrataStorageException("ST6643", $"Invalid Frame-of-Reference bit width {bitWidth}.");
        }

        long totalBits = (long)count * bitWidth;
        long expectedPacked = (totalBits + 7) / 8;
        if (payload.Length != 9 + expectedPacked)
        {
            throw new StrataStorageException(
                "ST6643",
                $"Frame-of-Reference payload size ({payload.Length}) mismatches expected ({9 + expectedPacked}).");
        }

        packed = payload.Slice(9, (int)expectedPacked);
    }

    private static long ReadForPackedElement(ReadOnlySpan<byte> packed, long minVal, byte bitWidth, int index)
    {
        if (bitWidth == 0)
        {
            return minVal;
        }

        long bitOffset = (long)index * bitWidth;
        ulong val = 0;
        int shift = 0;
        int rem = bitWidth;
        while (rem > 0)
        {
            int byteIdx = (int)(bitOffset >> 3);
            int bitInByte = (int)(bitOffset & 7);
            int take = Math.Min(rem, 8 - bitInByte);
            ulong mask = (1UL << take) - 1UL;
            ulong chunk = ((ulong)packed[byteIdx] >> bitInByte) & mask;
            val |= chunk << shift;
            bitOffset += take;
            shift += take;
            rem -= take;
        }

        return unchecked((long)((ulong)minVal + val));
    }

    private static byte[] BuildFrame(DeltaEncodingMode mode, int count, byte[] payload)
    {
        byte[] frame = new byte[HeaderSize + payload.Length + TrailerSize];
        Magic.AsSpan().CopyTo(frame.AsSpan(0, 4));
        frame[4] = FormatVersion;
        frame[5] = (byte)mode;
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(6, 4), count);
        payload.CopyTo(frame, HeaderSize);

        int trailerOffset = HeaderSize + payload.Length;
        uint crc = ComputeFnv1a32(frame.AsSpan(0, trailerOffset));
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(trailerOffset, 4), crc);
        return frame;
    }

    private static void ParseAndValidate(
        ReadOnlySpan<byte> encoded,
        bool verifyChecksum,
        out DeltaEncodingMode mode,
        out int count,
        out ReadOnlySpan<byte> payload,
        out bool checksumValid)
    {
        if (encoded.Length < HeaderSize + TrailerSize)
        {
            throw new StrataStorageException("ST6640", "Delta-encoded buffer is truncated.");
        }

        if (!encoded[..4].SequenceEqual(Magic))
        {
            throw new StrataStorageException("ST6640", "Invalid delta-encoded magic header.");
        }

        if (encoded[4] != FormatVersion)
        {
            throw new StrataStorageException("ST6640", $"Unsupported delta format version {encoded[4]}.");
        }

        byte rawMode = encoded[5];
        if (rawMode < (byte)DeltaEncodingMode.DeltaZigZag ||
            rawMode > (byte)DeltaEncodingMode.FrameOfReferenceBitPacked)
        {
            throw new StrataStorageException("ST6641", $"Invalid delta encoding mode byte {rawMode}.");
        }
        mode = (DeltaEncodingMode)rawMode;

        count = BinaryPrimitives.ReadInt32LittleEndian(encoded.Slice(6, 4));
        if (count < 0)
        {
            throw new StrataStorageException("ST6640", $"Negative element count {count} in delta header.");
        }

        int trailerOffset = encoded.Length - TrailerSize;
        uint storedCrc = BinaryPrimitives.ReadUInt32LittleEndian(encoded.Slice(trailerOffset, 4));
        uint computedCrc = ComputeFnv1a32(encoded[..trailerOffset]);
        checksumValid = storedCrc == computedCrc;
        if (verifyChecksum && !checksumValid)
        {
            throw new StrataStorageException(
                "ST6645",
                $"Delta-encoded FNV-1a checksum mismatch (expected 0x{storedCrc:X8}, got 0x{computedCrc:X8}).");
        }

        payload = encoded.Slice(HeaderSize, trailerOffset - HeaderSize);
        if (count == 0 && !payload.IsEmpty)
        {
            throw new StrataStorageException("ST6642", "Empty delta buffer contains unexpected payload bytes.");
        }
    }

    private static void WriteVarUInt64(List<byte> output, ulong value)
    {
        while (value >= 0x80UL)
        {
            output.Add((byte)((value & 0x7FUL) | 0x80UL));
            value >>= 7;
        }
        output.Add((byte)value);
    }

    private static ulong ReadVarUInt64(ReadOnlySpan<byte> data, ref int pos)
    {
        ulong result = 0;
        int shift = 0;
        for (int i = 0; i < 10; i++)
        {
            if (pos >= data.Length)
            {
                throw new StrataStorageException("ST6642", "Truncated 64-bit varint in delta stream.");
            }
            byte b = data[pos++];
            if (i == 9 && (b > 0x01 || (b & 0x80) != 0))
            {
                throw new StrataStorageException("ST6642", "Malformed 64-bit varint in delta stream.");
            }
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return result;
            }
            shift += 7;
        }
        throw new StrataStorageException("ST6642", "Overlong 64-bit varint in delta stream.");
    }

    private static uint ComputeFnv1a32(ReadOnlySpan<byte> data)
    {
        uint hash = 2166136261U;
        for (int i = 0; i < data.Length; i++)
        {
            hash ^= data[i];
            hash *= 16777619U;
        }
        return hash;
    }
}
