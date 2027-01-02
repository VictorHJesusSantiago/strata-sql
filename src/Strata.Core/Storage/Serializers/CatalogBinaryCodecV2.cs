using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Strata.Core.Storage.Serializers;

public enum CatalogColumnType : byte
{
    Int64 = 1,
    Double = 2,
    Boolean = 3,
    Text = 4,
    Blob = 5,
    TimestampUtc = 6
}

[Flags]
public enum CatalogColumnFlags : byte
{
    None = 0,
    Nullable = 1 << 0,
    PrimaryKey = 1 << 1,
    Unique = 1 << 2,
    Indexed = 1 << 3
}

public sealed record CatalogColumnEntry(
    string Name,
    CatalogColumnType DataType,
    CatalogColumnFlags Flags,
    int Ordinal,
    string? DefaultLiteral = null);

public sealed record CatalogTableEntry(
    uint TableId,
    string Name,
    uint RootPageId,
    IReadOnlyList<CatalogColumnEntry> Columns);

public sealed record CatalogSnapshotV2(
    ulong SchemaVersion,
    long CreatedUtcMs,
    IReadOnlyList<CatalogTableEntry> Tables);

public static class CatalogBinaryCodecV2
{
    public const uint Magic = 0x43525453u;
    public const ushort FormatVersion = 2;
    public const int HeaderSize = 24;
    public const int TrailerSize = 4;
    public const int MaxNameBytes = 512;
    public const int MaxTableCount = 65535;
    public const int MaxColumnCountPerTable = 4096;

    private const uint Crc32CPolynomial = 0x82F63B78u;

    public static byte[] Encode(CatalogSnapshotV2 snapshot, bool sortTablesAndColumns = false)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ValidateSnapshot(snapshot);

        IReadOnlyList<CatalogTableEntry> tables = sortTablesAndColumns
            ? snapshot.Tables.OrderBy(t => t.TableId).ThenBy(t => t.Name, StringComparer.Ordinal).ToList()
            : snapshot.Tables;

        int totalSize = CalculateEncodedSize(snapshot);
        byte[] buffer = new byte[totalSize];
        Span<byte> span = buffer;
        int offset = 0;

        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(offset, 4), Magic);
        offset += 4;
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(offset, 2), FormatVersion);
        offset += 2;
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(offset, 2), (ushort)tables.Count);
        offset += 2;
        BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(offset, 8), snapshot.SchemaVersion);
        offset += 8;
        BinaryPrimitives.WriteInt64LittleEndian(span.Slice(offset, 8), snapshot.CreatedUtcMs);
        offset += 8;

        foreach (CatalogTableEntry table in tables)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(offset, 4), table.TableId);
            offset += 4;
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(offset, 4), table.RootPageId);
            offset += 4;
            offset = WriteString(span, offset, table.Name);

            IReadOnlyList<CatalogColumnEntry> columns = sortTablesAndColumns
                ? table.Columns.OrderBy(c => c.Ordinal).ThenBy(c => c.Name, StringComparer.Ordinal).ToList()
                : table.Columns;

            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(offset, 2), (ushort)columns.Count);
            offset += 2;

            foreach (CatalogColumnEntry col in columns)
            {
                offset = WriteString(span, offset, col.Name);
                span[offset++] = (byte)col.DataType;
                span[offset++] = (byte)col.Flags;
                BinaryPrimitives.WriteInt32LittleEndian(span.Slice(offset, 4), col.Ordinal);
                offset += 4;

                if (col.DefaultLiteral is null)
                {
                    span[offset++] = 0;
                }
                else
                {
                    span[offset++] = 1;
                    offset = WriteString(span, offset, col.DefaultLiteral);
                }
            }
        }

        uint crc = ComputeChecksum(span.Slice(0, offset));
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(offset, 4), crc);
        offset += 4;

        if (offset != totalSize)
        {
            throw new InvalidOperationException($"Encoded size mismatch: wrote {offset}, expected {totalSize}.");
        }

        return buffer;
    }

    public static CatalogSnapshotV2 Decode(ReadOnlySpan<byte> buffer)
    {
        if (!TryDecode(buffer, out CatalogSnapshotV2? snapshot, out string? error) || snapshot is null)
        {
            throw new InvalidDataException(error ?? "Failed to decode catalog snapshot.");
        }

        return snapshot;
    }

    public static bool TryDecode(ReadOnlySpan<byte> buffer, out CatalogSnapshotV2? snapshot, out string? error)
    {
        snapshot = null;
        if (!ValidateHeader(buffer, out ushort tableCount, out ulong schemaVersion, out long createdUtcMs, out error))
        {
            return false;
        }

        int payloadLength = buffer.Length - TrailerSize;
        uint expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(payloadLength, TrailerSize));
        uint actualCrc = ComputeChecksum(buffer.Slice(0, payloadLength));
        if (actualCrc != expectedCrc)
        {
            error = $"Catalog checksum mismatch: expected 0x{expectedCrc:X8}, got 0x{actualCrc:X8}.";
            return false;
        }

        int offset = HeaderSize;
        var tables = new List<CatalogTableEntry>(tableCount);
        var seenTableIds = new HashSet<uint>();
        var seenTableNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int t = 0; t < tableCount; t++)
        {
            if (offset + 10 > payloadLength)
            {
                error = $"Truncated table entry header at index {t}.";
                return false;
            }

            uint tableId = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(offset, 4));
            offset += 4;
            uint rootPageId = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(offset, 4));
            offset += 4;

            if (!TryReadString(buffer, payloadLength, ref offset, out string tableName, out error))
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(tableName))
            {
                error = $"Table entry {t} has an empty name.";
                return false;
            }

            if (!seenTableIds.Add(tableId) || !seenTableNames.Add(tableName))
            {
                error = $"Duplicate table identity detected: id={tableId}, name='{tableName}'.";
                return false;
            }

            if (offset + 2 > payloadLength)
            {
                error = $"Truncated column count for table '{tableName}'.";
                return false;
            }

            ushort colCount = BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(offset, 2));
            offset += 2;
            if (colCount > MaxColumnCountPerTable)
            {
                error = $"Column count {colCount} exceeds limit {MaxColumnCountPerTable} in table '{tableName}'.";
                return false;
            }

            var columns = new List<CatalogColumnEntry>(colCount);
            var seenColNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int c = 0; c < colCount; c++)
            {
                if (!TryReadString(buffer, payloadLength, ref offset, out string colName, out error))
                {
                    return false;
                }

                if (string.IsNullOrWhiteSpace(colName) || !seenColNames.Add(colName))
                {
                    error = $"Invalid or duplicate column name '{colName}' in table '{tableName}'.";
                    return false;
                }

                if (offset + 7 > payloadLength)
                {
                    error = $"Truncated column metadata for '{tableName}.{colName}'.";
                    return false;
                }

                var dataType = (CatalogColumnType)buffer[offset++];
                if (!Enum.IsDefined(dataType))
                {
                    error = $"Unknown column type byte {(byte)dataType} for '{tableName}.{colName}'.";
                    return false;
                }

                var flags = (CatalogColumnFlags)buffer[offset++];
                int ordinal = BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(offset, 4));
                offset += 4;
                if (ordinal < 0)
                {
                    error = $"Negative ordinal {ordinal} for '{tableName}.{colName}'.";
                    return false;
                }

                byte hasDefault = buffer[offset++];
                if (hasDefault > 1)
                {
                    error = $"Invalid default presence marker {hasDefault} for '{tableName}.{colName}'.";
                    return false;
                }

                string? defaultLiteral = null;
                if (hasDefault == 1)
                {
                    if (!TryReadString(buffer, payloadLength, ref offset, out defaultLiteral, out error))
                    {
                        return false;
                    }
                }

                columns.Add(new CatalogColumnEntry(colName, dataType, flags, ordinal, defaultLiteral));
            }

            tables.Add(new CatalogTableEntry(tableId, tableName, rootPageId, columns));
        }

        if (offset != payloadLength)
        {
            error = $"Unexpected trailing bytes in catalog payload: consumed {offset} of {payloadLength}.";
            return false;
        }

        snapshot = new CatalogSnapshotV2(schemaVersion, createdUtcMs, tables);
        error = null;
        return true;
    }

    public static bool ValidateHeader(
        ReadOnlySpan<byte> buffer,
        out ushort tableCount,
        out ulong schemaVersion,
        out long createdUtcMs,
        out string? error)
    {
        tableCount = 0;
        schemaVersion = 0;
        createdUtcMs = 0;

        if (buffer.Length < HeaderSize + TrailerSize)
        {
            error = $"Buffer too short ({buffer.Length} bytes); minimum is {HeaderSize + TrailerSize}.";
            return false;
        }

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(0, 4));
        if (magic != Magic)
        {
            error = $"Invalid catalog magic: 0x{magic:X8}.";
            return false;
        }

        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(4, 2));
        if (version != FormatVersion)
        {
            error = $"Unsupported catalog format version: {version}.";
            return false;
        }

        tableCount = BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(6, 2));
        schemaVersion = BinaryPrimitives.ReadUInt64LittleEndian(buffer.Slice(8, 8));
        createdUtcMs = BinaryPrimitives.ReadInt64LittleEndian(buffer.Slice(16, 8));
        error = null;
        return true;
    }

    public static int CalculateEncodedSize(CatalogSnapshotV2 snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        int size = HeaderSize + TrailerSize;
        foreach (CatalogTableEntry table in snapshot.Tables)
        {
            size += 4 + 4 + 2 + Encoding.UTF8.GetByteCount(table.Name) + 2;
            foreach (CatalogColumnEntry col in table.Columns)
            {
                size += 2 + Encoding.UTF8.GetByteCount(col.Name) + 1 + 1 + 4 + 1;
                if (col.DefaultLiteral is not null)
                {
                    size += 2 + Encoding.UTF8.GetByteCount(col.DefaultLiteral);
                }
            }
        }

        return size;
    }

    public static uint ComputeChecksum(ReadOnlySpan<byte> payload)
    {
        uint crc = 0xFFFFFFFFu;
        for (int i = 0; i < payload.Length; i++)
        {
            crc ^= payload[i];
            for (int bit = 0; bit < 8; bit++)
            {
                uint mask = (uint)-(int)(crc & 1u);
                crc = (crc >> 1) ^ (Crc32CPolynomial & mask);
            }
        }

        return ~crc;
    }

    private static void ValidateSnapshot(CatalogSnapshotV2 snapshot)
    {
        if (snapshot.Tables is null)
        {
            throw new ArgumentException("Tables collection cannot be null.", nameof(snapshot));
        }

        if (snapshot.Tables.Count > MaxTableCount)
        {
            throw new ArgumentOutOfRangeException(nameof(snapshot), $"Table count exceeds {MaxTableCount}.");
        }

        var tableIds = new HashSet<uint>();
        var tableNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (CatalogTableEntry table in snapshot.Tables)
        {
            if (string.IsNullOrWhiteSpace(table.Name))
            {
                throw new ArgumentException("Table name cannot be null or whitespace.", nameof(snapshot));
            }

            if (Encoding.UTF8.GetByteCount(table.Name) > MaxNameBytes)
            {
                throw new ArgumentException($"Table name '{table.Name}' exceeds {MaxNameBytes} UTF-8 bytes.", nameof(snapshot));
            }

            if (!tableIds.Add(table.TableId) || !tableNames.Add(table.Name))
            {
                throw new ArgumentException($"Duplicate table identity: id={table.TableId}, name='{table.Name}'.", nameof(snapshot));
            }

            if (table.Columns.Count > MaxColumnCountPerTable)
            {
                throw new ArgumentOutOfRangeException(nameof(snapshot), $"Table '{table.Name}' exceeds {MaxColumnCountPerTable} columns.");
            }

            var colNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (CatalogColumnEntry col in table.Columns)
            {
                if (string.IsNullOrWhiteSpace(col.Name) || !colNames.Add(col.Name))
                {
                    throw new ArgumentException($"Invalid or duplicate column name '{col.Name}' in table '{table.Name}'.", nameof(snapshot));
                }

                if (Encoding.UTF8.GetByteCount(col.Name) > MaxNameBytes)
                {
                    throw new ArgumentException($"Column name '{col.Name}' exceeds {MaxNameBytes} UTF-8 bytes.", nameof(snapshot));
                }

                if (!Enum.IsDefined(col.DataType))
                {
                    throw new ArgumentException($"Unsupported column type '{col.DataType}'.", nameof(snapshot));
                }

                if (col.Ordinal < 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(snapshot), $"Column '{col.Name}' has negative ordinal.");
                }

                if (col.DefaultLiteral is not null && Encoding.UTF8.GetByteCount(col.DefaultLiteral) > MaxNameBytes)
                {
                    throw new ArgumentException($"Default literal for '{col.Name}' exceeds {MaxNameBytes} UTF-8 bytes.", nameof(snapshot));
                }
            }
        }
    }

    private static int WriteString(Span<byte> destination, int offset, string value)
    {
        int byteCount = Encoding.UTF8.GetByteCount(value);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(offset, 2), (ushort)byteCount);
        offset += 2;
        Encoding.UTF8.GetBytes(value, destination.Slice(offset, byteCount));
        return offset + byteCount;
    }

    private static bool TryReadString(
        ReadOnlySpan<byte> source,
        int limit,
        ref int offset,
        out string value,
        out string? error)
    {
        value = string.Empty;
        if (offset + 2 > limit)
        {
            error = "Truncated string length prefix.";
            return false;
        }

        ushort len = BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(offset, 2));
        offset += 2;
        if (len > MaxNameBytes || offset + len > limit)
        {
            error = $"Invalid string length {len} at offset {offset - 2}.";
            return false;
        }

        value = Encoding.UTF8.GetString(source.Slice(offset, len));
        offset += len;
        error = null;
        return true;
    }
}
