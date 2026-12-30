using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Strata.Core.Columnar.Encodings;

public static class ZstdDictionaryStubCodec
{
    public const int HeaderSize = 18;
    public const byte FormatVersion = 0x01;
    public const byte FlagHasDictionary = 0x01;
    private const int MinMatchLength = 4;
    private const int MaxMatchLength = 131;
    private const int MaxLiteralRun = 128;
    private const int MaxWindowSize = 32768;

    private static ReadOnlySpan<byte> MagicBytes => "ZSTD"u8;

    public static byte[] TrainDictionary(IReadOnlyList<byte[]> samples, int maxDictionarySize = 4096)
    {
        if (samples is null)
        {
            throw new ArgumentNullException(nameof(samples));
        }

        if (maxDictionarySize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDictionarySize), "Dictionary size must be positive.");
        }

        Dictionary<ulong, (byte[] Bytes, int Count)> frequencies = new Dictionary<ulong, (byte[], int)>();
        const int gramLength = 8;

        for (int s = 0; s < samples.Count; s++)
        {
            byte[] sample = samples[s];
            if (sample is null || sample.Length < gramLength)
            {
                continue;
            }

            for (int i = 0; i <= sample.Length - gramLength; i++)
            {
                ReadOnlySpan<byte> slice = sample.AsSpan(i, gramLength);
                ulong key = ReadUInt64LittleEndian(slice);
                if (frequencies.TryGetValue(key, out var entry))
                {
                    frequencies[key] = (entry.Bytes, entry.Count + 1);
                }
                else
                {
                    frequencies[key] = (slice.ToArray(), 1);
                }
            }
        }

        List<(byte[] Bytes, int Count)> ranked = frequencies.Values
            .Where(x => x.Count > 1)
            .OrderByDescending(x => x.Count)
            .ToList();

        List<byte> dictionary = new List<byte>(Math.Min(maxDictionarySize, 1024));
        for (int i = 0; i < ranked.Count && dictionary.Count + gramLength <= maxDictionarySize; i++)
        {
            dictionary.AddRange(ranked[i].Bytes);
        }

        return dictionary.ToArray();
    }

    public static uint ComputeDictionaryId(ReadOnlySpan<byte> dictionary)
    {
        if (dictionary.IsEmpty)
        {
            return 0u;
        }

        return ComputeFnv1a(dictionary);
    }

    public static bool IsStubCompressed(ReadOnlySpan<byte> data)
    {
        return data.Length >= HeaderSize
            && data.Slice(0, 4).SequenceEqual(MagicBytes)
            && data[4] == FormatVersion;
    }

    public static bool TryReadHeader(
        ReadOnlySpan<byte> data,
        out int uncompressedLength,
        out uint dictionaryId,
        out bool usesDictionary)
    {
        uncompressedLength = 0;
        dictionaryId = 0;
        usesDictionary = false;

        if (!IsStubCompressed(data))
        {
            return false;
        }

        usesDictionary = (data[5] & FlagHasDictionary) != 0;
        dictionaryId = ReadUInt32LittleEndian(data.Slice(6, 4));
        int length = (int)ReadUInt32LittleEndian(data.Slice(10, 4));
        if (length < 0)
        {
            return false;
        }

        uncompressedLength = length;
        return true;
    }

    public static byte[] Compress(ReadOnlySpan<byte> input, ReadOnlySpan<byte> dictionary = default)
    {
        bool hasDict = !dictionary.IsEmpty;
        uint dictId = hasDict ? ComputeDictionaryId(dictionary) : 0u;
        uint checksum = ComputeFnv1a(input);

        byte[] window = new byte[dictionary.Length + input.Length];
        if (hasDict)
        {
            dictionary.CopyTo(window);
        }

        input.CopyTo(window.AsSpan(dictionary.Length));

        List<byte> output = new List<byte>(HeaderSize + input.Length);
        for (int i = 0; i < HeaderSize; i++)
        {
            output.Add(0);
        }

        int pos = 0;
        int literalStart = 0;
        while (pos < input.Length)
        {
            int absPos = dictionary.Length + pos;
            FindBestMatch(window, absPos, out int bestDistance, out int bestLength);
            if (bestLength >= MinMatchLength)
            {
                FlushLiterals(input, literalStart, pos - literalStart, output);
                output.Add((byte)(0x80 | (bestLength - MinMatchLength)));
                output.Add((byte)(bestDistance & 0xFF));
                output.Add((byte)((bestDistance >> 8) & 0xFF));
                pos += bestLength;
                literalStart = pos;
            }
            else
            {
                pos++;
                if (pos - literalStart == MaxLiteralRun)
                {
                    FlushLiterals(input, literalStart, MaxLiteralRun, output);
                    literalStart = pos;
                }
            }
        }

        FlushLiterals(input, literalStart, input.Length - literalStart, output);

        byte[] result = output.ToArray();
        MagicBytes.CopyTo(result.AsSpan(0, 4));
        result[4] = FormatVersion;
        result[5] = hasDict ? FlagHasDictionary : (byte)0;
        WriteUInt32LittleEndian(result.AsSpan(6, 4), dictId);
        WriteUInt32LittleEndian(result.AsSpan(10, 4), (uint)input.Length);
        WriteUInt32LittleEndian(result.AsSpan(14, 4), checksum);
        return result;
    }

    public static byte[] Decompress(ReadOnlySpan<byte> compressed, ReadOnlySpan<byte> dictionary = default)
    {
        if (!TryReadHeader(compressed, out int uncompressedLength, out uint expectedDictId, out bool usesDict))
        {
            throw new InvalidDataException("Invalid or unsupported Zstd stub stream header.");
        }

        uint expectedChecksum = ReadUInt32LittleEndian(compressed.Slice(14, 4));
        if (usesDict)
        {
            if (dictionary.IsEmpty)
            {
                throw new InvalidDataException(
                    $"Stream requires dictionary ID 0x{expectedDictId:X8}, but none was supplied.");
            }

            uint actualDictId = ComputeDictionaryId(dictionary);
            if (actualDictId != expectedDictId)
            {
                throw new InvalidDataException(
                    $"Dictionary ID mismatch: expected 0x{expectedDictId:X8}, got 0x{actualDictId:X8}.");
            }
        }

        int dictLen = usesDict ? dictionary.Length : 0;
        byte[] window = new byte[dictLen + uncompressedLength];
        if (dictLen > 0)
        {
            dictionary.CopyTo(window);
        }

        int readPos = HeaderSize;
        int writePos = dictLen;
        while (readPos < compressed.Length)
        {
            byte token = compressed[readPos++];
            if ((token & 0x80) == 0)
            {
                int literalLength = token + 1;
                if (readPos + literalLength > compressed.Length || writePos + literalLength > window.Length)
                {
                    throw new InvalidDataException("Corrupt literal token in Zstd stub stream.");
                }

                compressed.Slice(readPos, literalLength).CopyTo(window.AsSpan(writePos));
                readPos += literalLength;
                writePos += literalLength;
            }
            else
            {
                int matchLength = (token & 0x7F) + MinMatchLength;
                if (readPos + 2 > compressed.Length)
                {
                    throw new InvalidDataException("Truncated match distance in Zstd stub stream.");
                }

                int distance = compressed[readPos] | (compressed[readPos + 1] << 8);
                readPos += 2;
                if (distance <= 0 || distance > writePos || writePos + matchLength > window.Length)
                {
                    throw new InvalidDataException("Invalid back-reference in Zstd stub stream.");
                }

                for (int i = 0; i < matchLength; i++)
                {
                    window[writePos] = window[writePos - distance];
                    writePos++;
                }
            }
        }

        if (writePos != window.Length)
        {
            throw new InvalidDataException(
                $"Decompressed length mismatch: expected {uncompressedLength}, got {writePos - dictLen}.");
        }

        byte[] output = window.AsSpan(dictLen, uncompressedLength).ToArray();
        uint actualChecksum = ComputeFnv1a(output);
        if (actualChecksum != expectedChecksum)
        {
            throw new InvalidDataException(
                $"Checksum mismatch: expected 0x{expectedChecksum:X8}, got 0x{actualChecksum:X8}.");
        }

        return output;
    }

    private static void FindBestMatch(byte[] window, int pos, out int bestDistance, out int bestLength)
    {
        bestDistance = 0;
        bestLength = 0;
        int remaining = window.Length - pos;
        if (remaining < MinMatchLength)
        {
            return;
        }

        int maxLen = Math.Min(MaxMatchLength, remaining);
        int start = Math.Max(0, pos - MaxWindowSize);
        for (int candidate = pos - 1; candidate >= start; candidate--)
        {
            if (window[candidate] != window[pos] || window[candidate + 1] != window[pos + 1])
            {
                continue;
            }

            int len = 2;
            while (len < maxLen && window[candidate + len] == window[pos + len])
            {
                len++;
            }

            if (len > bestLength)
            {
                bestLength = len;
                bestDistance = pos - candidate;
                if (bestLength == maxLen)
                {
                    return;
                }
            }
        }
    }

    private static void FlushLiterals(ReadOnlySpan<byte> input, int start, int length, List<byte> output)
    {
        int offset = 0;
        while (offset < length)
        {
            int chunk = Math.Min(MaxLiteralRun, length - offset);
            output.Add((byte)(chunk - 1));
            for (int i = 0; i < chunk; i++)
            {
                output.Add(input[start + offset + i]);
            }

            offset += chunk;
        }
    }

    private static uint ComputeFnv1a(ReadOnlySpan<byte> data)
    {
        const uint offsetBasis = 2166136261u;
        const uint prime = 16777619u;
        uint hash = offsetBasis;
        for (int i = 0; i < data.Length; i++)
        {
            hash ^= data[i];
            hash *= prime;
        }

        return hash;
    }

    private static void WriteUInt32LittleEndian(Span<byte> destination, uint value)
    {
        destination[0] = (byte)value;
        destination[1] = (byte)(value >> 8);
        destination[2] = (byte)(value >> 16);
        destination[3] = (byte)(value >> 24);
    }

    private static uint ReadUInt32LittleEndian(ReadOnlySpan<byte> source)
    {
        return (uint)source[0]
            | ((uint)source[1] << 8)
            | ((uint)source[2] << 16)
            | ((uint)source[3] << 24);
    }

    private static ulong ReadUInt64LittleEndian(ReadOnlySpan<byte> source)
    {
        ulong value = 0;
        for (int i = 0; i < 8; i++)
        {
            value |= (ulong)source[i] << (i * 8);
        }

        return value;
    }
}
