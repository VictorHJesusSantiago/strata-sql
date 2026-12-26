using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;
using Strata.Core.Storage;

namespace Strata.Core.Storage.Compression;

public sealed record DictionaryPageStats(
    int RowCount,
    int DictionaryCardinality,
    int NullCount,
    int CodeWidthBytes,
    int EncodedBytes,
    int EstimatedRawBytes,
    double CompressionRatio,
    bool IsChecksumValid);

/// <summary>
/// Codificador de página por dicionário para colunas de texto de baixa cardinalidade,
/// com largura adaptativa de código (1/2/4 bytes), bitmap de nulos e pushdown de predicados.
/// </summary>
public sealed class DictionaryPageEncoder
{
    public const int DefaultMaxDictionaryEntries = 65536;
    private const int HeaderSize = 15;
    private const int TrailerSize = 4;
    private const byte FormatVersion = 0x01;
    private const byte FlagHasNulls = 0x01;

    private static readonly byte[] Magic = [0x53, 0x44, 0x43, 0x54];
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly int _maxDictionaryEntries;

    public DictionaryPageEncoder(int maxDictionaryEntries = DefaultMaxDictionaryEntries)
    {
        if (maxDictionaryEntries < 1 || maxDictionaryEntries > 1_000_000)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxDictionaryEntries),
                "Max dictionary entries must be between 1 and 1,000,000.");
        }
        _maxDictionaryEntries = maxDictionaryEntries;
    }

    public int MaxDictionaryEntries => _maxDictionaryEntries;

    public byte[] Encode(IReadOnlyList<string?> values)
    {
        ArgumentNullException.ThrowIfNull(values);

        int rowCount = values.Count;
        Dictionary<string, int> idByValue = new(StringComparer.Ordinal);
        List<byte[]> dictEntries = new();
        int[] rowCodes = new int[rowCount];
        bool hasNulls = false;

        for (int i = 0; i < rowCount; i++)
        {
            string? val = values[i];
            if (val is null)
            {
                hasNulls = true;
                rowCodes[i] = 0;
                continue;
            }

            if (!idByValue.TryGetValue(val, out int code))
            {
                if (dictEntries.Count >= _maxDictionaryEntries)
                {
                    throw new StrataStorageException(
                        "ST6620",
                        $"Dictionary cardinality exceeded limit of {_maxDictionaryEntries} unique entries.");
                }

                byte[] utf8 = StrictUtf8.GetBytes(val);
                code = dictEntries.Count;
                idByValue.Add(val, code);
                dictEntries.Add(utf8);
            }

            rowCodes[i] = code;
        }

        byte codeWidth = SelectCodeWidth(dictEntries.Count);
        List<byte> dictSection = new(dictEntries.Count * 12);
        for (int i = 0; i < dictEntries.Count; i++)
        {
            byte[] entry = dictEntries[i];
            WriteVarUInt32(dictSection, (uint)entry.Length);
            for (int b = 0; b < entry.Length; b++)
            {
                dictSection.Add(entry[b]);
            }
        }

        int bitmapBytes = hasNulls ? (rowCount + 7) / 8 : 0;
        long codesBytesLong = (long)rowCount * codeWidth;
        long totalLengthLong = HeaderSize + dictSection.Count + bitmapBytes + codesBytesLong + TrailerSize;
        if (totalLengthLong > int.MaxValue)
        {
            throw new StrataStorageException("ST6621", "Encoded dictionary page exceeds maximum buffer size.");
        }

        byte[] encoded = new byte[(int)totalLengthLong];
        Magic.AsSpan().CopyTo(encoded.AsSpan(0, 4));
        encoded[4] = FormatVersion;
        encoded[5] = codeWidth;
        encoded[6] = hasNulls ? FlagHasNulls : (byte)0x00;
        BinaryPrimitives.WriteInt32LittleEndian(encoded.AsSpan(7, 4), rowCount);
        BinaryPrimitives.WriteInt32LittleEndian(encoded.AsSpan(11, 4), dictEntries.Count);

        dictSection.CopyTo(encoded, HeaderSize);
        int cursor = HeaderSize + dictSection.Count;

        if (hasNulls)
        {
            for (int i = 0; i < rowCount; i++)
            {
                if (values[i] is not null)
                {
                    encoded[cursor + (i >> 3)] |= (byte)(1 << (i & 7));
                }
            }
            cursor += bitmapBytes;
        }

        WriteCodeArray(encoded.AsSpan(cursor, (int)codesBytesLong), rowCodes, codeWidth);
        int trailerOffset = cursor + (int)codesBytesLong;
        uint checksum = ComputeFnv1a32(encoded.AsSpan(0, trailerOffset));
        BinaryPrimitives.WriteUInt32LittleEndian(encoded.AsSpan(trailerOffset, 4), checksum);

        return encoded;
    }

    public string?[] Decode(ReadOnlySpan<byte> encoded)
    {
        ParseAndValidate(
            encoded,
            verifyChecksum: true,
            out byte codeWidth,
            out bool hasNulls,
            out int rowCount,
            out int dictSize,
            out int bitmapOffset,
            out int codesOffset,
            out _);

        if (rowCount == 0)
        {
            return Array.Empty<string?>();
        }

        string[] dictionary = DecodeDictionaryEntries(encoded, HeaderSize, bitmapOffset, dictSize);
        string?[] result = new string?[rowCount];
        ReadOnlySpan<byte> bitmap = hasNulls
            ? encoded.Slice(bitmapOffset, (rowCount + 7) / 8)
            : ReadOnlySpan<byte>.Empty;
        ReadOnlySpan<byte> codes = encoded.Slice(codesOffset, rowCount * codeWidth);

        for (int i = 0; i < rowCount; i++)
        {
            if (hasNulls && (bitmap[i >> 3] & (1 << (i & 7))) == 0)
            {
                result[i] = null;
                continue;
            }

            int code = ReadCodeAt(codes, i, codeWidth);
            if ((uint)code >= (uint)dictSize)
            {
                throw new StrataStorageException(
                    "ST6624",
                    $"Invalid dictionary code {code} at row {i} (dictionary size {dictSize}).");
            }
            result[i] = dictionary[code];
        }

        return result;
    }

    public string?[] DecodeRange(ReadOnlySpan<byte> encoded, int startIndex, int count)
    {
        ParseAndValidate(
            encoded,
            verifyChecksum: true,
            out byte codeWidth,
            out bool hasNulls,
            out int rowCount,
            out int dictSize,
            out int bitmapOffset,
            out int codesOffset,
            out _);

        if (startIndex < 0 || count < 0 || (long)startIndex + count > rowCount)
        {
            throw new ArgumentOutOfRangeException(
                nameof(startIndex),
                $"Invalid slice range [{startIndex}, +{count}) for row count {rowCount}.");
        }

        if (count == 0)
        {
            return Array.Empty<string?>();
        }

        string[] dictionary = DecodeDictionaryEntries(encoded, HeaderSize, bitmapOffset, dictSize);
        string?[] result = new string?[count];
        ReadOnlySpan<byte> bitmap = hasNulls
            ? encoded.Slice(bitmapOffset, (rowCount + 7) / 8)
            : ReadOnlySpan<byte>.Empty;
        ReadOnlySpan<byte> codes = encoded.Slice(codesOffset, rowCount * codeWidth);

        for (int i = 0; i < count; i++)
        {
            int row = startIndex + i;
            if (hasNulls && (bitmap[row >> 3] & (1 << (row & 7))) == 0)
            {
                result[i] = null;
                continue;
            }

            int code = ReadCodeAt(codes, row, codeWidth);
            if ((uint)code >= (uint)dictSize)
            {
                throw new StrataStorageException(
                    "ST6624",
                    $"Invalid dictionary code {code} at row {row} (dictionary size {dictSize}).");
            }
            result[i] = dictionary[code];
        }

        return result;
    }

    public string? GetValueAt(ReadOnlySpan<byte> encoded, int rowIndex)
    {
        ParseAndValidate(
            encoded,
            verifyChecksum: true,
            out byte codeWidth,
            out bool hasNulls,
            out int rowCount,
            out int dictSize,
            out int bitmapOffset,
            out int codesOffset,
            out _);

        if (rowIndex < 0 || rowIndex >= rowCount)
        {
            throw new ArgumentOutOfRangeException(
                nameof(rowIndex),
                $"Row index {rowIndex} is out of bounds for row count {rowCount}.");
        }

        if (hasNulls && (encoded[bitmapOffset + (rowIndex >> 3)] & (1 << (rowIndex & 7))) == 0)
        {
            return null;
        }

        ReadOnlySpan<byte> codes = encoded.Slice(codesOffset, rowCount * codeWidth);
        int targetCode = ReadCodeAt(codes, rowIndex, codeWidth);
        if ((uint)targetCode >= (uint)dictSize)
        {
            throw new StrataStorageException(
                "ST6624",
                $"Invalid dictionary code {targetCode} at row {rowIndex} (dictionary size {dictSize}).");
        }

        int pos = HeaderSize;
        for (int id = 0; id < dictSize; id++)
        {
            uint lenU = ReadVarUInt32(encoded, ref pos, bitmapOffset);
            if (lenU > (uint)(bitmapOffset - pos))
            {
                throw new StrataStorageException("ST6623", "Truncated dictionary entry payload.");
            }
            int len = (int)lenU;
            if (id == targetCode)
            {
                return DecodeUtf8Strict(encoded.Slice(pos, len), id);
            }
            pos += len;
        }

        throw new StrataStorageException("ST6624", $"Dictionary code {targetCode} not found.");
    }

    public IReadOnlyList<string> ReadDictionary(ReadOnlySpan<byte> encoded)
    {
        ParseAndValidate(
            encoded,
            verifyChecksum: true,
            out _,
            out _,
            out _,
            out int dictSize,
            out int bitmapOffset,
            out _,
            out _);

        return DecodeDictionaryEntries(encoded, HeaderSize, bitmapOffset, dictSize);
    }

    public int[] FindMatchingIndices(ReadOnlySpan<byte> encoded, string? targetValue)
    {
        ParseAndValidate(
            encoded,
            verifyChecksum: true,
            out byte codeWidth,
            out bool hasNulls,
            out int rowCount,
            out int dictSize,
            out int bitmapOffset,
            out int codesOffset,
            out _);

        if (rowCount == 0)
        {
            return Array.Empty<int>();
        }

        ReadOnlySpan<byte> bitmap = hasNulls
            ? encoded.Slice(bitmapOffset, (rowCount + 7) / 8)
            : ReadOnlySpan<byte>.Empty;

        if (targetValue is null)
        {
            if (!hasNulls)
            {
                return Array.Empty<int>();
            }

            List<int> nullIndices = new();
            for (int i = 0; i < rowCount; i++)
            {
                if ((bitmap[i >> 3] & (1 << (i & 7))) == 0)
                {
                    nullIndices.Add(i);
                }
            }
            return nullIndices.ToArray();
        }

        byte[] targetUtf8 = StrictUtf8.GetBytes(targetValue);
        int targetCode = -1;
        int pos = HeaderSize;
        for (int id = 0; id < dictSize; id++)
        {
            uint lenU = ReadVarUInt32(encoded, ref pos, bitmapOffset);
            if (lenU > (uint)(bitmapOffset - pos))
            {
                throw new StrataStorageException("ST6623", "Truncated dictionary entry payload.");
            }
            int len = (int)lenU;
            ReadOnlySpan<byte> entryBytes = encoded.Slice(pos, len);
            if (targetCode < 0 && entryBytes.SequenceEqual(targetUtf8))
            {
                targetCode = id;
            }
            pos += len;
        }

        if (targetCode < 0)
        {
            return Array.Empty<int>();
        }

        ReadOnlySpan<byte> codes = encoded.Slice(codesOffset, rowCount * codeWidth);
        List<int> matches = new();
        for (int i = 0; i < rowCount; i++)
        {
            if (hasNulls && (bitmap[i >> 3] & (1 << (i & 7))) == 0)
            {
                continue;
            }
            int code = ReadCodeAt(codes, i, codeWidth);
            if ((uint)code >= (uint)dictSize)
            {
                throw new StrataStorageException(
                    "ST6624",
                    $"Invalid dictionary code {code} at row {i} (dictionary size {dictSize}).");
            }
            if (code == targetCode)
            {
                matches.Add(i);
            }
        }

        return matches.ToArray();
    }

    public DictionaryPageStats Inspect(ReadOnlySpan<byte> encoded)
    {
        ParseAndValidate(
            encoded,
            verifyChecksum: false,
            out byte codeWidth,
            out bool hasNulls,
            out int rowCount,
            out int dictSize,
            out int bitmapOffset,
            out int codesOffset,
            out bool checksumValid);

        int nullCount = 0;
        if (hasNulls && rowCount > 0)
        {
            ReadOnlySpan<byte> bitmap = encoded.Slice(bitmapOffset, (rowCount + 7) / 8);
            for (int i = 0; i < rowCount; i++)
            {
                if ((bitmap[i >> 3] & (1 << (i & 7))) == 0)
                {
                    nullCount++;
                }
            }
        }

        string[] dictionary = DecodeDictionaryEntries(encoded, HeaderSize, bitmapOffset, dictSize);
        int[] entryByteLengths = new int[dictSize];
        for (int i = 0; i < dictSize; i++)
        {
            entryByteLengths[i] = StrictUtf8.GetByteCount(dictionary[i]);
        }

        int estimatedRawBytes = 0;
        ReadOnlySpan<byte> codes = encoded.Slice(codesOffset, rowCount * codeWidth);
        ReadOnlySpan<byte> validBitmap = hasNulls
            ? encoded.Slice(bitmapOffset, (rowCount + 7) / 8)
            : ReadOnlySpan<byte>.Empty;

        for (int i = 0; i < rowCount; i++)
        {
            if (hasNulls && (validBitmap[i >> 3] & (1 << (i & 7))) == 0)
            {
                estimatedRawBytes += 1;
                continue;
            }
            int code = ReadCodeAt(codes, i, codeWidth);
            if ((uint)code >= (uint)dictSize)
            {
                throw new StrataStorageException(
                    "ST6624",
                    $"Invalid dictionary code {code} at row {i} (dictionary size {dictSize}).");
            }
            estimatedRawBytes += 4 + entryByteLengths[code];
        }

        double ratio = encoded.Length > 0 ? (double)Math.Max(1, estimatedRawBytes) / encoded.Length : 1.0;
        return new DictionaryPageStats(
            rowCount,
            dictSize,
            nullCount,
            codeWidth,
            encoded.Length,
            estimatedRawBytes,
            ratio,
            checksumValid);
    }

    public bool ShouldUseDictionary(IReadOnlyList<string?> values, double maxDistinctRatio = 0.5)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (maxDistinctRatio <= 0.0 || maxDistinctRatio > 1.0 || double.IsNaN(maxDistinctRatio))
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxDistinctRatio),
                "Max distinct ratio must be in (0.0, 1.0].");
        }

        if (values.Count < 4)
        {
            return false;
        }

        HashSet<string> distinct = new(StringComparer.Ordinal);
        int nonNullCount = 0;
        for (int i = 0; i < values.Count; i++)
        {
            string? v = values[i];
            if (v is not null)
            {
                nonNullCount++;
                distinct.Add(v);
            }
        }

        if (nonNullCount == 0)
        {
            return true;
        }

        if (distinct.Count > _maxDictionaryEntries)
        {
            return false;
        }

        return (double)distinct.Count / nonNullCount <= maxDistinctRatio;
    }

    private void ParseAndValidate(
        ReadOnlySpan<byte> encoded,
        bool verifyChecksum,
        out byte codeWidth,
        out bool hasNulls,
        out int rowCount,
        out int dictSize,
        out int bitmapOffset,
        out int codesOffset,
        out bool checksumValid)
    {
        if (encoded.Length < HeaderSize + TrailerSize)
        {
            throw new StrataStorageException("ST6622", "Dictionary-encoded page buffer is truncated.");
        }

        if (!encoded[..4].SequenceEqual(Magic))
        {
            throw new StrataStorageException("ST6622", "Invalid dictionary page magic header.");
        }

        if (encoded[4] != FormatVersion)
        {
            throw new StrataStorageException("ST6622", $"Unsupported dictionary page version {encoded[4]}.");
        }

        codeWidth = encoded[5];
        if (codeWidth != 1 && codeWidth != 2 && codeWidth != 4)
        {
            throw new StrataStorageException("ST6622", $"Invalid dictionary code width {codeWidth}.");
        }

        byte flags = encoded[6];
        if (flags != 0x00 && flags != FlagHasNulls)
        {
            throw new StrataStorageException("ST6622", $"Invalid dictionary page flags 0x{flags:X2}.");
        }
        hasNulls = flags == FlagHasNulls;

        rowCount = BinaryPrimitives.ReadInt32LittleEndian(encoded.Slice(7, 4));
        dictSize = BinaryPrimitives.ReadInt32LittleEndian(encoded.Slice(11, 4));

        if (rowCount < 0 || dictSize < 0 || dictSize > _maxDictionaryEntries)
        {
            throw new StrataStorageException(
                "ST6622",
                $"Invalid dictionary header counts (rows={rowCount}, dict={dictSize}).");
        }

        byte minWidth = SelectCodeWidth(dictSize);
        if (codeWidth < minWidth)
        {
            throw new StrataStorageException(
                "ST6622",
                $"Code width {codeWidth} is too narrow for dictionary size {dictSize}.");
        }

        int bitmapBytes = hasNulls ? (rowCount + 7) / 8 : 0;
        long codesBytesLong = (long)rowCount * codeWidth;
        long suffixLong = bitmapBytes + codesBytesLong + TrailerSize;
        if (suffixLong > encoded.Length - HeaderSize)
        {
            throw new StrataStorageException("ST6622", "Dictionary page payload truncated before footer.");
        }

        int trailerOffset = encoded.Length - TrailerSize;
        uint storedChecksum = BinaryPrimitives.ReadUInt32LittleEndian(encoded.Slice(trailerOffset, 4));
        uint computedChecksum = ComputeFnv1a32(encoded[..trailerOffset]);
        checksumValid = storedChecksum == computedChecksum;
        if (verifyChecksum && !checksumValid)
        {
            throw new StrataStorageException(
                "ST6625",
                $"Dictionary page FNV-1a checksum mismatch (expected 0x{storedChecksum:X8}, got 0x{computedChecksum:X8}).");
        }

        codesOffset = trailerOffset - (int)codesBytesLong;
        bitmapOffset = codesOffset - bitmapBytes;
    }

    private static string[] DecodeDictionaryEntries(
        ReadOnlySpan<byte> encoded,
        int startPos,
        int endLimit,
        int dictSize)
    {
        string[] entries = new string[dictSize];
        int pos = startPos;
        for (int i = 0; i < dictSize; i++)
        {
            uint lenU = ReadVarUInt32(encoded, ref pos, endLimit);
            if (lenU > (uint)(endLimit - pos))
            {
                throw new StrataStorageException("ST6623", $"Dictionary entry {i} length ({lenU}) exceeds table bounds.");
            }
            int len = (int)lenU;
            entries[i] = DecodeUtf8Strict(encoded.Slice(pos, len), i);
            pos += len;
        }

        if (pos != endLimit)
        {
            throw new StrataStorageException(
                "ST6623",
                $"Dictionary section length mismatch ({endLimit - pos} unconsumed bytes).");
        }

        return entries;
    }

    private static string DecodeUtf8Strict(ReadOnlySpan<byte> bytes, int entryIndex)
    {
        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException ex)
        {
            throw new StrataStorageException(
                "ST6623",
                $"Invalid UTF-8 bytes in dictionary entry {entryIndex}: {ex.Message}");
        }
    }

    private static byte SelectCodeWidth(int dictSize)
    {
        if (dictSize <= 256)
        {
            return 1;
        }
        if (dictSize <= 65536)
        {
            return 2;
        }
        return 4;
    }

    private static void WriteCodeArray(Span<byte> dest, int[] codes, byte codeWidth)
    {
        if (codeWidth == 1)
        {
            for (int i = 0; i < codes.Length; i++)
            {
                dest[i] = (byte)codes[i];
            }
        }
        else if (codeWidth == 2)
        {
            for (int i = 0; i < codes.Length; i++)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(dest.Slice(i * 2, 2), (ushort)codes[i]);
            }
        }
        else
        {
            for (int i = 0; i < codes.Length; i++)
            {
                BinaryPrimitives.WriteInt32LittleEndian(dest.Slice(i * 4, 4), codes[i]);
            }
        }
    }

    private static int ReadCodeAt(ReadOnlySpan<byte> codes, int index, byte codeWidth)
    {
        return codeWidth switch
        {
            1 => codes[index],
            2 => BinaryPrimitives.ReadUInt16LittleEndian(codes.Slice(index * 2, 2)),
            4 => BinaryPrimitives.ReadInt32LittleEndian(codes.Slice(index * 4, 4)),
            _ => throw new StrataStorageException("ST6622", $"Unsupported code width {codeWidth}.")
        };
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

    private static uint ReadVarUInt32(ReadOnlySpan<byte> data, ref int pos, int limit)
    {
        uint result = 0;
        int shift = 0;
        for (int i = 0; i < 5; i++)
        {
            if (pos >= limit)
            {
                throw new StrataStorageException("ST6623", "Truncated varint in dictionary table.");
            }
            byte b = data[pos++];
            if (i == 4 && (b > 0x0F || (b & 0x80) != 0))
            {
                throw new StrataStorageException("ST6623", "Malformed varint in dictionary table.");
            }
            result |= (uint)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return result;
            }
            shift += 7;
        }
        throw new StrataStorageException("ST6623", "Overlong varint in dictionary table.");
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
