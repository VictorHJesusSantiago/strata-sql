using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace Strata.Core.Storage.Serializers;

[Flags]
public enum DatabaseFooterFlags : uint
{
    None = 0,
    CleanShutdown = 1 << 0,
    ReadOnly = 1 << 1,
    RecoveryRequired = 1 << 2,
    Encrypted = 1 << 3,
    Checksummed = 1 << 4
}

public readonly record struct DatabaseFooterData(
    uint FormatVersion,
    int PageSize,
    ulong TotalPageCount,
    uint CatalogRootPageId,
    uint IndexRootDirectoryPageId,
    uint OverflowDirectoryPageId,
    ulong LastCheckpointLsn,
    long CreatedUtcMs,
    long UpdatedUtcMs,
    Guid DatabaseId,
    DatabaseFooterFlags Flags,
    ulong Generation,
    uint Checksum);

public sealed record DatabaseFooterValidationResult(bool IsValid, IReadOnlyList<string> Errors);

public static class DatabaseMetadataFooter
{
    public const ulong Magic = 0x3130305254465453ul;
    public const uint CurrentFormatVersion = 1;
    public const int FooterSize = 128;
    public const int ChecksumOffset = 124;
    public const int MinPageSize = 512;
    public const int MaxPageSize = 65536;

    private const uint Crc32CPolynomial = 0x82F63B78u;

    public static void Encode(in DatabaseFooterData data, Span<byte> destination)
    {
        if (destination.Length < FooterSize)
        {
            throw new ArgumentException($"Destination buffer must be at least {FooterSize} bytes.", nameof(destination));
        }

        if (!IsPowerOfTwoPageSize(data.PageSize))
        {
            throw new ArgumentOutOfRangeException(nameof(data), $"Page size {data.PageSize} must be a power of two between {MinPageSize} and {MaxPageSize}.");
        }

        Span<byte> slice = destination.Slice(0, FooterSize);
        slice.Clear();

        BinaryPrimitives.WriteUInt64LittleEndian(slice.Slice(0, 8), Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(slice.Slice(8, 4), data.FormatVersion);
        BinaryPrimitives.WriteInt32LittleEndian(slice.Slice(12, 4), data.PageSize);
        BinaryPrimitives.WriteUInt64LittleEndian(slice.Slice(16, 8), data.TotalPageCount);
        BinaryPrimitives.WriteUInt32LittleEndian(slice.Slice(24, 4), data.CatalogRootPageId);
        BinaryPrimitives.WriteUInt32LittleEndian(slice.Slice(28, 4), data.IndexRootDirectoryPageId);
        BinaryPrimitives.WriteUInt32LittleEndian(slice.Slice(32, 4), data.OverflowDirectoryPageId);
        BinaryPrimitives.WriteUInt32LittleEndian(slice.Slice(36, 4), (uint)data.Flags);
        BinaryPrimitives.WriteUInt64LittleEndian(slice.Slice(40, 8), data.LastCheckpointLsn);
        BinaryPrimitives.WriteInt64LittleEndian(slice.Slice(48, 8), data.CreatedUtcMs);
        BinaryPrimitives.WriteInt64LittleEndian(slice.Slice(56, 8), data.UpdatedUtcMs);
        data.DatabaseId.TryWriteBytes(slice.Slice(64, 16));
        BinaryPrimitives.WriteUInt64LittleEndian(slice.Slice(80, 8), data.Generation);

        uint checksum = ComputeChecksum(slice.Slice(0, ChecksumOffset));
        BinaryPrimitives.WriteUInt32LittleEndian(slice.Slice(ChecksumOffset, 4), checksum);
    }

    public static byte[] EncodeToArray(in DatabaseFooterData data)
    {
        byte[] buffer = new byte[FooterSize];
        Encode(data, buffer);
        return buffer;
    }

    public static DatabaseFooterData Decode(ReadOnlySpan<byte> source)
    {
        if (!TryDecode(source, out DatabaseFooterData data, out string? error))
        {
            throw new InvalidDataException(error ?? "Failed to decode database metadata footer.");
        }

        return data;
    }

    public static bool TryDecode(ReadOnlySpan<byte> source, out DatabaseFooterData data, out string? error)
    {
        data = default;
        if (source.Length < FooterSize)
        {
            error = $"Footer buffer too short ({source.Length} bytes); expected {FooterSize}.";
            return false;
        }

        ulong magic = BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(0, 8));
        if (magic != Magic)
        {
            error = $"Invalid database footer magic: 0x{magic:X16}.";
            return false;
        }

        uint formatVersion = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(8, 4));
        if (formatVersion != CurrentFormatVersion)
        {
            error = $"Unsupported database footer format version: {formatVersion}.";
            return false;
        }

        uint storedChecksum = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(ChecksumOffset, 4));
        uint computedChecksum = ComputeChecksum(source.Slice(0, ChecksumOffset));
        if (storedChecksum != computedChecksum)
        {
            error = $"Database footer checksum mismatch: stored 0x{storedChecksum:X8}, computed 0x{computedChecksum:X8}.";
            return false;
        }

        int pageSize = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(12, 4));
        ulong totalPageCount = BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(16, 8));
        uint catalogRoot = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(24, 4));
        uint indexRoot = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(28, 4));
        uint overflowRoot = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(32, 4));
        var flags = (DatabaseFooterFlags)BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(36, 4));
        ulong lastLsn = BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(40, 8));
        long createdUtc = BinaryPrimitives.ReadInt64LittleEndian(source.Slice(48, 8));
        long updatedUtc = BinaryPrimitives.ReadInt64LittleEndian(source.Slice(56, 8));
        var dbId = new Guid(source.Slice(64, 16));
        ulong generation = BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(80, 8));

        data = new DatabaseFooterData(
            formatVersion,
            pageSize,
            totalPageCount,
            catalogRoot,
            indexRoot,
            overflowRoot,
            lastLsn,
            createdUtc,
            updatedUtc,
            dbId,
            flags,
            generation,
            storedChecksum);

        error = null;
        return true;
    }

    public static DatabaseFooterData ReadFromTail(ReadOnlySpan<byte> fileImage)
    {
        if (fileImage.Length < FooterSize)
        {
            throw new InvalidDataException($"Database image ({fileImage.Length} bytes) is smaller than footer size ({FooterSize} bytes).");
        }

        return Decode(fileImage.Slice(fileImage.Length - FooterSize, FooterSize));
    }

    public static void WriteToTail(in DatabaseFooterData data, Span<byte> fileImage)
    {
        if (fileImage.Length < FooterSize)
        {
            throw new ArgumentException($"Database image must be at least {FooterSize} bytes.", nameof(fileImage));
        }

        Encode(data, fileImage.Slice(fileImage.Length - FooterSize, FooterSize));
    }

    public static DatabaseFooterValidationResult Validate(in DatabaseFooterData data, long fileLengthBytes)
    {
        var errors = new List<string>();

        if (data.FormatVersion != CurrentFormatVersion)
        {
            errors.Add($"Unsupported format version {data.FormatVersion}.");
        }

        if (!IsPowerOfTwoPageSize(data.PageSize))
        {
            errors.Add($"Invalid page size {data.PageSize}.");
        }

        if (data.TotalPageCount == 0)
        {
            errors.Add("TotalPageCount must be greater than zero.");
        }

        if (data.DatabaseId == Guid.Empty)
        {
            errors.Add("DatabaseId must not be empty.");
        }

        if (data.UpdatedUtcMs < data.CreatedUtcMs)
        {
            errors.Add($"UpdatedUtcMs ({data.UpdatedUtcMs}) precedes CreatedUtcMs ({data.CreatedUtcMs}).");
        }

        if (data.CatalogRootPageId != 0 && data.CatalogRootPageId >= data.TotalPageCount)
        {
            errors.Add($"CatalogRootPageId ({data.CatalogRootPageId}) is out of range for TotalPageCount ({data.TotalPageCount}).");
        }

        if (data.IndexRootDirectoryPageId != 0 && data.IndexRootDirectoryPageId >= data.TotalPageCount)
        {
            errors.Add($"IndexRootDirectoryPageId ({data.IndexRootDirectoryPageId}) is out of range for TotalPageCount ({data.TotalPageCount}).");
        }

        if (data.OverflowDirectoryPageId != 0 && data.OverflowDirectoryPageId >= data.TotalPageCount)
        {
            errors.Add($"OverflowDirectoryPageId ({data.OverflowDirectoryPageId}) is out of range for TotalPageCount ({data.TotalPageCount}).");
        }

        if (IsPowerOfTwoPageSize(data.PageSize) && data.TotalPageCount > 0)
        {
            long expectedBytes = checked((long)data.TotalPageCount * data.PageSize) + FooterSize;
            if (fileLengthBytes != expectedBytes)
            {
                errors.Add($"File length mismatch: actual {fileLengthBytes} bytes, expected {expectedBytes} bytes.");
            }
        }

        return new DatabaseFooterValidationResult(errors.Count == 0, errors);
    }

    public static bool IsPowerOfTwoPageSize(int pageSize) =>
        pageSize >= MinPageSize &&
        pageSize <= MaxPageSize &&
        (pageSize & (pageSize - 1)) == 0;

    public static int CompareGeneration(in DatabaseFooterData left, in DatabaseFooterData right)
    {
        int genCmp = left.Generation.CompareTo(right.Generation);
        if (genCmp != 0)
        {
            return genCmp;
        }

        return left.LastCheckpointLsn.CompareTo(right.LastCheckpointLsn);
    }

    public static uint ComputeChecksum(ReadOnlySpan<byte> first124Bytes)
    {
        uint crc = 0xFFFFFFFFu;
        for (int i = 0; i < first124Bytes.Length; i++)
        {
            crc ^= first124Bytes[i];
            for (int bit = 0; bit < 8; bit++)
            {
                uint mask = (uint)-(int)(crc & 1u);
                crc = (crc >> 1) ^ (Crc32CPolynomial & mask);
            }
        }

        return ~crc;
    }
}
