using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace Strata.Core.Distributed.Wire;

public enum PgFormatCode : short
{
    Text = 0,
    Binary = 1
}

public sealed record PgColumnDescriptor(
    string Name,
    int TableOid,
    short ColumnAttributeNumber,
    int DataTypeOid,
    short DataTypeSize,
    int TypeModifier,
    PgFormatCode FormatCode = PgFormatCode.Text);

public sealed class RowDescriptionSerializer
{
    public const byte RowDescriptionMessageType = (byte)'T';
    public const byte DataRowMessageType = (byte)'D';
    public const int BoolOid = 16;
    public const int ByteaOid = 17;
    public const int Int8Oid = 20;
    public const int Int4Oid = 23;
    public const int TextOid = 25;
    public const int Float8Oid = 701;
    public const int TimestampTzOid = 1184;
    public const int NumericOid = 1700;

    private const int ColumnFixedTrailerSize = 18;

    public bool ValidateColumnDescriptors(IReadOnlyList<PgColumnDescriptor> columns, out string? error)
    {
        ArgumentNullException.ThrowIfNull(columns);
        error = null;

        if (columns.Count > short.MaxValue)
        {
            error = $"Column count {columns.Count} exceeds PostgreSQL wire limit {short.MaxValue}.";
            return false;
        }

        for (int i = 0; i < columns.Count; i++)
        {
            PgColumnDescriptor col = columns[i];
            if (col is null)
            {
                error = $"Column descriptor at index {i} is null.";
                return false;
            }

            if (string.IsNullOrEmpty(col.Name))
            {
                error = $"Column descriptor at index {i} has an empty name.";
                return false;
            }

            if (col.Name.Contains('\0', StringComparison.Ordinal))
            {
                error = $"Column name '{col.Name}' at index {i} cannot contain null bytes.";
                return false;
            }

            if (col.FormatCode is not (PgFormatCode.Text or PgFormatCode.Binary))
            {
                error = $"Column '{col.Name}' has invalid format code {(short)col.FormatCode}.";
                return false;
            }
        }

        return true;
    }

    public byte[] SerializeRowDescription(IReadOnlyList<PgColumnDescriptor> columns)
    {
        if (!ValidateColumnDescriptors(columns, out string? error))
        {
            throw new ArgumentException(error, nameof(columns));
        }

        int totalSize = 2;
        for (int i = 0; i < columns.Count; i++)
        {
            totalSize = checked(totalSize + Encoding.UTF8.GetByteCount(columns[i].Name) + 1 + ColumnFixedTrailerSize);
        }

        byte[] payload = new byte[totalSize];
        Span<byte> span = payload.AsSpan();
        BinaryPrimitives.WriteInt16BigEndian(span.Slice(0, 2), (short)columns.Count);

        int offset = 2;
        for (int i = 0; i < columns.Count; i++)
        {
            PgColumnDescriptor col = columns[i];
            offset += Encoding.UTF8.GetBytes(col.Name.AsSpan(), span.Slice(offset));
            span[offset++] = 0;

            BinaryPrimitives.WriteInt32BigEndian(span.Slice(offset, 4), col.TableOid);
            offset += 4;
            BinaryPrimitives.WriteInt16BigEndian(span.Slice(offset, 2), col.ColumnAttributeNumber);
            offset += 2;
            BinaryPrimitives.WriteInt32BigEndian(span.Slice(offset, 4), col.DataTypeOid);
            offset += 4;
            BinaryPrimitives.WriteInt16BigEndian(span.Slice(offset, 2), col.DataTypeSize);
            offset += 2;
            BinaryPrimitives.WriteInt32BigEndian(span.Slice(offset, 4), col.TypeModifier);
            offset += 4;
            BinaryPrimitives.WriteInt16BigEndian(span.Slice(offset, 2), (short)col.FormatCode);
            offset += 2;
        }

        return payload;
    }

    public byte[] EncodeRowDescriptionFrame(PgWireFrameCodec codec, IReadOnlyList<PgColumnDescriptor> columns)
    {
        ArgumentNullException.ThrowIfNull(codec);
        byte[] payload = SerializeRowDescription(columns);
        return codec.Encode(RowDescriptionMessageType, payload);
    }

    public bool TryDeserializeRowDescription(
        ReadOnlySpan<byte> payload,
        out List<PgColumnDescriptor> columns,
        out string? error)
    {
        columns = new List<PgColumnDescriptor>();
        error = null;

        if (payload.Length < 2)
        {
            error = "RowDescription payload is truncated before column count.";
            return false;
        }

        short count = BinaryPrimitives.ReadInt16BigEndian(payload.Slice(0, 2));
        if (count < 0)
        {
            error = $"RowDescription column count {count} is negative.";
            return false;
        }

        int offset = 2;
        for (int i = 0; i < count; i++)
        {
            int nullIndex = payload.Slice(offset).IndexOf((byte)0);
            if (nullIndex <= 0)
            {
                error = $"RowDescription column {i} name is missing terminator or empty.";
                return false;
            }

            string name = Encoding.UTF8.GetString(payload.Slice(offset, nullIndex));
            offset += nullIndex + 1;

            if (payload.Length - offset < ColumnFixedTrailerSize)
            {
                error = $"RowDescription column '{name}' metadata is truncated.";
                return false;
            }

            int tableOid = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(offset, 4));
            offset += 4;
            short attrNum = BinaryPrimitives.ReadInt16BigEndian(payload.Slice(offset, 2));
            offset += 2;
            int dataTypeOid = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(offset, 4));
            offset += 4;
            short dataTypeSize = BinaryPrimitives.ReadInt16BigEndian(payload.Slice(offset, 2));
            offset += 2;
            int typeModifier = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(offset, 4));
            offset += 4;
            short formatRaw = BinaryPrimitives.ReadInt16BigEndian(payload.Slice(offset, 2));
            offset += 2;

            if (formatRaw is not (0 or 1))
            {
                error = $"RowDescription column '{name}' has unsupported format code {formatRaw}.";
                return false;
            }

            columns.Add(new PgColumnDescriptor(name, tableOid, attrNum, dataTypeOid, dataTypeSize, typeModifier, (PgFormatCode)formatRaw));
        }

        if (offset != payload.Length)
        {
            error = $"RowDescription payload contains {payload.Length - offset} unexpected trailing bytes.";
            return false;
        }

        return true;
    }

    public byte[] SerializeDataRow(IReadOnlyList<ReadOnlyMemory<byte>?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Count > short.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(values), values.Count, $"DataRow column count exceeds {short.MaxValue}.");
        }

        int totalSize = 2;
        for (int i = 0; i < values.Count; i++)
        {
            totalSize = checked(totalSize + 4 + (values[i]?.Length ?? 0));
        }

        byte[] payload = new byte[totalSize];
        Span<byte> span = payload.AsSpan();
        BinaryPrimitives.WriteInt16BigEndian(span.Slice(0, 2), (short)values.Count);

        int offset = 2;
        for (int i = 0; i < values.Count; i++)
        {
            ReadOnlyMemory<byte>? cell = values[i];
            if (cell is null)
            {
                BinaryPrimitives.WriteInt32BigEndian(span.Slice(offset, 4), -1);
                offset += 4;
                continue;
            }

            ReadOnlySpan<byte> cellSpan = cell.Value.Span;
            BinaryPrimitives.WriteInt32BigEndian(span.Slice(offset, 4), cellSpan.Length);
            offset += 4;
            cellSpan.CopyTo(span.Slice(offset));
            offset += cellSpan.Length;
        }

        return payload;
    }

    public byte[] SerializeTextRow(IReadOnlyList<string?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        List<ReadOnlyMemory<byte>?> encoded = new List<ReadOnlyMemory<byte>?>(values.Count);
        for (int i = 0; i < values.Count; i++)
        {
            string? value = values[i];
            if (value is null)
            {
                encoded.Add(null);
            }
            else
            {
                encoded.Add(Encoding.UTF8.GetBytes(value));
            }
        }

        return SerializeDataRow(encoded);
    }

    public byte[] EncodeDataRowFrame(PgWireFrameCodec codec, IReadOnlyList<ReadOnlyMemory<byte>?> values)
    {
        ArgumentNullException.ThrowIfNull(codec);
        return codec.Encode(DataRowMessageType, SerializeDataRow(values));
    }

    public bool TryDeserializeDataRow(
        ReadOnlySpan<byte> payload,
        out List<byte[]?> values,
        out string? error)
    {
        values = new List<byte[]?>();
        error = null;

        if (payload.Length < 2)
        {
            error = "DataRow payload is truncated before column count.";
            return false;
        }

        short count = BinaryPrimitives.ReadInt16BigEndian(payload.Slice(0, 2));
        if (count < 0)
        {
            error = $"DataRow column count {count} is negative.";
            return false;
        }

        int offset = 2;
        for (int i = 0; i < count; i++)
        {
            if (payload.Length - offset < 4)
            {
                error = $"DataRow column {i} length prefix is truncated.";
                return false;
            }

            int cellLength = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(offset, 4));
            offset += 4;

            if (cellLength == -1)
            {
                values.Add(null);
                continue;
            }

            if (cellLength < -1 || payload.Length - offset < cellLength)
            {
                error = $"DataRow column {i} has invalid length {cellLength}.";
                return false;
            }

            values.Add(payload.Slice(offset, cellLength).ToArray());
            offset += cellLength;
        }

        if (offset != payload.Length)
        {
            error = $"DataRow payload contains {payload.Length - offset} unexpected trailing bytes.";
            return false;
        }

        return true;
    }
}
