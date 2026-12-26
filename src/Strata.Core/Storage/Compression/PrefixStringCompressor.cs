using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;
using Strata.Core.Storage;

namespace Strata.Core.Storage.Compression;

public sealed record PrefixCompressionStats(
    int EntryCount,
    int NonNullCount,
    int NullCount,
    int RawUtf8Bytes,
    int CompressedBytes,
    int TotalSharedPrefixBytes,
    double AverageSharedPrefixBytes,
    double CompressionRatio);

/// <summary>
/// Compressor front-coding por prefixo comum com pontos de reinício periódicos (restart intervals)
/// para páginas de chaves B+Tree ordenadas e colunas de texto com suporte a busca binária direta.
/// </summary>
public sealed class PrefixStringCompressor
{
    public const int DefaultRestartInterval = 16;
    private const int HeaderSize = 19;
    private const int TrailerSize = 4;
    private const byte FormatVersion = 0x01;
    private const byte NullEntryFlag = 0x00;
    private const byte NonNullEntryFlag = 0x01;
    private const int MaxStringUtf8Bytes = 16 * 1024 * 1024;

    private static readonly byte[] Magic = [0x53, 0x50, 0x46, 0x58];
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly int _restartInterval;

    public PrefixStringCompressor(int restartInterval = DefaultRestartInterval)
    {
        if (restartInterval < 1 || restartInterval > 256)
        {
            throw new ArgumentOutOfRangeException(
                nameof(restartInterval),
                "Restart interval must be between 1 and 256.");
        }
        _restartInterval = restartInterval;
    }

    public int RestartInterval => _restartInterval;

    public byte[] Compress(IReadOnlyList<string?> values)
    {
        ArgumentNullException.ThrowIfNull(values);

        int entryCount = values.Count;
        List<byte> data = new(Math.Max(64, entryCount * 8));
        List<int> restartOffsets = new(entryCount == 0 ? 0 : (entryCount + _restartInterval - 1) / _restartInterval);
        byte[] prevUtf8 = Array.Empty<byte>();

        for (int i = 0; i < entryCount; i++)
        {
            bool isRestart = i % _restartInterval == 0;
            if (isRestart)
            {
                restartOffsets.Add(data.Count);
                prevUtf8 = Array.Empty<byte>();
            }

            string? value = values[i];
            if (value is null)
            {
                data.Add(NullEntryFlag);
                prevUtf8 = Array.Empty<byte>();
                continue;
            }

            byte[] utf8 = StrictUtf8.GetBytes(value);
            if (utf8.Length > MaxStringUtf8Bytes)
            {
                throw new StrataStorageException(
                    "ST6611",
                    $"Entry at index {i} exceeds maximum UTF-8 byte length ({MaxStringUtf8Bytes}).");
            }

            int shared = prevUtf8.Length == 0 ? 0 : ComputeLongestCommonPrefixBytes(prevUtf8, utf8);
            int suffixLen = utf8.Length - shared;

            data.Add(NonNullEntryFlag);
            WriteVarUInt32(data, (uint)shared);
            WriteVarUInt32(data, (uint)suffixLen);
            for (int b = shared; b < utf8.Length; b++)
            {
                data.Add(utf8[b]);
            }

            prevUtf8 = utf8;
        }

        int restartTableBytes = restartOffsets.Count * 4;
        int totalBytes = HeaderSize + data.Count + restartTableBytes + TrailerSize;
        byte[] result = new byte[totalBytes];

        Magic.AsSpan().CopyTo(result.AsSpan(0, 4));
        result[4] = FormatVersion;
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(5, 2), (ushort)_restartInterval);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(7, 4), entryCount);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(11, 4), restartOffsets.Count);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(15, 4), data.Count);

        data.CopyTo(result, HeaderSize);
        int restartStart = HeaderSize + data.Count;
        for (int i = 0; i < restartOffsets.Count; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(restartStart + i * 4, 4), restartOffsets[i]);
        }

        int trailerOffset = HeaderSize + data.Count + restartTableBytes;
        uint checksum = ComputeFnv1a32(result.AsSpan(0, trailerOffset));
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(trailerOffset, 4), checksum);
        return result;
    }

    public byte[] CompressSorted(IReadOnlyList<string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        for (int i = 0; i < values.Count; i++)
        {
            if (values[i] is null)
            {
                throw new StrataStorageException("ST6610", $"Sorted key list cannot contain null at index {i}.");
            }
            if (i > 0 && string.CompareOrdinal(values[i - 1], values[i]) > 0)
            {
                throw new StrataStorageException(
                    "ST6610",
                    $"Input keys are not in ascending ordinal order at index {i}.");
            }
        }

        return Compress(values);
    }

    public string?[] Decompress(ReadOnlySpan<byte> compressed)
    {
        ParseHeader(
            compressed,
            out ushort restartInterval,
            out int entryCount,
            out int restartCount,
            out int dataLen);

        if (entryCount == 0)
        {
            return Array.Empty<string?>();
        }

        ReadOnlySpan<byte> data = compressed.Slice(HeaderSize, dataLen);
        string?[] output = new string?[entryCount];
        byte[] prevUtf8 = Array.Empty<byte>();
        int pos = 0;

        for (int i = 0; i < entryCount; i++)
        {
            bool isRestart = i % restartInterval == 0;
            if (isRestart)
            {
                prevUtf8 = Array.Empty<byte>();
            }

            output[i] = ReadNextEntry(data, ref pos, ref prevUtf8, isRestart, i);
        }

        if (pos != dataLen)
        {
            throw new StrataStorageException(
                "ST6613",
                $"Prefix-compressed data section has {dataLen - pos} unexpected trailing bytes after {entryCount} entries.");
        }

        _ = restartCount;
        return output;
    }

    public string? GetAt(ReadOnlySpan<byte> compressed, int index)
    {
        ParseHeader(
            compressed,
            out ushort restartInterval,
            out int entryCount,
            out int restartCount,
            out int dataLen);

        if (index < 0 || index >= entryCount)
        {
            throw new ArgumentOutOfRangeException(
                nameof(index),
                $"Entry index {index} is out of bounds for count {entryCount}.");
        }

        int restartIdx = index / restartInterval;
        int offset = ReadRestartOffset(compressed, dataLen, restartCount, restartIdx);
        ReadOnlySpan<byte> data = compressed.Slice(HeaderSize, dataLen);

        int steps = index % restartInterval;
        int bucketStart = restartIdx * restartInterval;
        byte[] prevUtf8 = Array.Empty<byte>();
        int pos = offset;
        string? current = null;

        for (int s = 0; s <= steps; s++)
        {
            current = ReadNextEntry(data, ref pos, ref prevUtf8, s == 0, bucketStart + s);
        }

        return current;
    }

    public int BinarySearch(ReadOnlySpan<byte> compressed, string target)
    {
        ArgumentNullException.ThrowIfNull(target);
        ParseHeader(
            compressed,
            out ushort restartInterval,
            out int entryCount,
            out int restartCount,
            out int dataLen);

        if (entryCount == 0)
        {
            return ~0;
        }

        ReadOnlySpan<byte> data = compressed.Slice(HeaderSize, dataLen);
        int lo = 0;
        int hi = restartCount - 1;

        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            int anchorOffset = ReadRestartOffset(compressed, dataLen, restartCount, mid);
            byte[] anchorPrev = Array.Empty<byte>();
            int pos = anchorOffset;
            string? anchorVal = ReadNextEntry(data, ref pos, ref anchorPrev, isRestart: true, mid * restartInterval);
            if (anchorVal is null)
            {
                throw new StrataStorageException(
                    "ST6615",
                    "Binary search is not supported on prefix blocks containing NULL entries.");
            }

            int cmp = string.CompareOrdinal(anchorVal, target);
            if (cmp == 0)
            {
                return mid * restartInterval;
            }
            if (cmp < 0)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        if (hi < 0)
        {
            return ~0;
        }

        int bucketStart = hi * restartInterval;
        int bucketEnd = Math.Min(entryCount, bucketStart + restartInterval);
        int bucketOffset = ReadRestartOffset(compressed, dataLen, restartCount, hi);
        int scanPos = bucketOffset;
        byte[] prevUtf8 = Array.Empty<byte>();
        string? prevVal = null;

        for (int idx = bucketStart; idx < bucketEnd; idx++)
        {
            string? val = ReadNextEntry(data, ref scanPos, ref prevUtf8, idx == bucketStart, idx);
            if (val is null)
            {
                throw new StrataStorageException(
                    "ST6615",
                    "Binary search is not supported on prefix blocks containing NULL entries.");
            }
            if (prevVal is not null && string.CompareOrdinal(prevVal, val) > 0)
            {
                throw new StrataStorageException(
                    "ST6610",
                    $"Prefix block is not sorted at index {idx}.");
            }
            prevVal = val;

            int cmp = string.CompareOrdinal(val, target);
            if (cmp == 0)
            {
                return idx;
            }
            if (cmp > 0)
            {
                return ~idx;
            }
        }

        return ~bucketEnd;
    }

    public int GetEntryCount(ReadOnlySpan<byte> compressed)
    {
        ParseHeader(compressed, out _, out int entryCount, out _, out _);
        return entryCount;
    }

    public PrefixCompressionStats ComputeStatistics(IReadOnlyList<string?> values)
    {
        ArgumentNullException.ThrowIfNull(values);

        byte[] compressed = Compress(values);
        int nonNull = 0;
        int nullCount = 0;
        int rawBytes = 0;
        int sharedSum = 0;
        byte[] prevUtf8 = Array.Empty<byte>();

        for (int i = 0; i < values.Count; i++)
        {
            if (i % _restartInterval == 0)
            {
                prevUtf8 = Array.Empty<byte>();
            }

            string? val = values[i];
            if (val is null)
            {
                nullCount++;
                prevUtf8 = Array.Empty<byte>();
                continue;
            }

            nonNull++;
            byte[] utf8 = StrictUtf8.GetBytes(val);
            rawBytes += utf8.Length;
            if (prevUtf8.Length > 0)
            {
                sharedSum += ComputeLongestCommonPrefixBytes(prevUtf8, utf8);
            }
            prevUtf8 = utf8;
        }

        double avgPrefix = nonNull > 0 ? (double)sharedSum / nonNull : 0.0;
        double ratio = compressed.Length > 0 ? (double)Math.Max(1, rawBytes) / compressed.Length : 1.0;
        return new PrefixCompressionStats(
            values.Count,
            nonNull,
            nullCount,
            rawBytes,
            compressed.Length,
            sharedSum,
            avgPrefix,
            ratio);
    }

    public static int ComputeLongestCommonPrefixBytes(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        int limit = Math.Min(left.Length, right.Length);
        int len = 0;
        while (len < limit && left[len] == right[len])
        {
            len++;
        }
        return len;
    }

    private static string? ReadNextEntry(
        ReadOnlySpan<byte> data,
        ref int pos,
        ref byte[] prevUtf8,
        bool isRestart,
        int entryIndex)
    {
        if (pos >= data.Length)
        {
            throw new StrataStorageException(
                "ST6613",
                $"Prefix-compressed data truncated at entry {entryIndex}.");
        }

        byte flag = data[pos++];
        if (flag == NullEntryFlag)
        {
            prevUtf8 = Array.Empty<byte>();
            return null;
        }

        if (flag != NonNullEntryFlag)
        {
            throw new StrataStorageException(
                "ST6613",
                $"Unknown entry flag 0x{flag:X2} at entry {entryIndex}.");
        }

        uint sharedU = ReadVarUInt32(data, ref pos);
        uint suffixU = ReadVarUInt32(data, ref pos);

        if (sharedU > (uint)prevUtf8.Length || (isRestart && sharedU != 0))
        {
            throw new StrataStorageException(
                "ST6613",
                $"Invalid shared prefix length ({sharedU}) at entry {entryIndex} (previous length {prevUtf8.Length}).");
        }

        int shared = (int)sharedU;
        if (suffixU > (uint)(data.Length - pos) || shared > MaxStringUtf8Bytes - (int)suffixU)
        {
            throw new StrataStorageException(
                "ST6613",
                $"Truncated or oversized suffix length ({suffixU}) at entry {entryIndex}.");
        }

        int suffixLen = (int)suffixU;
        byte[] full = new byte[shared + suffixLen];
        if (shared > 0)
        {
            prevUtf8.AsSpan(0, shared).CopyTo(full.AsSpan(0, shared));
        }
        if (suffixLen > 0)
        {
            data.Slice(pos, suffixLen).CopyTo(full.AsSpan(shared, suffixLen));
            pos += suffixLen;
        }

        prevUtf8 = full;
        try
        {
            return StrictUtf8.GetString(full);
        }
        catch (DecoderFallbackException ex)
        {
            throw new StrataStorageException(
                "ST6614",
                $"Invalid UTF-8 sequence decoded at entry {entryIndex}: {ex.Message}");
        }
    }

    private static int ReadRestartOffset(ReadOnlySpan<byte> compressed, int dataLen, int restartCount, int restartIdx)
    {
        if (restartIdx < 0 || restartIdx >= restartCount)
        {
            throw new StrataStorageException("ST6612", $"Restart index {restartIdx} out of range ({restartCount}).");
        }

        int tableStart = HeaderSize + dataLen;
        int offset = BinaryPrimitives.ReadInt32LittleEndian(compressed.Slice(tableStart + restartIdx * 4, 4));
        if (offset < 0 || offset >= dataLen)
        {
            throw new StrataStorageException(
                "ST6612",
                $"Corrupt restart offset ({offset}) for data section length {dataLen}.");
        }
        return offset;
    }

    private static void ParseHeader(
        ReadOnlySpan<byte> compressed,
        out ushort restartInterval,
        out int entryCount,
        out int restartCount,
        out int dataLen)
    {
        if (compressed.Length < HeaderSize + TrailerSize)
        {
            throw new StrataStorageException("ST6612", "Prefix-compressed buffer is truncated.");
        }

        if (!compressed[..4].SequenceEqual(Magic))
        {
            throw new StrataStorageException("ST6612", "Invalid prefix-compressed magic header.");
        }

        if (compressed[4] != FormatVersion)
        {
            throw new StrataStorageException("ST6612", $"Unsupported prefix format version {compressed[4]}.");
        }

        restartInterval = BinaryPrimitives.ReadUInt16LittleEndian(compressed.Slice(5, 2));
        entryCount = BinaryPrimitives.ReadInt32LittleEndian(compressed.Slice(7, 4));
        restartCount = BinaryPrimitives.ReadInt32LittleEndian(compressed.Slice(11, 4));
        dataLen = BinaryPrimitives.ReadInt32LittleEndian(compressed.Slice(15, 4));

        if (restartInterval < 1 || restartInterval > 256 || entryCount < 0 || restartCount < 0 || dataLen < 0)
        {
            throw new StrataStorageException("ST6612", "Invalid header metadata in prefix-compressed buffer.");
        }

        int expectedRestartCount = entryCount == 0 ? 0 : (entryCount + restartInterval - 1) / restartInterval;
        if (restartCount != expectedRestartCount)
        {
            throw new StrataStorageException(
                "ST6612",
                $"Restart directory count ({restartCount}) mismatches expected ({expectedRestartCount}).");
        }

        long expectedTotal = (long)HeaderSize + dataLen + (long)restartCount * 4 + TrailerSize;
        if (compressed.Length != expectedTotal)
        {
            throw new StrataStorageException(
                "ST6612",
                $"Prefix-compressed buffer size ({compressed.Length}) mismatches header ({expectedTotal}).");
        }

        int trailerOffset = compressed.Length - TrailerSize;
        uint expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(compressed.Slice(trailerOffset, 4));
        uint actualCrc = ComputeFnv1a32(compressed[..trailerOffset]);
        if (expectedCrc != actualCrc)
        {
            throw new StrataStorageException(
                "ST6616",
                $"Prefix-compressed FNV-1a checksum mismatch (expected 0x{expectedCrc:X8}, got 0x{actualCrc:X8}).");
        }
    }

    private static void WriteVarUInt32(List<byte> output, uint value)
    {
        while (value >= 0x80U)
        {
            output.Add((byte)((value & 0x7FU) | 0x80U));
            value >>= 7;
        }
        output.Add((byte)value);
    }

    private static uint ReadVarUInt32(ReadOnlySpan<byte> data, ref int pos)
    {
        uint result = 0;
        int shift = 0;
        for (int i = 0; i < 5; i++)
        {
            if (pos >= data.Length)
            {
                throw new StrataStorageException("ST6613", "Truncated varint in prefix-compressed stream.");
            }
            byte b = data[pos++];
            if (i == 4 && (b > 0x0F || (b & 0x80) != 0))
            {
                throw new StrataStorageException("ST6613", "Malformed 32-bit varint in prefix-compressed stream.");
            }
            result |= (uint)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return result;
            }
            shift += 7;
        }

        throw new StrataStorageException("ST6613", "Overlong 32-bit varint in prefix-compressed stream.");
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
