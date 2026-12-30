using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace Strata.Core.Columnar.Blocks;

public enum ColumnValueType : byte
{
    Int32 = 1,
    Int64 = 2,
    Float64 = 3,
    Utf8String = 4
}

public enum ColumnEncodingKind : byte
{
    PlainFixed = 1,
    LengthPrefixedUtf8 = 2
}

public sealed record ColumnSegmentHeader(
    uint Magic,
    byte Version,
    ColumnValueType ValueType,
    ColumnEncodingKind Encoding,
    int ColumnId,
    int RowCount,
    int NullCount,
    int BitmapLength,
    int PayloadLength,
    uint PayloadCrc32);

public sealed record ColumnSegmentStats(
    bool HasNonNullValues,
    long? MinInt64,
    long? MaxInt64,
    double? MinDouble,
    double? MaxDouble,
    string? MinString,
    string? MaxString);

public sealed record ColumnSegmentArtifact(
    ColumnSegmentHeader Header,
    ColumnSegmentStats Stats,
    byte[] Data);

public sealed class ColumnSegmentWriter
{
    public const uint MagicBytes = 0x31424353u; // "SCB1" little-endian
    public const byte FormatVersion = 1;
    public const int HeaderSize = 32;
    public const int MaxRowCount = 1_048_576;
    public const int MaxStringByteLength = 16_777_216;

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    public ColumnSegmentArtifact WriteInt32Segment(int columnId, IReadOnlyList<int?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        ValidateCommonInputs(columnId, values.Count);

        byte[] bitmap = BuildNullBitmap(values.Count, i => !values[i].HasValue, out int nullCount);
        int nonNullCount = values.Count - nullCount;
        byte[] payload = new byte[nonNullCount * sizeof(int)];
        int offset = 0;
        long? min = null;
        long? max = null;

        for (int i = 0; i < values.Count; i++)
        {
            if (!values[i].HasValue)
            {
                continue;
            }

            int v = values[i]!.Value;
            BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(offset, sizeof(int)), v);
            offset += sizeof(int);

            long lv = v;
            if (!min.HasValue || lv < min.Value) min = lv;
            if (!max.HasValue || lv > max.Value) max = lv;
        }

        var stats = new ColumnSegmentStats(nonNullCount > 0, min, max, null, null, null, null);
        return FinalizeArtifact(columnId, ColumnValueType.Int32, ColumnEncodingKind.PlainFixed, values.Count, nullCount, bitmap, payload, stats);
    }

    public ColumnSegmentArtifact WriteInt64Segment(int columnId, IReadOnlyList<long?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        ValidateCommonInputs(columnId, values.Count);

        byte[] bitmap = BuildNullBitmap(values.Count, i => !values[i].HasValue, out int nullCount);
        int nonNullCount = values.Count - nullCount;
        byte[] payload = new byte[nonNullCount * sizeof(long)];
        int offset = 0;
        long? min = null;
        long? max = null;

        for (int i = 0; i < values.Count; i++)
        {
            if (!values[i].HasValue)
            {
                continue;
            }

            long v = values[i]!.Value;
            BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(offset, sizeof(long)), v);
            offset += sizeof(long);

            if (!min.HasValue || v < min.Value) min = v;
            if (!max.HasValue || v > max.Value) max = v;
        }

        var stats = new ColumnSegmentStats(nonNullCount > 0, min, max, null, null, null, null);
        return FinalizeArtifact(columnId, ColumnValueType.Int64, ColumnEncodingKind.PlainFixed, values.Count, nullCount, bitmap, payload, stats);
    }

    public ColumnSegmentArtifact WriteDoubleSegment(int columnId, IReadOnlyList<double?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        ValidateCommonInputs(columnId, values.Count);

        byte[] bitmap = BuildNullBitmap(values.Count, i => !values[i].HasValue, out int nullCount);
        int nonNullCount = values.Count - nullCount;
        byte[] payload = new byte[nonNullCount * sizeof(double)];
        int offset = 0;
        double? min = null;
        double? max = null;

        for (int i = 0; i < values.Count; i++)
        {
            if (!values[i].HasValue)
            {
                continue;
            }

            double v = values[i]!.Value;
            BinaryPrimitives.WriteDoubleLittleEndian(payload.AsSpan(offset, sizeof(double)), v);
            offset += sizeof(double);

            if (!double.IsNaN(v))
            {
                if (!min.HasValue || v < min.Value) min = v;
                if (!max.HasValue || v > max.Value) max = v;
            }
        }

        var stats = new ColumnSegmentStats(nonNullCount > 0, null, null, min, max, null, null);
        return FinalizeArtifact(columnId, ColumnValueType.Float64, ColumnEncodingKind.PlainFixed, values.Count, nullCount, bitmap, payload, stats);
    }

    public ColumnSegmentArtifact WriteStringSegment(int columnId, IReadOnlyList<string?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        ValidateCommonInputs(columnId, values.Count);

        byte[] bitmap = BuildNullBitmap(values.Count, i => values[i] is null, out int nullCount);
        int nonNullCount = values.Count - nullCount;
        int totalPayloadBytes = 0;
        var encodedStrings = new List<byte[]>(nonNullCount);
        string? min = null;
        string? max = null;

        for (int i = 0; i < values.Count; i++)
        {
            string? value = values[i];
            if (value is null)
            {
                continue;
            }

            byte[] utf8 = Encoding.UTF8.GetBytes(value);
            if (utf8.Length > MaxStringByteLength)
            {
                throw new ArgumentOutOfRangeException(nameof(values), $"String at row {i} exceeds max byte length {MaxStringByteLength}.");
            }

            encodedStrings.Add(utf8);
            totalPayloadBytes = checked(totalPayloadBytes + sizeof(int) + utf8.Length);

            if (min is null || string.CompareOrdinal(value, min) < 0) min = value;
            if (max is null || string.CompareOrdinal(value, max) > 0) max = value;
        }

        byte[] payload = new byte[totalPayloadBytes];
        int offset = 0;
        foreach (byte[] utf8 in encodedStrings)
        {
            BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(offset, sizeof(int)), utf8.Length);
            offset += sizeof(int);
            utf8.CopyTo(payload.AsSpan(offset));
            offset += utf8.Length;
        }

        var stats = new ColumnSegmentStats(nonNullCount > 0, null, null, null, null, min, max);
        return FinalizeArtifact(columnId, ColumnValueType.Utf8String, ColumnEncodingKind.LengthPrefixedUtf8, values.Count, nullCount, bitmap, payload, stats);
    }

    public static int ComputeBitmapLength(int rowCount)
    {
        return rowCount <= 0 ? 0 : (rowCount + 7) >> 3;
    }

    public static uint ComputeCrc32(ReadOnlySpan<byte> bitmap, ReadOnlySpan<byte> payload)
    {
        uint crc = 0xFFFFFFFFu;
        crc = UpdateCrc32(crc, bitmap);
        crc = UpdateCrc32(crc, payload);
        return ~crc;
    }

    private static ColumnSegmentArtifact FinalizeArtifact(
        int columnId,
        ColumnValueType valueType,
        ColumnEncodingKind encoding,
        int rowCount,
        int nullCount,
        byte[] bitmap,
        byte[] payload,
        ColumnSegmentStats stats)
    {
        uint crc = ComputeCrc32(bitmap, payload);
        var header = new ColumnSegmentHeader(
            MagicBytes,
            FormatVersion,
            valueType,
            encoding,
            columnId,
            rowCount,
            nullCount,
            bitmap.Length,
            payload.Length,
            crc);

        byte[] buffer = new byte[HeaderSize + bitmap.Length + payload.Length];
        Span<byte> span = buffer.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(0, 4), header.Magic);
        span[4] = header.Version;
        span[5] = (byte)header.ValueType;
        span[6] = (byte)header.Encoding;
        span[7] = 0;
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(8, 4), header.ColumnId);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(12, 4), header.RowCount);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(16, 4), header.NullCount);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(20, 4), header.BitmapLength);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(24, 4), header.PayloadLength);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(28, 4), header.PayloadCrc32);

        bitmap.CopyTo(span.Slice(HeaderSize, bitmap.Length));
        payload.CopyTo(span.Slice(HeaderSize + bitmap.Length, payload.Length));

        return new ColumnSegmentArtifact(header, stats, buffer);
    }

    private static void ValidateCommonInputs(int columnId, int rowCount)
    {
        if (columnId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(columnId), "Column ID must be non-negative.");
        }

        if (rowCount > MaxRowCount)
        {
            throw new ArgumentOutOfRangeException(nameof(rowCount), $"Row count {rowCount} exceeds limit {MaxRowCount}.");
        }
    }

    private static byte[] BuildNullBitmap(int rowCount, Func<int, bool> isNull, out int nullCount)
    {
        byte[] bitmap = new byte[ComputeBitmapLength(rowCount)];
        nullCount = 0;
        for (int i = 0; i < rowCount; i++)
        {
            if (isNull(i))
            {
                bitmap[i >> 3] |= (byte)(1 << (i & 7));
                nullCount++;
            }
        }

        return bitmap;
    }

    private static uint UpdateCrc32(uint crc, ReadOnlySpan<byte> data)
    {
        for (int i = 0; i < data.Length; i++)
        {
            uint index = (crc ^ data[i]) & 0xFFu;
            crc = (crc >> 8) ^ Crc32Table[index];
        }

        return crc;
    }

    private static uint[] BuildCrc32Table()
    {
        const uint polynomial = 0xEDB88320u;
        uint[] table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            uint c = i;
            for (int bit = 0; bit < 8; bit++)
            {
                c = (c & 1u) != 0 ? (polynomial ^ (c >> 1)) : (c >> 1);
            }

            table[i] = c;
        }

        return table;
    }
}
