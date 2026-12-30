using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;

namespace Strata.Core.Columnar.Encodings;

public static class FloatXorGorillaCodec
{
    public const byte MagicByte = 0x60;
    public const byte FormatVersion = 0x01;
    public const int HeaderSize = 6;

    public static byte[] Encode(ReadOnlySpan<double> values)
    {
        if (values.Length == 0)
        {
            byte[] empty = new byte[HeaderSize];
            WriteHeader(empty, 0);
            return empty;
        }

        BitWriter writer = new BitWriter(HeaderSize + values.Length * 4);
        ulong prevBits = BitConverter.DoubleToUInt64Bits(values[0]);
        writer.WriteBits(prevBits, 64);

        int prevLeading = int.MaxValue;
        int prevTrailing = 0;

        for (int i = 1; i < values.Length; i++)
        {
            ulong currentBits = BitConverter.DoubleToUInt64Bits(values[i]);
            ulong xor = currentBits ^ prevBits;
            if (xor == 0)
            {
                writer.WriteBit(0);
                continue;
            }

            writer.WriteBit(1);
            int leading = Math.Min(BitOperations.LeadingZeroCount(xor), 31);
            int trailing = BitOperations.TrailingZeroCount(xor);

            if (prevLeading != int.MaxValue && leading >= prevLeading && trailing >= prevTrailing)
            {
                writer.WriteBit(0);
                int meaningfulLength = 64 - prevLeading - prevTrailing;
                writer.WriteBits(xor >> prevTrailing, meaningfulLength);
            }
            else
            {
                writer.WriteBit(1);
                int meaningfulLength = 64 - leading - trailing;
                writer.WriteBits((ulong)leading, 5);
                writer.WriteBits((ulong)(meaningfulLength - 1), 6);
                writer.WriteBits(xor >> trailing, meaningfulLength);
                prevLeading = leading;
                prevTrailing = trailing;
            }

            prevBits = currentBits;
        }

        byte[] payload = writer.ToArray();
        byte[] result = new byte[HeaderSize + payload.Length];
        WriteHeader(result, values.Length);
        payload.CopyTo(result.AsSpan(HeaderSize));
        return result;
    }

    public static double[] Decode(ReadOnlySpan<byte> data)
    {
        int count = ReadHeader(data);
        if (count == 0)
        {
            return Array.Empty<double>();
        }

        BitReader reader = new BitReader(data.Slice(HeaderSize));
        double[] result = new double[count];

        ulong prevBits = reader.ReadBits(64);
        result[0] = BitConverter.UInt64BitsToDouble(prevBits);

        int prevLeading = 0;
        int prevTrailing = 0;
        bool hasWindow = false;

        for (int i = 1; i < count; i++)
        {
            if (reader.ReadBit() == 0)
            {
                result[i] = BitConverter.UInt64BitsToDouble(prevBits);
                continue;
            }

            if (reader.ReadBit() == 0)
            {
                if (!hasWindow)
                {
                    throw new InvalidDataException("Gorilla stream requested window reuse before defining one.");
                }

                int meaningfulLength = 64 - prevLeading - prevTrailing;
                ulong meaningful = reader.ReadBits(meaningfulLength);
                prevBits ^= meaningful << prevTrailing;
            }
            else
            {
                int leading = (int)reader.ReadBits(5);
                int meaningfulLength = (int)reader.ReadBits(6) + 1;
                if (leading + meaningfulLength > 64)
                {
                    throw new InvalidDataException(
                        $"Invalid Gorilla XOR window: leading={leading}, length={meaningfulLength}.");
                }

                int trailing = 64 - leading - meaningfulLength;
                ulong meaningful = reader.ReadBits(meaningfulLength);
                prevBits ^= meaningful << trailing;
                prevLeading = leading;
                prevTrailing = trailing;
                hasWindow = true;
            }

            result[i] = BitConverter.UInt64BitsToDouble(prevBits);
        }

        return result;
    }

    public static byte[] EncodeSingles(ReadOnlySpan<float> values)
    {
        double[] widened = new double[values.Length];
        for (int i = 0; i < values.Length; i++)
        {
            widened[i] = values[i];
        }

        return Encode(widened);
    }

    public static float[] DecodeSingles(ReadOnlySpan<byte> data)
    {
        double[] decoded = Decode(data);
        float[] result = new float[decoded.Length];
        for (int i = 0; i < decoded.Length; i++)
        {
            result[i] = (float)decoded[i];
        }

        return result;
    }

    public static int PeekCount(ReadOnlySpan<byte> data)
    {
        return ReadHeader(data);
    }

    public static double ComputeCompressionRatio(int sampleCount, int encodedByteLength)
    {
        if (sampleCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleCount), "Sample count must be non-negative.");
        }

        if (encodedByteLength <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(encodedByteLength), "Encoded length must be positive.");
        }

        if (sampleCount == 0)
        {
            return 0.0;
        }

        return (sampleCount * 8.0) / encodedByteLength;
    }

    private static void WriteHeader(Span<byte> dest, int count)
    {
        dest[0] = MagicByte;
        dest[1] = FormatVersion;
        uint u = (uint)count;
        dest[2] = (byte)u;
        dest[3] = (byte)(u >> 8);
        dest[4] = (byte)(u >> 16);
        dest[5] = (byte)(u >> 24);
    }

    private static int ReadHeader(ReadOnlySpan<byte> data)
    {
        if (data.Length < HeaderSize)
        {
            throw new InvalidDataException($"Gorilla header too short: expected {HeaderSize}, got {data.Length}.");
        }

        if (data[0] != MagicByte)
        {
            throw new InvalidDataException($"Invalid Gorilla magic byte: 0x{data[0]:X2}.");
        }

        if (data[1] != FormatVersion)
        {
            throw new InvalidDataException($"Unsupported Gorilla format version: {data[1]}.");
        }

        uint u = (uint)data[2]
            | ((uint)data[3] << 8)
            | ((uint)data[4] << 16)
            | ((uint)data[5] << 24);
        int count = (int)u;
        if (count < 0)
        {
            throw new InvalidDataException($"Negative sample count in Gorilla header: {count}.");
        }

        return count;
    }

    private sealed class BitWriter
    {
        private readonly List<byte> _bytes;
        private int _bitPosition;

        public BitWriter(int initialCapacity)
        {
            _bytes = new List<byte>(Math.Max(16, initialCapacity));
        }

        public void WriteBit(int bit)
        {
            int byteIndex = _bitPosition >> 3;
            int bitInByte = _bitPosition & 7;
            if (byteIndex >= _bytes.Count)
            {
                _bytes.Add(0);
            }

            if ((bit & 1) != 0)
            {
                _bytes[byteIndex] |= (byte)(1 << (7 - bitInByte));
            }

            _bitPosition++;
        }

        public void WriteBits(ulong value, int bitCount)
        {
            for (int i = bitCount - 1; i >= 0; i--)
            {
                WriteBit((int)((value >> i) & 1UL));
            }
        }

        public byte[] ToArray()
        {
            return _bytes.ToArray();
        }
    }

    private ref struct BitReader
    {
        private readonly ReadOnlySpan<byte> _buffer;
        private int _bitPosition;

        public BitReader(ReadOnlySpan<byte> buffer)
        {
            _buffer = buffer;
            _bitPosition = 0;
        }

        public int ReadBit()
        {
            int byteIndex = _bitPosition >> 3;
            if (byteIndex >= _buffer.Length)
            {
                throw new InvalidDataException("Unexpected end of Gorilla bit stream.");
            }

            int bitInByte = _bitPosition & 7;
            _bitPosition++;
            return (_buffer[byteIndex] >> (7 - bitInByte)) & 1;
        }

        public ulong ReadBits(int bitCount)
        {
            ulong result = 0;
            for (int i = 0; i < bitCount; i++)
            {
                result = (result << 1) | (uint)ReadBit();
            }

            return result;
        }
    }
}
