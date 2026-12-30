using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Strata.Core.Columnar.Encodings;

public static class StringLengthPrefixPacker
{
    public const byte Magic0 = 0x53;
    public const byte Magic1 = 0x50;
    public const byte FormatVersion = 0x01;
    public const byte FlagOffsetsTable = 0x01;
    public const byte FlagNullBitmap = 0x02;
    public const byte FlagFrontCoded = 0x04;
    public const int HeaderSize = 12;

    public static byte[] Pack(IReadOnlyList<string?> values)
    {
        if (values is null)
        {
            throw new ArgumentNullException(nameof(values));
        }

        int count = values.Count;
        bool hasNulls = ContainsNull(values);
        int bitmapLength = hasNulls ? (count + 7) / 8 : 0;

        List<byte> payload = new List<byte>(count * 8);
        byte[] nullBitmap = hasNulls ? new byte[bitmapLength] : Array.Empty<byte>();
        for (int i = 0; i < count; i++)
        {
            string? item = values[i];
            if (item is null)
            {
                continue;
            }

            if (hasNulls)
            {
                SetValidBit(nullBitmap, i);
            }

            byte[] utf8 = Encoding.UTF8.GetBytes(item);
            WriteVarUInt32((uint)utf8.Length, payload);
            payload.AddRange(utf8);
        }

        byte flags = hasNulls ? FlagNullBitmap : (byte)0;
        byte[] result = new byte[HeaderSize + bitmapLength + payload.Count];
        WriteHeader(result, flags, count, payload.Count);
        if (hasNulls)
        {
            nullBitmap.CopyTo(result.AsSpan(HeaderSize));
        }

        payload.CopyTo(result, HeaderSize + bitmapLength);
        return result;
    }

    public static string?[] Unpack(ReadOnlySpan<byte> data)
    {
        ReadHeader(data, out byte flags, out int count, out int dataByteLength);
        if ((flags & (FlagOffsetsTable | FlagFrontCoded)) != 0)
        {
            throw new InvalidDataException("Buffer is not encoded with standard varint length prefixing.");
        }

        bool hasNulls = (flags & FlagNullBitmap) != 0;
        int bitmapLength = hasNulls ? (count + 7) / 8 : 0;
        if (data.Length != HeaderSize + bitmapLength + dataByteLength)
        {
            throw new InvalidDataException("Length-prefixed string buffer size does not match header.");
        }

        ReadOnlySpan<byte> nullBitmap = data.Slice(HeaderSize, bitmapLength);
        ReadOnlySpan<byte> payload = data.Slice(HeaderSize + bitmapLength, dataByteLength);
        string?[] result = new string?[count];
        int cursor = 0;

        for (int i = 0; i < count; i++)
        {
            if (hasNulls && !IsValidBit(nullBitmap, i))
            {
                result[i] = null;
                continue;
            }

            int byteLen = checked((int)ReadVarUInt32(payload, ref cursor));
            if (cursor + byteLen > payload.Length)
            {
                throw new InvalidDataException("Truncated UTF-8 string bytes in packed buffer.");
            }

            result[i] = Encoding.UTF8.GetString(payload.Slice(cursor, byteLen));
            cursor += byteLen;
        }

        if (cursor != payload.Length)
        {
            throw new InvalidDataException("Unexpected trailing bytes in packed string buffer.");
        }

        return result;
    }

    public static byte[] PackWithOffsets(IReadOnlyList<string?> values)
    {
        if (values is null)
        {
            throw new ArgumentNullException(nameof(values));
        }

        int count = values.Count;
        bool hasNulls = ContainsNull(values);
        int bitmapLength = hasNulls ? (count + 7) / 8 : 0;
        int offsetsLength = (count + 1) * 4;

        byte[] nullBitmap = hasNulls ? new byte[bitmapLength] : Array.Empty<byte>();
        int[] offsets = new int[count + 1];
        List<byte> blob = new List<byte>(count * 8);

        for (int i = 0; i < count; i++)
        {
            offsets[i] = blob.Count;
            string? item = values[i];
            if (item is null)
            {
                continue;
            }

            if (hasNulls)
            {
                SetValidBit(nullBitmap, i);
            }

            blob.AddRange(Encoding.UTF8.GetBytes(item));
        }

        offsets[count] = blob.Count;
        byte flags = (byte)(FlagOffsetsTable | (hasNulls ? FlagNullBitmap : 0));
        byte[] result = new byte[HeaderSize + bitmapLength + offsetsLength + blob.Count];
        WriteHeader(result, flags, count, blob.Count);

        int cursor = HeaderSize;
        if (hasNulls)
        {
            nullBitmap.CopyTo(result.AsSpan(cursor));
            cursor += bitmapLength;
        }

        for (int i = 0; i < offsets.Length; i++)
        {
            WriteInt32LittleEndian(result.AsSpan(cursor, 4), offsets[i]);
            cursor += 4;
        }

        blob.CopyTo(result, cursor);
        return result;
    }

    public static string?[] UnpackWithOffsets(ReadOnlySpan<byte> data)
    {
        ReadHeader(data, out byte flags, out int count, out int dataByteLength);
        if ((flags & FlagOffsetsTable) == 0)
        {
            throw new InvalidDataException("Buffer does not contain an offsets table.");
        }

        bool hasNulls = (flags & FlagNullBitmap) != 0;
        int bitmapLength = hasNulls ? (count + 7) / 8 : 0;
        int offsetsLength = (count + 1) * 4;
        if (data.Length != HeaderSize + bitmapLength + offsetsLength + dataByteLength)
        {
            throw new InvalidDataException("Offset-packed string buffer size does not match header.");
        }

        ReadOnlySpan<byte> nullBitmap = data.Slice(HeaderSize, bitmapLength);
        ReadOnlySpan<byte> offsetsSpan = data.Slice(HeaderSize + bitmapLength, offsetsLength);
        ReadOnlySpan<byte> blob = data.Slice(HeaderSize + bitmapLength + offsetsLength, dataByteLength);

        string?[] result = new string?[count];
        int prevOffset = ReadInt32LittleEndian(offsetsSpan.Slice(0, 4));
        if (prevOffset != 0)
        {
            throw new InvalidDataException("First offset in offset-packed string buffer must be zero.");
        }

        for (int i = 0; i < count; i++)
        {
            int nextOffset = ReadInt32LittleEndian(offsetsSpan.Slice((i + 1) * 4, 4));
            if (nextOffset < prevOffset || nextOffset > blob.Length)
            {
                throw new InvalidDataException("Non-monotonic or out-of-bounds offset in string buffer.");
            }

            result[i] = hasNulls && !IsValidBit(nullBitmap, i)
                ? null
                : Encoding.UTF8.GetString(blob.Slice(prevOffset, nextOffset - prevOffset));
            prevOffset = nextOffset;
        }

        return result;
    }

    public static bool TryGetUtf8Span(
        ReadOnlySpan<byte> data,
        int index,
        out ReadOnlySpan<byte> utf8,
        out bool isNull)
    {
        utf8 = default;
        isNull = false;

        ReadHeader(data, out byte flags, out int count, out int dataByteLength);
        if ((flags & FlagOffsetsTable) == 0)
        {
            throw new InvalidDataException("Random access requires an offset-packed string buffer.");
        }

        if (index < 0 || index >= count)
        {
            return false;
        }

        bool hasNulls = (flags & FlagNullBitmap) != 0;
        int bitmapLength = hasNulls ? (count + 7) / 8 : 0;
        int offsetsLength = (count + 1) * 4;
        if (data.Length != HeaderSize + bitmapLength + offsetsLength + dataByteLength)
        {
            throw new InvalidDataException("Offset-packed string buffer size does not match header.");
        }

        if (hasNulls && !IsValidBit(data.Slice(HeaderSize, bitmapLength), index))
        {
            isNull = true;
            return true;
        }

        ReadOnlySpan<byte> offsetsSpan = data.Slice(HeaderSize + bitmapLength, offsetsLength);
        int start = ReadInt32LittleEndian(offsetsSpan.Slice(index * 4, 4));
        int end = ReadInt32LittleEndian(offsetsSpan.Slice((index + 1) * 4, 4));
        if (start < 0 || end < start || end > dataByteLength)
        {
            throw new InvalidDataException("Corrupt offsets entry in string buffer.");
        }

        utf8 = data.Slice(HeaderSize + bitmapLength + offsetsLength + start, end - start);
        return true;
    }

    public static string? GetStringAt(ReadOnlySpan<byte> data, int index)
    {
        if (!TryGetUtf8Span(data, index, out ReadOnlySpan<byte> utf8, out bool isNull))
        {
            throw new ArgumentOutOfRangeException(nameof(index), $"String index {index} is out of range.");
        }

        return isNull ? null : Encoding.UTF8.GetString(utf8);
    }

    public static byte[] PackFrontCoded(IReadOnlyList<string?> values)
    {
        if (values is null)
        {
            throw new ArgumentNullException(nameof(values));
        }

        int count = values.Count;
        bool hasNulls = ContainsNull(values);
        int bitmapLength = hasNulls ? (count + 7) / 8 : 0;
        byte[] nullBitmap = hasNulls ? new byte[bitmapLength] : Array.Empty<byte>();
        List<byte> payload = new List<byte>(count * 8);
        byte[] previous = Array.Empty<byte>();

        for (int i = 0; i < count; i++)
        {
            string? item = values[i];
            if (item is null)
            {
                continue;
            }

            if (hasNulls)
            {
                SetValidBit(nullBitmap, i);
            }

            byte[] current = Encoding.UTF8.GetBytes(item);
            int shared = ComputeSharedPrefixLength(previous, current);
            WriteVarUInt32((uint)shared, payload);
            WriteVarUInt32((uint)(current.Length - shared), payload);
            for (int b = shared; b < current.Length; b++)
            {
                payload.Add(current[b]);
            }

            previous = current;
        }

        byte flags = (byte)(FlagFrontCoded | (hasNulls ? FlagNullBitmap : 0));
        byte[] result = new byte[HeaderSize + bitmapLength + payload.Count];
        WriteHeader(result, flags, count, payload.Count);
        if (hasNulls)
        {
            nullBitmap.CopyTo(result.AsSpan(HeaderSize));
        }

        payload.CopyTo(result, HeaderSize + bitmapLength);
        return result;
    }

    public static string?[] UnpackFrontCoded(ReadOnlySpan<byte> data)
    {
        ReadHeader(data, out byte flags, out int count, out int dataByteLength);
        if ((flags & FlagFrontCoded) == 0)
        {
            throw new InvalidDataException("Buffer is not front-coded.");
        }

        bool hasNulls = (flags & FlagNullBitmap) != 0;
        int bitmapLength = hasNulls ? (count + 7) / 8 : 0;
        if (data.Length != HeaderSize + bitmapLength + dataByteLength)
        {
            throw new InvalidDataException("Front-coded string buffer size does not match header.");
        }

        ReadOnlySpan<byte> nullBitmap = data.Slice(HeaderSize, bitmapLength);
        ReadOnlySpan<byte> payload = data.Slice(HeaderSize + bitmapLength, dataByteLength);
        string?[] result = new string?[count];
        byte[] previous = Array.Empty<byte>();
        int cursor = 0;

        for (int i = 0; i < count; i++)
        {
            if (hasNulls && !IsValidBit(nullBitmap, i))
            {
                result[i] = null;
                continue;
            }

            int shared = checked((int)ReadVarUInt32(payload, ref cursor));
            int suffixLen = checked((int)ReadVarUInt32(payload, ref cursor));
            if (shared > previous.Length || cursor + suffixLen > payload.Length)
            {
                throw new InvalidDataException("Corrupt front-coded string entry.");
            }

            byte[] reconstructed = new byte[shared + suffixLen];
            previous.AsSpan(0, shared).CopyTo(reconstructed);
            payload.Slice(cursor, suffixLen).CopyTo(reconstructed.AsSpan(shared));
            cursor += suffixLen;

            result[i] = Encoding.UTF8.GetString(reconstructed);
            previous = reconstructed;
        }

        return result;
    }

    private static bool ContainsNull(IReadOnlyList<string?> values)
    {
        for (int i = 0; i < values.Count; i++)
        {
            if (values[i] is null)
            {
                return true;
            }
        }

        return false;
    }

    private static int ComputeSharedPrefixLength(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        int max = Math.Min(a.Length, b.Length);
        int i = 0;
        while (i < max && a[i] == b[i])
        {
            i++;
        }

        return i;
    }

    private static void SetValidBit(byte[] bitmap, int index)
    {
        bitmap[index >> 3] |= (byte)(1 << (index & 7));
    }

    private static bool IsValidBit(ReadOnlySpan<byte> bitmap, int index)
    {
        return (bitmap[index >> 3] & (1 << (index & 7))) != 0;
    }

    private static void WriteVarUInt32(uint value, List<byte> target)
    {
        while (value >= 0x80)
        {
            target.Add((byte)((value & 0x7F) | 0x80));
            value >>= 7;
        }

        target.Add((byte)value);
    }

    private static uint ReadVarUInt32(ReadOnlySpan<byte> source, ref int cursor)
    {
        uint result = 0;
        int shift = 0;
        while (true)
        {
            if (cursor >= source.Length || shift >= 35)
            {
                throw new InvalidDataException("Invalid or truncated varint in packed string buffer.");
            }

            byte b = source[cursor++];
            result |= (uint)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return result;
            }

            shift += 7;
        }
    }

    private static void WriteHeader(Span<byte> dest, byte flags, int count, int dataByteLength)
    {
        dest[0] = Magic0;
        dest[1] = Magic1;
        dest[2] = FormatVersion;
        dest[3] = flags;
        WriteInt32LittleEndian(dest.Slice(4, 4), count);
        WriteInt32LittleEndian(dest.Slice(8, 4), dataByteLength);
    }

    private static void ReadHeader(
        ReadOnlySpan<byte> data,
        out byte flags,
        out int count,
        out int dataByteLength)
    {
        if (data.Length < HeaderSize)
        {
            throw new InvalidDataException($"String packer header too short: {data.Length} bytes.");
        }

        if (data[0] != Magic0 || data[1] != Magic1)
        {
            throw new InvalidDataException("Invalid magic bytes in string packer buffer.");
        }

        if (data[2] != FormatVersion)
        {
            throw new InvalidDataException($"Unsupported string packer version: {data[2]}.");
        }

        flags = data[3];
        count = ReadInt32LittleEndian(data.Slice(4, 4));
        dataByteLength = ReadInt32LittleEndian(data.Slice(8, 4));
        if (count < 0 || dataByteLength < 0)
        {
            throw new InvalidDataException("Negative length in string packer header.");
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
