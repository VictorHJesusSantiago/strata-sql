using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace Strata.Core.Columnar.Blocks;

public sealed class ColumnChunkReader
{
    public ColumnSegmentHeader ReadHeader(ReadOnlySpan<byte> segmentBytes)
    {
        if (segmentBytes.Length < ColumnSegmentWriter.HeaderSize)
        {
            throw new InvalidDataException($"Segment buffer too small: {segmentBytes.Length} bytes.");
        }

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(segmentBytes.Slice(0, 4));
        if (magic != ColumnSegmentWriter.MagicBytes)
        {
            throw new InvalidDataException($"Invalid segment magic: 0x{magic:X8}.");
        }

        byte version = segmentBytes[4];
        if (version != ColumnSegmentWriter.FormatVersion)
        {
            throw new InvalidDataException($"Unsupported segment version: {version}.");
        }

        var valueType = (ColumnValueType)segmentBytes[5];
        if (!Enum.IsDefined(valueType))
        {
            throw new InvalidDataException($"Unknown column value type: {segmentBytes[5]}.");
        }

        var encoding = (ColumnEncodingKind)segmentBytes[6];
        if (!Enum.IsDefined(encoding))
        {
            throw new InvalidDataException($"Unknown column encoding: {segmentBytes[6]}.");
        }

        int columnId = BinaryPrimitives.ReadInt32LittleEndian(segmentBytes.Slice(8, 4));
        int rowCount = BinaryPrimitives.ReadInt32LittleEndian(segmentBytes.Slice(12, 4));
        int nullCount = BinaryPrimitives.ReadInt32LittleEndian(segmentBytes.Slice(16, 4));
        int bitmapLength = BinaryPrimitives.ReadInt32LittleEndian(segmentBytes.Slice(20, 4));
        int payloadLength = BinaryPrimitives.ReadInt32LittleEndian(segmentBytes.Slice(24, 4));
        uint crc = BinaryPrimitives.ReadUInt32LittleEndian(segmentBytes.Slice(28, 4));

        if (columnId < 0 || rowCount < 0 || rowCount > ColumnSegmentWriter.MaxRowCount)
        {
            throw new InvalidDataException("Segment header contains invalid column or row bounds.");
        }

        if (nullCount < 0 || nullCount > rowCount)
        {
            throw new InvalidDataException("Segment header contains invalid null count.");
        }

        int expectedBitmapLength = ColumnSegmentWriter.ComputeBitmapLength(rowCount);
        if (bitmapLength != expectedBitmapLength)
        {
            throw new InvalidDataException($"Bitmap length mismatch: expected {expectedBitmapLength}, found {bitmapLength}.");
        }

        if (payloadLength < 0)
        {
            throw new InvalidDataException("Segment payload length cannot be negative.");
        }

        long expectedTotal = (long)ColumnSegmentWriter.HeaderSize + bitmapLength + payloadLength;
        if (segmentBytes.Length < expectedTotal)
        {
            throw new InvalidDataException($"Truncated segment: expected {expectedTotal} bytes, found {segmentBytes.Length}.");
        }

        return new ColumnSegmentHeader(magic, version, valueType, encoding, columnId, rowCount, nullCount, bitmapLength, payloadLength, crc);
    }

    public bool[] ReadNullMask(ReadOnlySpan<byte> segmentBytes)
    {
        ColumnSegmentHeader header = ValidateAndSlice(segmentBytes, out ReadOnlySpan<byte> bitmap, out _);
        bool[] mask = new bool[header.RowCount];
        for (int i = 0; i < header.RowCount; i++)
        {
            mask[i] = IsNullBitSet(bitmap, i);
        }

        return mask;
    }

    public int?[] ReadInt32Chunk(ReadOnlySpan<byte> segmentBytes)
    {
        ColumnSegmentHeader header = ValidateAndSlice(segmentBytes, out ReadOnlySpan<byte> bitmap, out ReadOnlySpan<byte> payload);
        EnsureValueType(header, ColumnValueType.Int32);
        EnsureFixedPayloadLength(header, payload, sizeof(int));

        int?[] result = new int?[header.RowCount];
        int offset = 0;
        for (int i = 0; i < header.RowCount; i++)
        {
            if (IsNullBitSet(bitmap, i))
            {
                result[i] = null;
                continue;
            }

            result[i] = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(offset, sizeof(int)));
            offset += sizeof(int);
        }

        return result;
    }

    public long?[] ReadInt64Chunk(ReadOnlySpan<byte> segmentBytes)
    {
        ColumnSegmentHeader header = ValidateAndSlice(segmentBytes, out ReadOnlySpan<byte> bitmap, out ReadOnlySpan<byte> payload);
        EnsureValueType(header, ColumnValueType.Int64);
        EnsureFixedPayloadLength(header, payload, sizeof(long));

        long?[] result = new long?[header.RowCount];
        int offset = 0;
        for (int i = 0; i < header.RowCount; i++)
        {
            if (IsNullBitSet(bitmap, i))
            {
                result[i] = null;
                continue;
            }

            result[i] = BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(offset, sizeof(long)));
            offset += sizeof(long);
        }

        return result;
    }

    public double?[] ReadDoubleChunk(ReadOnlySpan<byte> segmentBytes)
    {
        ColumnSegmentHeader header = ValidateAndSlice(segmentBytes, out ReadOnlySpan<byte> bitmap, out ReadOnlySpan<byte> payload);
        EnsureValueType(header, ColumnValueType.Float64);
        EnsureFixedPayloadLength(header, payload, sizeof(double));

        double?[] result = new double?[header.RowCount];
        int offset = 0;
        for (int i = 0; i < header.RowCount; i++)
        {
            if (IsNullBitSet(bitmap, i))
            {
                result[i] = null;
                continue;
            }

            result[i] = BinaryPrimitives.ReadDoubleLittleEndian(payload.Slice(offset, sizeof(double)));
            offset += sizeof(double);
        }

        return result;
    }

    public string?[] ReadStringChunk(ReadOnlySpan<byte> segmentBytes)
    {
        ColumnSegmentHeader header = ValidateAndSlice(segmentBytes, out ReadOnlySpan<byte> bitmap, out ReadOnlySpan<byte> payload);
        EnsureValueType(header, ColumnValueType.Utf8String);

        string?[] result = new string?[header.RowCount];
        int offset = 0;
        for (int i = 0; i < header.RowCount; i++)
        {
            if (IsNullBitSet(bitmap, i))
            {
                result[i] = null;
                continue;
            }

            if (offset + sizeof(int) > payload.Length)
            {
                throw new InvalidDataException($"Truncated string length prefix at row {i}.");
            }

            int byteLength = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(offset, sizeof(int)));
            offset += sizeof(int);
            if (byteLength < 0 || offset + byteLength > payload.Length)
            {
                throw new InvalidDataException($"Invalid string byte length {byteLength} at row {i}.");
            }

            result[i] = Encoding.UTF8.GetString(payload.Slice(offset, byteLength));
            offset += byteLength;
        }

        if (offset != payload.Length)
        {
            throw new InvalidDataException($"Trailing unexpected bytes in string segment: {payload.Length - offset}.");
        }

        return result;
    }

    public int?[] ReadInt32AtPositions(ReadOnlySpan<byte> segmentBytes, ReadOnlySpan<int> positions)
    {
        int?[] all = ReadInt32Chunk(segmentBytes);
        return GatherAtPositions(all, positions);
    }

    public long?[] ReadInt64AtPositions(ReadOnlySpan<byte> segmentBytes, ReadOnlySpan<int> positions)
    {
        long?[] all = ReadInt64Chunk(segmentBytes);
        return GatherAtPositions(all, positions);
    }

    public double?[] ReadDoubleAtPositions(ReadOnlySpan<byte> segmentBytes, ReadOnlySpan<int> positions)
    {
        double?[] all = ReadDoubleChunk(segmentBytes);
        return GatherAtPositions(all, positions);
    }

    public string?[] ReadStringAtPositions(ReadOnlySpan<byte> segmentBytes, ReadOnlySpan<int> positions)
    {
        string?[] all = ReadStringChunk(segmentBytes);
        return GatherAtPositions(all, positions);
    }

    private ColumnSegmentHeader ValidateAndSlice(
        ReadOnlySpan<byte> segmentBytes,
        out ReadOnlySpan<byte> bitmap,
        out ReadOnlySpan<byte> payload)
    {
        ColumnSegmentHeader header = ReadHeader(segmentBytes);
        bitmap = segmentBytes.Slice(ColumnSegmentWriter.HeaderSize, header.BitmapLength);
        payload = segmentBytes.Slice(ColumnSegmentWriter.HeaderSize + header.BitmapLength, header.PayloadLength);

        uint computedCrc = ColumnSegmentWriter.ComputeCrc32(bitmap, payload);
        if (computedCrc != header.PayloadCrc32)
        {
            throw new InvalidDataException($"CRC32 mismatch: expected 0x{header.PayloadCrc32:X8}, computed 0x{computedCrc:X8}.");
        }

        return header;
    }

    private static T[] GatherAtPositions<T>(T[] values, ReadOnlySpan<int> positions)
    {
        T[] output = new T[positions.Length];
        for (int i = 0; i < positions.Length; i++)
        {
            int pos = positions[i];
            if (pos < 0 || pos >= values.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(positions), $"Row position {pos} is out of bounds [0, {values.Length}).");
            }

            output[i] = values[pos];
        }

        return output;
    }

    private static void EnsureValueType(ColumnSegmentHeader header, ColumnValueType expected)
    {
        if (header.ValueType != expected)
        {
            throw new InvalidDataException($"Column value type mismatch: expected {expected}, found {header.ValueType}.");
        }
    }

    private static void EnsureFixedPayloadLength(ColumnSegmentHeader header, ReadOnlySpan<byte> payload, int elementSize)
    {
        int expectedBytes = checked((header.RowCount - header.NullCount) * elementSize);
        if (payload.Length != expectedBytes)
        {
            throw new InvalidDataException($"Payload length mismatch: expected {expectedBytes}, found {payload.Length}.");
        }
    }

    private static bool IsNullBitSet(ReadOnlySpan<byte> bitmap, int rowIndex)
    {
        return (bitmap[rowIndex >> 3] & (1 << (rowIndex & 7))) != 0;
    }
}
