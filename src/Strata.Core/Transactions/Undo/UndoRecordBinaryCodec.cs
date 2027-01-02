using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace Strata.Core.Transactions.Undo;

public enum UndoRecordKind : byte
{
    Insert = 1,
    Update = 2,
    Delete = 3,
    DeleteMark = 4,
    RollbackMarker = 5
}

public readonly record struct UndoColumnDelta(int ColumnIndex, bool IsNull, byte[] OldValue);

public sealed record UndoRecord(
    UndoRecordKind Kind,
    long TxId,
    long RowId,
    int TableId,
    int PrevPageId,
    int PrevOffset,
    IReadOnlyList<UndoColumnDelta> Columns);

public sealed class UndoRecordBinaryCodec
{
    private const byte RecordMagic = 0x55;
    private const byte CodecVersion = 1;
    private const int HeaderPrefixSize = 6;
    private const int ChecksumSize = 4;

    public int EstimateEncodedSize(UndoRecord record)
    {
        ValidateRecord(record);
        int bodySize = GetVarUIntSize((ulong)record.TxId)
            + GetVarUIntSize((ulong)record.RowId)
            + GetVarUIntSize((ulong)record.TableId)
            + GetVarUIntSize(EncodeZigZag(record.PrevPageId))
            + GetVarUIntSize(EncodeZigZag(record.PrevOffset))
            + GetVarUIntSize((ulong)record.Columns.Count);

        for (int i = 0; i < record.Columns.Count; i++)
        {
            UndoColumnDelta delta = record.Columns[i];
            bodySize += GetVarUIntSize((ulong)delta.ColumnIndex) + 1;
            if (!delta.IsNull)
            {
                bodySize += GetVarUIntSize((ulong)delta.OldValue.Length) + delta.OldValue.Length;
            }
        }

        return HeaderPrefixSize + bodySize + ChecksumSize;
    }

    public byte[] Encode(UndoRecord record)
    {
        int size = EstimateEncodedSize(record);
        byte[] buffer = new byte[size];
        EncodeInto(record, buffer);
        return buffer;
    }

    public int EncodeInto(UndoRecord record, Span<byte> destination)
    {
        int totalSize = EstimateEncodedSize(record);
        if (destination.Length < totalSize)
        {
            throw new ArgumentException($"Destination span too small (need {totalSize} bytes, have {destination.Length}).", nameof(destination));
        }

        int bodyLength = totalSize - HeaderPrefixSize - ChecksumSize;
        destination[0] = RecordMagic;
        destination[1] = CodecVersion;
        destination[2] = (byte)record.Kind;
        destination[3] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(destination[4..6], checked((ushort)bodyLength));

        int offset = HeaderPrefixSize;
        offset += WriteVarUInt(destination[offset..], (ulong)record.TxId);
        offset += WriteVarUInt(destination[offset..], (ulong)record.RowId);
        offset += WriteVarUInt(destination[offset..], (ulong)record.TableId);
        offset += WriteVarUInt(destination[offset..], EncodeZigZag(record.PrevPageId));
        offset += WriteVarUInt(destination[offset..], EncodeZigZag(record.PrevOffset));
        offset += WriteVarUInt(destination[offset..], (ulong)record.Columns.Count);

        for (int i = 0; i < record.Columns.Count; i++)
        {
            UndoColumnDelta col = record.Columns[i];
            offset += WriteVarUInt(destination[offset..], (ulong)col.ColumnIndex);
            destination[offset++] = col.IsNull ? (byte)1 : (byte)0;
            if (!col.IsNull)
            {
                offset += WriteVarUInt(destination[offset..], (ulong)col.OldValue.Length);
                col.OldValue.AsSpan().CopyTo(destination.Slice(offset, col.OldValue.Length));
                offset += col.OldValue.Length;
            }
        }

        uint crc = ComputeCrc32(destination[..offset]);
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(offset, ChecksumSize), crc);
        return offset + ChecksumSize;
    }

    public UndoRecord Decode(ReadOnlySpan<byte> source)
    {
        if (!TryDecodeInternal(source, out UndoRecord? record, out _, out string? error))
        {
            throw new InvalidDataException(error ?? "Failed to decode undo record.");
        }

        return record!;
    }

    public bool TryDecode(ReadOnlySpan<byte> source, out UndoRecord? record, out int bytesConsumed)
    {
        return TryDecodeInternal(source, out record, out bytesConsumed, out _);
    }

    public IReadOnlyList<UndoRecord> DecodeChain(ReadOnlySpan<byte> buffer)
    {
        var records = new List<UndoRecord>();
        int offset = 0;
        while (offset < buffer.Length)
        {
            if (!TryDecodeInternal(buffer[offset..], out UndoRecord? record, out int consumed, out string? error))
            {
                throw new InvalidDataException($"Corrupt undo chain at offset {offset}: {error}");
            }

            records.Add(record!);
            offset += consumed;
        }

        return records;
    }

    private static bool TryDecodeInternal(ReadOnlySpan<byte> source, out UndoRecord? record, out int bytesConsumed, out string? error)
    {
        record = null;
        bytesConsumed = 0;
        error = null;

        if (source.Length < HeaderPrefixSize + ChecksumSize)
        {
            error = "Buffer is too short for an undo record header.";
            return false;
        }

        if (source[0] != RecordMagic)
        {
            error = $"Invalid undo record magic byte: 0x{source[0]:X2}.";
            return false;
        }

        if (source[1] != CodecVersion)
        {
            error = $"Unsupported undo record codec version: {source[1]}.";
            return false;
        }

        UndoRecordKind kind = (UndoRecordKind)source[2];
        if (!Enum.IsDefined(kind))
        {
            error = $"Unknown undo record kind: {source[2]}.";
            return false;
        }

        int bodyLength = BinaryPrimitives.ReadUInt16LittleEndian(source[4..6]);
        int frameLength = HeaderPrefixSize + bodyLength + ChecksumSize;
        if (source.Length < frameLength)
        {
            error = $"Truncated undo record frame (expected {frameLength} bytes, have {source.Length}).";
            return false;
        }

        int crcOffset = HeaderPrefixSize + bodyLength;
        uint expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(crcOffset, ChecksumSize));
        uint actualCrc = ComputeCrc32(source[..crcOffset]);
        if (expectedCrc != actualCrc)
        {
            error = $"Undo record checksum mismatch (expected 0x{expectedCrc:X8}, actual 0x{actualCrc:X8}).";
            return false;
        }

        ReadOnlySpan<byte> body = source.Slice(HeaderPrefixSize, bodyLength);
        int pos = 0;
        if (!TryReadVarUInt(body, ref pos, out ulong txId) ||
            !TryReadVarUInt(body, ref pos, out ulong rowId) ||
            !TryReadVarUInt(body, ref pos, out ulong tableId) ||
            !TryReadVarUInt(body, ref pos, out ulong encodedPrevPage) ||
            !TryReadVarUInt(body, ref pos, out ulong encodedPrevOffset) ||
            !TryReadVarUInt(body, ref pos, out ulong colCount))
        {
            error = "Malformed varint in undo record body.";
            return false;
        }

        var columns = new List<UndoColumnDelta>(checked((int)colCount));
        for (ulong i = 0; i < colCount; i++)
        {
            if (!TryReadVarUInt(body, ref pos, out ulong colIndex) || pos >= body.Length)
            {
                error = "Truncated column delta entry.";
                return false;
            }

            bool isNull = body[pos++] != 0;
            byte[] valueBytes = Array.Empty<byte>();
            if (!isNull)
            {
                if (!TryReadVarUInt(body, ref pos, out ulong valLen) || pos + (int)valLen > body.Length)
                {
                    error = "Truncated column delta payload.";
                    return false;
                }

                valueBytes = body.Slice(pos, (int)valLen).ToArray();
                pos += (int)valLen;
            }

            columns.Add(new UndoColumnDelta(checked((int)colIndex), isNull, valueBytes));
        }

        if (pos != body.Length)
        {
            error = "Unexpected trailing bytes inside undo record body.";
            return false;
        }

        record = new UndoRecord(
            kind,
            checked((long)txId),
            checked((long)rowId),
            checked((int)tableId),
            DecodeZigZag(encodedPrevPage),
            DecodeZigZag(encodedPrevOffset),
            columns);
        bytesConsumed = frameLength;
        return true;
    }

    private static void ValidateRecord(UndoRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(record.Columns);
        if (!Enum.IsDefined(record.Kind))
        {
            throw new ArgumentOutOfRangeException(nameof(record), $"Invalid undo record kind: {record.Kind}.");
        }

        if (record.TxId <= 0 || record.RowId < 0 || record.TableId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(record), "TxId must be positive and RowId/TableId must be non-negative.");
        }

        for (int i = 0; i < record.Columns.Count; i++)
        {
            UndoColumnDelta delta = record.Columns[i];
            if (delta.ColumnIndex < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(record), "Column index must be non-negative.");
            }

            if (!delta.IsNull && delta.OldValue is null)
            {
                throw new ArgumentException("Non-null column delta must provide an OldValue array.", nameof(record));
            }
        }
    }

    private static ulong EncodeZigZag(int value) => (ulong)((value << 1) ^ (value >> 31));

    private static int DecodeZigZag(ulong value) => (int)(value >> 1) ^ -(int)(value & 1UL);

    private static int GetVarUIntSize(ulong value)
    {
        int size = 1;
        while (value >= 0x80)
        {
            value >>= 7;
            size++;
        }

        return size;
    }

    private static int WriteVarUInt(Span<byte> dest, ulong value)
    {
        int written = 0;
        while (value >= 0x80)
        {
            dest[written++] = (byte)((value & 0x7F) | 0x80);
            value >>= 7;
        }

        dest[written++] = (byte)value;
        return written;
    }

    private static bool TryReadVarUInt(ReadOnlySpan<byte> src, ref int pos, out ulong value)
    {
        value = 0;
        int shift = 0;
        while (pos < src.Length && shift <= 63)
        {
            byte b = src[pos++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return true;
            }

            shift += 7;
        }

        return false;
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        for (int i = 0; i < data.Length; i++)
        {
            crc ^= data[i];
            for (int bit = 0; bit < 8; bit++)
            {
                uint mask = (uint)-(int)(crc & 1u);
                crc = (crc >> 1) ^ (0xEDB88320u & mask);
            }
        }

        return ~crc;
    }
}
