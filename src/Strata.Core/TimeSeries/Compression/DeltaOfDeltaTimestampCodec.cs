using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace Strata.Core.TimeSeries.Compression;

/// <summary>
/// Gorilla-style delta-of-delta codec for compactly encoding timestamp sequences.
/// </summary>
public sealed class DeltaOfDeltaTimestampCodec
{
    private const int HeaderSingleSize = 8;
    private const int HeaderPairSize = 16;

    /// <summary>
    /// Encodes a sequence of 64-bit timestamps using delta-of-delta variable-bit packing.
    /// </summary>
    public byte[] Encode(IReadOnlyList<long> timestamps)
    {
        ArgumentNullException.ThrowIfNull(timestamps);

        int count = timestamps.Count;
        if (count == 0)
        {
            return Array.Empty<byte>();
        }

        if (count == 1)
        {
            byte[] single = new byte[HeaderSingleSize];
            BinaryPrimitives.WriteInt64LittleEndian(single, timestamps[0]);
            return single;
        }

        var writer = new BitWriter(Math.Max(HeaderPairSize + count, 32));
        long previousTimestamp = timestamps[0];
        long secondTimestamp = timestamps[1];
        long previousDelta = unchecked(secondTimestamp - previousTimestamp);

        writer.WriteRawInt64(previousTimestamp);
        writer.WriteRawInt64(previousDelta);

        previousTimestamp = secondTimestamp;

        for (int i = 2; i < count; i++)
        {
            long currentTimestamp = timestamps[i];
            long delta = unchecked(currentTimestamp - previousTimestamp);
            long deltaOfDelta = unchecked(delta - previousDelta);

            EncodeDeltaOfDelta(ref writer, deltaOfDelta);

            previousDelta = delta;
            previousTimestamp = currentTimestamp;
        }

        return writer.ToArray();
    }

    /// <summary>
    /// Decodes a delta-of-delta encoded payload into the expected number of timestamps.
    /// </summary>
    public long[] Decode(ReadOnlySpan<byte> payload, int expectedCount)
    {
        if (!TryDecode(payload, expectedCount, out long[] timestamps, out string? error))
        {
            throw new FormatException(error ?? "Failed to decode delta-of-delta timestamps.");
        }

        return timestamps;
    }

    /// <summary>
    /// Attempts to decode a delta-of-delta encoded payload without throwing on format errors.
    /// </summary>
    public bool TryDecode(
        ReadOnlySpan<byte> payload,
        int expectedCount,
        out long[] timestamps,
        out string? error)
    {
        timestamps = Array.Empty<long>();
        error = null;

        if (expectedCount < 0)
        {
            error = "Expected count cannot be negative.";
            return false;
        }

        if (expectedCount == 0)
        {
            return true;
        }

        if (expectedCount == 1)
        {
            if (payload.Length < HeaderSingleSize)
            {
                error = $"Payload too short for single timestamp header: expected {HeaderSingleSize} bytes, got {payload.Length}.";
                return false;
            }

            timestamps = new[] { BinaryPrimitives.ReadInt64LittleEndian(payload) };
            return true;
        }

        if (payload.Length < HeaderPairSize)
        {
            error = $"Payload too short for timestamp header: expected {HeaderPairSize} bytes, got {payload.Length}.";
            return false;
        }

        long[] result = new long[expectedCount];
        var reader = new BitReader(payload);

        long previousTimestamp = reader.ReadRawInt64();
        long previousDelta = reader.ReadRawInt64();
        long currentTimestamp = unchecked(previousTimestamp + previousDelta);

        result[0] = previousTimestamp;
        result[1] = currentTimestamp;
        previousTimestamp = currentTimestamp;

        for (int i = 2; i < expectedCount; i++)
        {
            if (!TryDecodeDeltaOfDelta(ref reader, out long deltaOfDelta))
            {
                error = $"Unexpected end of bitstream while decoding timestamp index {i}.";
                return false;
            }

            long delta = unchecked(previousDelta + deltaOfDelta);
            currentTimestamp = unchecked(previousTimestamp + delta);
            result[i] = currentTimestamp;

            previousDelta = delta;
            previousTimestamp = currentTimestamp;
        }

        timestamps = result;
        return true;
    }

    /// <summary>
    /// Computes the achieved compression ratio relative to uncompressed 8-byte timestamps.
    /// </summary>
    public double EstimateCompressionRatio(IReadOnlyList<long> timestamps)
    {
        ArgumentNullException.ThrowIfNull(timestamps);
        if (timestamps.Count == 0)
        {
            return 1.0;
        }

        byte[] encoded = Encode(timestamps);
        long rawBytes = (long)timestamps.Count * sizeof(long);
        return (double)rawBytes / encoded.Length;
    }

    private static void EncodeDeltaOfDelta(ref BitWriter writer, long deltaOfDelta)
    {
        if (deltaOfDelta == 0)
        {
            writer.WriteBit(0);
            return;
        }

        if (deltaOfDelta is >= -63 and <= 64)
        {
            writer.WriteBits(0b10UL, 2);
            writer.WriteBits((ulong)(deltaOfDelta + 63), 7);
            return;
        }

        if (deltaOfDelta is >= -255 and <= 256)
        {
            writer.WriteBits(0b110UL, 3);
            writer.WriteBits((ulong)(deltaOfDelta + 255), 9);
            return;
        }

        if (deltaOfDelta is >= -2047 and <= 2048)
        {
            writer.WriteBits(0b1110UL, 4);
            writer.WriteBits((ulong)(deltaOfDelta + 2047), 12);
            return;
        }

        writer.WriteBits(0b1111UL, 4);
        writer.WriteBits(unchecked((ulong)deltaOfDelta), 64);
    }

    private static bool TryDecodeDeltaOfDelta(ref BitReader reader, out long deltaOfDelta)
    {
        deltaOfDelta = 0;

        if (!reader.TryReadBit(out int bit0))
        {
            return false;
        }

        if (bit0 == 0)
        {
            return true;
        }

        if (!reader.TryReadBit(out int bit1))
        {
            return false;
        }

        if (bit1 == 0)
        {
            if (!reader.TryReadBits(7, out ulong value))
            {
                return false;
            }

            deltaOfDelta = (long)value - 63;
            return true;
        }

        if (!reader.TryReadBit(out int bit2))
        {
            return false;
        }

        if (bit2 == 0)
        {
            if (!reader.TryReadBits(9, out ulong value))
            {
                return false;
            }

            deltaOfDelta = (long)value - 255;
            return true;
        }

        if (!reader.TryReadBit(out int bit3))
        {
            return false;
        }

        if (bit3 == 0)
        {
            if (!reader.TryReadBits(12, out ulong value))
            {
                return false;
            }

            deltaOfDelta = (long)value - 2047;
            return true;
        }

        if (!reader.TryReadBits(64, out ulong fullValue))
        {
            return false;
        }

        deltaOfDelta = unchecked((long)fullValue);
        return true;
    }

    private struct BitWriter
    {
        private byte[] _buffer;
        private int _byteIndex;
        private int _bitOffset;

        public BitWriter(int initialCapacity)
        {
            _buffer = new byte[Math.Max(initialCapacity, 16)];
            _byteIndex = 0;
            _bitOffset = 0;
        }

        public void WriteRawInt64(long value)
        {
            EnsureCapacity(_byteIndex + 8);
            BinaryPrimitives.WriteInt64LittleEndian(_buffer.AsSpan(_byteIndex, 8), value);
            _byteIndex += 8;
        }

        public void WriteBit(int bit)
        {
            EnsureCapacity(_byteIndex + 1);
            if ((bit & 1) != 0)
            {
                _buffer[_byteIndex] |= (byte)(1 << (7 - _bitOffset));
            }

            _bitOffset++;
            if (_bitOffset == 8)
            {
                _bitOffset = 0;
                _byteIndex++;
            }
        }

        public void WriteBits(ulong value, int bitCount)
        {
            for (int i = bitCount - 1; i >= 0; i--)
            {
                WriteBit((int)((value >> i) & 1UL));
            }
        }

        public readonly byte[] ToArray()
        {
            int length = _byteIndex + (_bitOffset > 0 ? 1 : 0);
            byte[] result = new byte[length];
            Array.Copy(_buffer, 0, result, 0, length);
            return result;
        }

        private void EnsureCapacity(int requiredBytes)
        {
            if (requiredBytes <= _buffer.Length)
            {
                return;
            }

            int newSize = Math.Max(_buffer.Length * 2, requiredBytes);
            Array.Resize(ref _buffer, newSize);
        }
    }

    private ref struct BitReader
    {
        private readonly ReadOnlySpan<byte> _data;
        private int _byteIndex;
        private int _bitOffset;

        public BitReader(ReadOnlySpan<byte> data)
        {
            _data = data;
            _byteIndex = 0;
            _bitOffset = 0;
        }

        public long ReadRawInt64()
        {
            long value = BinaryPrimitives.ReadInt64LittleEndian(_data.Slice(_byteIndex, 8));
            _byteIndex += 8;
            return value;
        }

        public bool TryReadBit(out int bit)
        {
            if (_byteIndex >= _data.Length)
            {
                bit = 0;
                return false;
            }

            bit = (_data[_byteIndex] >> (7 - _bitOffset)) & 1;
            _bitOffset++;
            if (_bitOffset == 8)
            {
                _bitOffset = 0;
                _byteIndex++;
            }

            return true;
        }

        public bool TryReadBits(int bitCount, out ulong value)
        {
            value = 0;
            for (int i = 0; i < bitCount; i++)
            {
                if (!TryReadBit(out int bit))
                {
                    return false;
                }

                value = (value << 1) | (uint)bit;
            }

            return true;
        }
    }
}
