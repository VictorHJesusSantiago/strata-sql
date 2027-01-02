using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Strata.Core.Storage.Serializers;

[Flags]
public enum OverflowEntryFlags : ushort
{
    None = 0,
    Compressed = 1 << 0,
    Encrypted = 1 << 1,
    Orphaned = 1 << 2,
    Pinned = 1 << 3
}

public sealed record OverflowDirectoryEntry(
    ulong BlobId,
    long TotalLength,
    uint FirstPageId,
    uint PageCount,
    ushort LastChunkLength,
    uint PayloadChecksum,
    OverflowEntryFlags Flags);

public sealed record OverflowDirectory(
    uint ChunkPageSize,
    ulong Generation,
    IReadOnlyList<OverflowDirectoryEntry> Entries);

public static class OverflowDirectoryCodec
{
    public const uint Magic = 0x46564F53u;
    public const ushort FormatVersion = 1;
    public const int HeaderSize = 24;
    public const int EntrySize = 32;
    public const int TrailerSize = 4;
    public const uint MinChunkPageSize = 256;
    public const uint MaxChunkPageSize = 65536;

    private const uint Crc32CPolynomial = 0x82F63B78u;

    public static byte[] Encode(OverflowDirectory directory)
    {
        ArgumentNullException.ThrowIfNull(directory);
        ValidateDirectoryForEncode(directory);

        int totalSize = ComputeEncodedSize(directory);
        byte[] buffer = new byte[totalSize];
        Span<byte> span = buffer;

        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(0, 4), Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(4, 2), FormatVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(6, 2), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(8, 4), directory.ChunkPageSize);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(12, 4), (uint)directory.Entries.Count);
        BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(16, 8), directory.Generation);

        int offset = HeaderSize;
        foreach (OverflowDirectoryEntry entry in directory.Entries)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(offset, 8), entry.BlobId);
            BinaryPrimitives.WriteInt64LittleEndian(span.Slice(offset + 8, 8), entry.TotalLength);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(offset + 16, 4), entry.FirstPageId);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(offset + 20, 4), entry.PageCount);
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(offset + 24, 2), entry.LastChunkLength);
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(offset + 26, 2), (ushort)entry.Flags);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(offset + 28, 4), entry.PayloadChecksum);
            offset += EntrySize;
        }

        uint checksum = ComputeChecksum(span.Slice(0, offset));
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(offset, TrailerSize), checksum);
        return buffer;
    }

    public static OverflowDirectory Decode(ReadOnlySpan<byte> buffer)
    {
        if (!TryDecode(buffer, out OverflowDirectory? directory, out string? error) || directory is null)
        {
            throw new InvalidDataException(error ?? "Failed to decode overflow directory.");
        }

        return directory;
    }

    public static bool TryDecode(ReadOnlySpan<byte> buffer, out OverflowDirectory? directory, out string? error)
    {
        directory = null;
        if (buffer.Length < HeaderSize + TrailerSize)
        {
            error = $"Overflow directory buffer too short ({buffer.Length} bytes).";
            return false;
        }

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(0, 4));
        if (magic != Magic)
        {
            error = $"Invalid overflow directory magic: 0x{magic:X8}.";
            return false;
        }

        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(4, 2));
        if (version != FormatVersion)
        {
            error = $"Unsupported overflow directory version: {version}.";
            return false;
        }

        uint chunkPageSize = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(8, 4));
        if (chunkPageSize < MinChunkPageSize || chunkPageSize > MaxChunkPageSize)
        {
            error = $"Invalid chunk page size: {chunkPageSize}.";
            return false;
        }

        uint entryCount = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(12, 4));
        ulong generation = BinaryPrimitives.ReadUInt64LittleEndian(buffer.Slice(16, 8));

        long expectedLength = HeaderSize + ((long)entryCount * EntrySize) + TrailerSize;
        if (buffer.Length != expectedLength)
        {
            error = $"Overflow directory size mismatch: expected {expectedLength}, got {buffer.Length}.";
            return false;
        }

        int payloadLength = buffer.Length - TrailerSize;
        uint storedChecksum = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(payloadLength, TrailerSize));
        uint actualChecksum = ComputeChecksum(buffer.Slice(0, payloadLength));
        if (storedChecksum != actualChecksum)
        {
            error = $"Overflow directory checksum mismatch: stored 0x{storedChecksum:X8}, computed 0x{actualChecksum:X8}.";
            return false;
        }

        var entries = new List<OverflowDirectoryEntry>((int)entryCount);
        var seenBlobIds = new HashSet<ulong>();
        int offset = HeaderSize;

        for (uint i = 0; i < entryCount; i++)
        {
            ulong blobId = BinaryPrimitives.ReadUInt64LittleEndian(buffer.Slice(offset, 8));
            long totalLength = BinaryPrimitives.ReadInt64LittleEndian(buffer.Slice(offset + 8, 8));
            uint firstPageId = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(offset + 16, 4));
            uint pageCount = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(offset + 20, 4));
            ushort lastChunkLength = BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(offset + 24, 2));
            var flags = (OverflowEntryFlags)BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(offset + 26, 2));
            uint payloadChecksum = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(offset + 28, 4));
            offset += EntrySize;

            if (!seenBlobIds.Add(blobId))
            {
                error = $"Duplicate overflow blob ID detected: {blobId}.";
                return false;
            }

            if (totalLength < 0)
            {
                error = $"Overflow entry {blobId} has negative total length {totalLength}.";
                return false;
            }

            if (lastChunkLength > chunkPageSize)
            {
                error = $"Overflow entry {blobId} last chunk length ({lastChunkLength}) exceeds chunk page size ({chunkPageSize}).";
                return false;
            }

            entries.Add(new OverflowDirectoryEntry(
                blobId,
                totalLength,
                firstPageId,
                pageCount,
                lastChunkLength,
                payloadChecksum,
                flags));
        }

        directory = new OverflowDirectory(chunkPageSize, generation, entries);
        error = null;
        return true;
    }

    public static uint CalculateExpectedPageCount(long totalLength, uint usableChunkBytes)
    {
        if (totalLength < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(totalLength));
        }

        if (usableChunkBytes == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(usableChunkBytes));
        }

        if (totalLength == 0)
        {
            return 0;
        }

        return (uint)((totalLength + usableChunkBytes - 1) / usableChunkBytes);
    }

    public static OverflowDirectoryEntry? FindEntryByBlobId(OverflowDirectory directory, ulong blobId)
    {
        ArgumentNullException.ThrowIfNull(directory);
        return directory.Entries.FirstOrDefault(e => e.BlobId == blobId);
    }

    public static IReadOnlyList<string> VerifyDirectoryIntegrity(OverflowDirectory directory)
    {
        ArgumentNullException.ThrowIfNull(directory);
        var issues = new List<string>();
        var seenIds = new HashSet<ulong>();
        var seenFirstPages = new HashSet<uint>();

        foreach (OverflowDirectoryEntry entry in directory.Entries)
        {
            if (!seenIds.Add(entry.BlobId))
            {
                issues.Add($"Duplicate BlobId {entry.BlobId}.");
            }

            if (entry.TotalLength == 0 && entry.PageCount > 0)
            {
                issues.Add($"BlobId {entry.BlobId} has zero length but {entry.PageCount} allocated pages.");
            }

            if (entry.TotalLength > 0 && entry.PageCount == 0)
            {
                issues.Add($"BlobId {entry.BlobId} has length {entry.TotalLength} but zero allocated pages.");
            }

            if (entry.PageCount > 0 && entry.FirstPageId == 0)
            {
                issues.Add($"BlobId {entry.BlobId} references invalid FirstPageId 0.");
            }

            if (entry.FirstPageId != 0 && !seenFirstPages.Add(entry.FirstPageId))
            {
                issues.Add($"BlobId {entry.BlobId} shares FirstPageId {entry.FirstPageId} with another entry.");
            }

            uint expectedPages = CalculateExpectedPageCount(entry.TotalLength, directory.ChunkPageSize);
            if (entry.PageCount != expectedPages && (entry.Flags & OverflowEntryFlags.Compressed) == 0)
            {
                issues.Add($"BlobId {entry.BlobId} page count mismatch: stored {entry.PageCount}, expected {expectedPages}.");
            }

            if (entry.LastChunkLength > directory.ChunkPageSize)
            {
                issues.Add($"BlobId {entry.BlobId} LastChunkLength {entry.LastChunkLength} exceeds ChunkPageSize {directory.ChunkPageSize}.");
            }
        }

        return issues;
    }

    public static OverflowDirectory Compact(OverflowDirectory directory)
    {
        ArgumentNullException.ThrowIfNull(directory);
        List<OverflowDirectoryEntry> live = directory.Entries
            .Where(e => (e.Flags & OverflowEntryFlags.Orphaned) == 0)
            .OrderBy(e => e.BlobId)
            .ToList();

        return new OverflowDirectory(directory.ChunkPageSize, directory.Generation + 1, live);
    }

    public static int ComputeEncodedSize(OverflowDirectory directory)
    {
        ArgumentNullException.ThrowIfNull(directory);
        return HeaderSize + (directory.Entries.Count * EntrySize) + TrailerSize;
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

    private static void ValidateDirectoryForEncode(OverflowDirectory directory)
    {
        if (directory.ChunkPageSize < MinChunkPageSize || directory.ChunkPageSize > MaxChunkPageSize)
        {
            throw new ArgumentOutOfRangeException(
                nameof(directory),
                $"ChunkPageSize must be between {MinChunkPageSize} and {MaxChunkPageSize}.");
        }

        var seenIds = new HashSet<ulong>();
        foreach (OverflowDirectoryEntry entry in directory.Entries)
        {
            if (!seenIds.Add(entry.BlobId))
            {
                throw new ArgumentException($"Duplicate overflow blob ID {entry.BlobId}.", nameof(directory));
            }

            if (entry.TotalLength < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(directory), $"Blob {entry.BlobId} has negative length.");
            }

            if (entry.LastChunkLength > directory.ChunkPageSize)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(directory),
                    $"Blob {entry.BlobId} LastChunkLength exceeds ChunkPageSize.");
            }
        }
    }
}
