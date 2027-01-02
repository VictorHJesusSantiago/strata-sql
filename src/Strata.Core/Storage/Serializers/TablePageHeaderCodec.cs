using System;
using System.Buffers.Binary;
using System.IO;

namespace Strata.Core.Storage.Serializers;

public enum TablePageKind : byte
{
    Data = 1,
    IndexInternal = 2,
    IndexLeaf = 3,
    Overflow = 4,
    FreeList = 5,
    Metadata = 6
}

[Flags]
public enum TablePageFlags : ushort
{
    None = 0,
    Compressed = 1 << 0,
    Checksummed = 1 << 1,
    ReadOnly = 1 << 2,
    Tombstoned = 1 << 3,
    HasOverflow = 1 << 4
}

public readonly record struct TablePageHeader(
    TablePageKind Kind,
    TablePageFlags Flags,
    uint PageId,
    uint TableId,
    ulong Lsn,
    ushort SlotCount,
    ushort FreeSpaceStart,
    ushort FreeSpaceEnd,
    ushort FragmentedBytes,
    uint PrevPageId,
    uint NextPageId,
    uint Generation,
    uint Checksum);

public static class TablePageHeaderCodec
{
    public const uint Magic = 0x53545047u;
    public const byte FormatVersion = 2;
    public const int HeaderSize = 64;
    public const int ChecksumOffset = 60;
    public const int DefaultPageSize = 8192;

    private const uint Crc32CPolynomial = 0x82F63B78u;

    public static void Encode(in TablePageHeader header, Span<byte> destination, int pageSize = DefaultPageSize)
    {
        if (destination.Length < HeaderSize)
        {
            throw new ArgumentException($"Destination buffer must be at least {HeaderSize} bytes.", nameof(destination));
        }

        if (!ValidateInvariants(header, pageSize, out string? error))
        {
            throw new ArgumentException(error, nameof(header));
        }

        Span<byte> slice = destination.Slice(0, HeaderSize);
        slice.Clear();

        BinaryPrimitives.WriteUInt32LittleEndian(slice.Slice(0, 4), Magic);
        slice[4] = FormatVersion;
        slice[5] = (byte)header.Kind;
        BinaryPrimitives.WriteUInt16LittleEndian(slice.Slice(6, 2), (ushort)header.Flags);
        BinaryPrimitives.WriteUInt32LittleEndian(slice.Slice(8, 4), header.PageId);
        BinaryPrimitives.WriteUInt32LittleEndian(slice.Slice(12, 4), header.TableId);
        BinaryPrimitives.WriteUInt64LittleEndian(slice.Slice(16, 8), header.Lsn);
        BinaryPrimitives.WriteUInt16LittleEndian(slice.Slice(24, 2), header.SlotCount);
        BinaryPrimitives.WriteUInt16LittleEndian(slice.Slice(26, 2), header.FreeSpaceStart);
        BinaryPrimitives.WriteUInt16LittleEndian(slice.Slice(28, 2), header.FreeSpaceEnd);
        BinaryPrimitives.WriteUInt16LittleEndian(slice.Slice(30, 2), header.FragmentedBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(slice.Slice(32, 4), header.PrevPageId);
        BinaryPrimitives.WriteUInt32LittleEndian(slice.Slice(36, 4), header.NextPageId);
        BinaryPrimitives.WriteUInt32LittleEndian(slice.Slice(40, 4), header.Generation);

        uint checksum = ComputeHeaderChecksum(slice.Slice(0, ChecksumOffset));
        BinaryPrimitives.WriteUInt32LittleEndian(slice.Slice(ChecksumOffset, 4), checksum);
    }

    public static byte[] EncodeToArray(in TablePageHeader header, int pageSize = DefaultPageSize)
    {
        byte[] buffer = new byte[HeaderSize];
        Encode(header, buffer, pageSize);
        return buffer;
    }

    public static TablePageHeader Decode(ReadOnlySpan<byte> source, int pageSize = DefaultPageSize)
    {
        if (!TryDecode(source, out TablePageHeader header, out string? error, pageSize))
        {
            throw new InvalidDataException(error ?? "Failed to decode table page header.");
        }

        return header;
    }

    public static bool TryDecode(
        ReadOnlySpan<byte> source,
        out TablePageHeader header,
        out string? error,
        int pageSize = DefaultPageSize)
    {
        header = default;
        if (source.Length < HeaderSize)
        {
            error = $"Source buffer too small ({source.Length} bytes); expected at least {HeaderSize}.";
            return false;
        }

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(0, 4));
        if (magic != Magic)
        {
            error = $"Invalid page header magic: 0x{magic:X8}.";
            return false;
        }

        byte version = source[4];
        if (version != FormatVersion)
        {
            error = $"Unsupported page header version: {version}.";
            return false;
        }

        var kind = (TablePageKind)source[5];
        if (!Enum.IsDefined(kind))
        {
            error = $"Unknown page kind: {source[5]}.";
            return false;
        }

        uint storedChecksum = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(ChecksumOffset, 4));
        uint computedChecksum = ComputeHeaderChecksum(source.Slice(0, ChecksumOffset));
        if (storedChecksum != computedChecksum)
        {
            error = $"Page header checksum mismatch: stored 0x{storedChecksum:X8}, computed 0x{computedChecksum:X8}.";
            return false;
        }

        var decoded = new TablePageHeader(
            Kind: kind,
            Flags: (TablePageFlags)BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(6, 2)),
            PageId: BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(8, 4)),
            TableId: BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(12, 4)),
            Lsn: BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(16, 8)),
            SlotCount: BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(24, 2)),
            FreeSpaceStart: BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(26, 2)),
            FreeSpaceEnd: BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(28, 2)),
            FragmentedBytes: BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(30, 2)),
            PrevPageId: BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(32, 4)),
            NextPageId: BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(36, 4)),
            Generation: BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(40, 4)),
            Checksum: storedChecksum);

        if (!ValidateInvariants(decoded, pageSize, out error))
        {
            return false;
        }

        header = decoded;
        return true;
    }

    public static bool ValidateInvariants(in TablePageHeader header, int pageSize, out string? error)
    {
        if (pageSize < HeaderSize || pageSize > ushort.MaxValue)
        {
            error = $"Page size {pageSize} is outside valid range [{HeaderSize}, {ushort.MaxValue}].";
            return false;
        }

        if (!Enum.IsDefined(header.Kind))
        {
            error = $"Invalid page kind: {header.Kind}.";
            return false;
        }

        if (header.FreeSpaceStart < HeaderSize)
        {
            error = $"FreeSpaceStart ({header.FreeSpaceStart}) cannot be less than HeaderSize ({HeaderSize}).";
            return false;
        }

        if (header.FreeSpaceStart > header.FreeSpaceEnd)
        {
            error = $"FreeSpaceStart ({header.FreeSpaceStart}) exceeds FreeSpaceEnd ({header.FreeSpaceEnd}).";
            return false;
        }

        if (header.FreeSpaceEnd > pageSize)
        {
            error = $"FreeSpaceEnd ({header.FreeSpaceEnd}) exceeds page size ({pageSize}).";
            return false;
        }

        int usedTailBytes = pageSize - header.FreeSpaceEnd;
        if (header.FragmentedBytes > usedTailBytes)
        {
            error = $"FragmentedBytes ({header.FragmentedBytes}) exceeds tail region ({usedTailBytes}).";
            return false;
        }

        if (header.PageId != 0 && (header.NextPageId == header.PageId || header.PrevPageId == header.PageId))
        {
            error = $"Page {header.PageId} cannot link to itself.";
            return false;
        }

        error = null;
        return true;
    }

    public static TablePageHeader CreateEmpty(
        uint pageId,
        uint tableId,
        TablePageKind kind,
        int pageSize = DefaultPageSize,
        TablePageFlags flags = TablePageFlags.Checksummed)
    {
        if (pageSize < HeaderSize || pageSize > ushort.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(pageSize));
        }

        return new TablePageHeader(
            Kind: kind,
            Flags: flags,
            PageId: pageId,
            TableId: tableId,
            Lsn: 0,
            SlotCount: 0,
            FreeSpaceStart: HeaderSize,
            FreeSpaceEnd: (ushort)pageSize,
            FragmentedBytes: 0,
            PrevPageId: 0,
            NextPageId: 0,
            Generation: 1,
            Checksum: 0);
    }

    public static TablePageHeader UpdateFreeSpace(
        in TablePageHeader header,
        ushort newFreeStart,
        ushort newFreeEnd,
        ushort newSlotCount,
        ulong newLsn,
        int pageSize = DefaultPageSize)
    {
        var updated = header with
        {
            FreeSpaceStart = newFreeStart,
            FreeSpaceEnd = newFreeEnd,
            SlotCount = newSlotCount,
            Lsn = newLsn
        };

        if (!ValidateInvariants(updated, pageSize, out string? error))
        {
            throw new InvalidOperationException(error);
        }

        return updated;
    }

    public static int GetContiguousFreeBytes(in TablePageHeader header) =>
        Math.Max(0, header.FreeSpaceEnd - header.FreeSpaceStart);

    public static int GetTotalReclaimableBytes(in TablePageHeader header) =>
        GetContiguousFreeBytes(header) + header.FragmentedBytes;

    public static bool VerifyChecksum(ReadOnlySpan<byte> headerBytes)
    {
        if (headerBytes.Length < HeaderSize)
        {
            return false;
        }

        uint stored = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes.Slice(ChecksumOffset, 4));
        return stored == ComputeHeaderChecksum(headerBytes.Slice(0, ChecksumOffset));
    }

    public static uint ComputeHeaderChecksum(ReadOnlySpan<byte> first60Bytes)
    {
        uint crc = 0xFFFFFFFFu;
        for (int i = 0; i < first60Bytes.Length; i++)
        {
            crc ^= first60Bytes[i];
            for (int bit = 0; bit < 8; bit++)
            {
                uint mask = (uint)-(int)(crc & 1u);
                crc = (crc >> 1) ^ (Crc32CPolynomial & mask);
            }
        }

        return ~crc;
    }
}
