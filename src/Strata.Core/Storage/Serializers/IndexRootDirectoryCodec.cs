using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Strata.Core.Storage.Serializers;

public enum IndexKind : byte
{
    BTree = 1,
    Hash = 2,
    Inverted = 3,
    Bitmap = 4
}

public enum IndexKeyEncoding : byte
{
    BinaryLex = 1,
    Int64Signed = 2,
    Utf8NoCase = 3,
    Composite = 4
}

[Flags]
public enum IndexRootFlags : ushort
{
    None = 0,
    Unique = 1 << 0,
    Primary = 1 << 1,
    Clustered = 1 << 2,
    Invalid = 1 << 3,
    Rebuilding = 1 << 4
}

public sealed record IndexRootEntry(
    uint IndexId,
    uint TableId,
    string Name,
    IndexKind Kind,
    IndexKeyEncoding KeyEncoding,
    IndexRootFlags Flags,
    uint RootPageId,
    ushort TreeHeight,
    ulong EstimatedKeyCount,
    ulong LastUpdatedLsn);

public sealed record IndexRootDirectory(
    ulong DirectoryVersion,
    IReadOnlyList<IndexRootEntry> Entries);

public static class IndexRootDirectoryCodec
{
    public const uint Magic = 0x58444953u;
    public const ushort FormatVersion = 1;
    public const int HeaderSize = 20;
    public const int TrailerSize = 4;
    public const int MaxNameBytes = 256;
    public const ushort MaxBTreeHeight = 64;

    private const uint Crc32CPolynomial = 0x82F63B78u;

    public static byte[] Encode(IndexRootDirectory directory)
    {
        ArgumentNullException.ThrowIfNull(directory);
        ValidateForEncode(directory);

        int totalSize = CalculateEncodedSize(directory);
        byte[] buffer = new byte[totalSize];
        Span<byte> span = buffer;

        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(0, 4), Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(4, 2), FormatVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(6, 2), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(8, 4), (uint)directory.Entries.Count);
        BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(12, 8), directory.DirectoryVersion);

        int offset = HeaderSize;
        foreach (IndexRootEntry entry in directory.Entries)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(offset, 4), entry.IndexId);
            offset += 4;
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(offset, 4), entry.TableId);
            offset += 4;
            span[offset++] = (byte)entry.Kind;
            span[offset++] = (byte)entry.KeyEncoding;
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(offset, 2), (ushort)entry.Flags);
            offset += 2;
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(offset, 4), entry.RootPageId);
            offset += 4;
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(offset, 2), entry.TreeHeight);
            offset += 2;
            BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(offset, 8), entry.EstimatedKeyCount);
            offset += 8;
            BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(offset, 8), entry.LastUpdatedLsn);
            offset += 8;

            int nameBytes = Encoding.UTF8.GetByteCount(entry.Name);
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(offset, 2), (ushort)nameBytes);
            offset += 2;
            Encoding.UTF8.GetBytes(entry.Name, span.Slice(offset, nameBytes));
            offset += nameBytes;
        }

        uint checksum = ComputeChecksum(span.Slice(0, offset));
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(offset, TrailerSize), checksum);
        offset += TrailerSize;

        if (offset != totalSize)
        {
            throw new InvalidOperationException($"Encoded size mismatch: wrote {offset}, expected {totalSize}.");
        }

        return buffer;
    }

    public static IndexRootDirectory Decode(ReadOnlySpan<byte> buffer)
    {
        if (!TryDecode(buffer, out IndexRootDirectory? directory, out string? error) || directory is null)
        {
            throw new InvalidDataException(error ?? "Failed to decode index root directory.");
        }

        return directory;
    }

    public static bool TryDecode(ReadOnlySpan<byte> buffer, out IndexRootDirectory? directory, out string? error)
    {
        directory = null;
        if (buffer.Length < HeaderSize + TrailerSize)
        {
            error = $"Index root directory buffer too short ({buffer.Length} bytes).";
            return false;
        }

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(0, 4));
        if (magic != Magic)
        {
            error = $"Invalid index root directory magic: 0x{magic:X8}.";
            return false;
        }

        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(4, 2));
        if (version != FormatVersion)
        {
            error = $"Unsupported index root directory version: {version}.";
            return false;
        }

        uint entryCount = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(8, 4));
        ulong directoryVersion = BinaryPrimitives.ReadUInt64LittleEndian(buffer.Slice(12, 8));

        int payloadLength = buffer.Length - TrailerSize;
        uint storedChecksum = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(payloadLength, TrailerSize));
        uint actualChecksum = ComputeChecksum(buffer.Slice(0, payloadLength));
        if (storedChecksum != actualChecksum)
        {
            error = $"Index root directory checksum mismatch: stored 0x{storedChecksum:X8}, computed 0x{actualChecksum:X8}.";
            return false;
        }

        int offset = HeaderSize;
        var entries = new List<IndexRootEntry>();
        var seenIds = new HashSet<uint>();
        var seenTableNames = new HashSet<(uint TableId, string Name)>(new TableNameEqualityComparer());

        for (uint i = 0; i < entryCount; i++)
        {
            const int fixedEntryBytes = 36;
            if (offset + fixedEntryBytes > payloadLength)
            {
                error = $"Truncated index entry at index {i}.";
                return false;
            }

            uint indexId = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(offset, 4));
            offset += 4;
            uint tableId = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(offset, 4));
            offset += 4;
            var kind = (IndexKind)buffer[offset++];
            var encoding = (IndexKeyEncoding)buffer[offset++];
            var flags = (IndexRootFlags)BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(offset, 2));
            offset += 2;
            uint rootPageId = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(offset, 4));
            offset += 4;
            ushort treeHeight = BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(offset, 2));
            offset += 2;
            ulong keyCount = BinaryPrimitives.ReadUInt64LittleEndian(buffer.Slice(offset, 8));
            offset += 8;
            ulong lsn = BinaryPrimitives.ReadUInt64LittleEndian(buffer.Slice(offset, 8));
            offset += 8;
            ushort nameBytes = BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(offset, 2));
            offset += 2;

            if (!Enum.IsDefined(kind))
            {
                error = $"Unknown index kind {(byte)kind} for index {indexId}.";
                return false;
            }

            if (!Enum.IsDefined(encoding))
            {
                error = $"Unknown key encoding {(byte)encoding} for index {indexId}.";
                return false;
            }

            if (nameBytes == 0 || nameBytes > MaxNameBytes || offset + nameBytes > payloadLength)
            {
                error = $"Invalid index name length {nameBytes} for index {indexId}.";
                return false;
            }

            string name = Encoding.UTF8.GetString(buffer.Slice(offset, nameBytes));
            offset += nameBytes;

            if (string.IsNullOrWhiteSpace(name))
            {
                error = $"Index {indexId} has blank name.";
                return false;
            }

            if (!seenIds.Add(indexId) || !seenTableNames.Add((tableId, name)))
            {
                error = $"Duplicate index identity: id={indexId}, table={tableId}, name='{name}'.";
                return false;
            }

            entries.Add(new IndexRootEntry(
                indexId,
                tableId,
                name,
                kind,
                encoding,
                flags,
                rootPageId,
                treeHeight,
                keyCount,
                lsn));
        }

        if (offset != payloadLength)
        {
            error = $"Unexpected trailing bytes in index root directory: consumed {offset} of {payloadLength}.";
            return false;
        }

        directory = new IndexRootDirectory(directoryVersion, entries);
        error = null;
        return true;
    }

    public static IndexRootEntry? FindByName(IndexRootDirectory directory, uint tableId, string name)
    {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(name);
        return directory.Entries.FirstOrDefault(
            e => e.TableId == tableId && string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    public static IReadOnlyList<IndexRootEntry> FindByTableId(IndexRootDirectory directory, uint tableId)
    {
        ArgumentNullException.ThrowIfNull(directory);
        return directory.Entries.Where(e => e.TableId == tableId).ToList();
    }

    public static IndexRootDirectory UpsertEntry(IndexRootDirectory directory, IndexRootEntry entry)
    {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(entry);
        ValidateEntry(entry);

        List<IndexRootEntry> updated = directory.Entries.Where(e => e.IndexId != entry.IndexId).ToList();
        if (updated.Any(e => e.TableId == entry.TableId && string.Equals(e.Name, entry.Name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException($"Table {entry.TableId} already has an index named '{entry.Name}'.");
        }

        updated.Add(entry);
        return new IndexRootDirectory(directory.DirectoryVersion + 1, updated);
    }

    public static IndexRootDirectory RemoveEntry(IndexRootDirectory directory, uint indexId)
    {
        ArgumentNullException.ThrowIfNull(directory);
        List<IndexRootEntry> remaining = directory.Entries.Where(e => e.IndexId != indexId).ToList();
        if (remaining.Count == directory.Entries.Count)
        {
            return directory;
        }

        return new IndexRootDirectory(directory.DirectoryVersion + 1, remaining);
    }

    public static IReadOnlyList<string> ValidateConsistency(IndexRootDirectory directory)
    {
        ArgumentNullException.ThrowIfNull(directory);
        var issues = new List<string>();
        var clusteredByTable = new Dictionary<uint, uint>();

        foreach (IndexRootEntry entry in directory.Entries)
        {
            bool isInvalid = (entry.Flags & IndexRootFlags.Invalid) != 0;
            if (!isInvalid && entry.RootPageId == 0 && entry.EstimatedKeyCount > 0)
            {
                issues.Add($"Index '{entry.Name}' (id={entry.IndexId}) has {entry.EstimatedKeyCount} keys but RootPageId 0.");
            }

            if (entry.Kind == IndexKind.BTree && entry.TreeHeight > MaxBTreeHeight)
            {
                issues.Add($"B-Tree index '{entry.Name}' exceeds maximum height {MaxBTreeHeight} (actual {entry.TreeHeight}).");
            }

            if (entry.Kind == IndexKind.Hash && entry.TreeHeight > 1)
            {
                issues.Add($"Hash index '{entry.Name}' must have TreeHeight <= 1 (actual {entry.TreeHeight}).");
            }

            if ((entry.Flags & IndexRootFlags.Clustered) != 0)
            {
                if (clusteredByTable.TryGetValue(entry.TableId, out uint existingId))
                {
                    issues.Add($"Table {entry.TableId} has multiple clustered indexes: {existingId} and {entry.IndexId}.");
                }
                else
                {
                    clusteredByTable[entry.TableId] = entry.IndexId;
                }
            }
        }

        return issues;
    }

    public static int CalculateEncodedSize(IndexRootDirectory directory)
    {
        ArgumentNullException.ThrowIfNull(directory);
        int size = HeaderSize + TrailerSize;
        foreach (IndexRootEntry entry in directory.Entries)
        {
            size += 36 + Encoding.UTF8.GetByteCount(entry.Name);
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

    private static void ValidateForEncode(IndexRootDirectory directory)
    {
        var seenIds = new HashSet<uint>();
        var seenNames = new HashSet<(uint TableId, string Name)>(new TableNameEqualityComparer());

        foreach (IndexRootEntry entry in directory.Entries)
        {
            ValidateEntry(entry);
            if (!seenIds.Add(entry.IndexId) || !seenNames.Add((entry.TableId, entry.Name)))
            {
                throw new ArgumentException($"Duplicate index identity: id={entry.IndexId}, table={entry.TableId}, name='{entry.Name}'.", nameof(directory));
            }
        }
    }

    private static void ValidateEntry(IndexRootEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.Name))
        {
            throw new ArgumentException("Index name cannot be blank.", nameof(entry));
        }

        if (Encoding.UTF8.GetByteCount(entry.Name) > MaxNameBytes)
        {
            throw new ArgumentException($"Index name '{entry.Name}' exceeds {MaxNameBytes} UTF-8 bytes.", nameof(entry));
        }

        if (!Enum.IsDefined(entry.Kind) || !Enum.IsDefined(entry.KeyEncoding))
        {
            throw new ArgumentException($"Invalid kind or encoding for index '{entry.Name}'.", nameof(entry));
        }
    }

    private sealed class TableNameEqualityComparer : IEqualityComparer<(uint TableId, string Name)>
    {
        public bool Equals((uint TableId, string Name) x, (uint TableId, string Name) y) =>
            x.TableId == y.TableId && string.Equals(x.Name, y.Name, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((uint TableId, string Name) obj) =>
            HashCode.Combine(obj.TableId, StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Name));
    }
}
