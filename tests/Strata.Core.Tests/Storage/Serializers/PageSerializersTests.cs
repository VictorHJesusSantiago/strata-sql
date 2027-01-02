using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Strata.Core.Storage.Serializers;
using Xunit;

namespace Strata.Core.Tests.Storage.Serializers;

public sealed class PageSerializersTests
{
    [Fact]
    public void CatalogBinaryCodecV2_RoundTripsTablesColumnsAndUnicode()
    {
        var snapshot = new CatalogSnapshotV2(
            SchemaVersion: 42,
            CreatedUtcMs: 1_760_000_000_000L,
            Tables: new[]
            {
                new CatalogTableEntry(
                    TableId: 2,
                    Name: "orders_ñ",
                    RootPageId: 15,
                    Columns: new[]
                    {
                        new CatalogColumnEntry("total", CatalogColumnType.Double, CatalogColumnFlags.None, 1, "0.0"),
                        new CatalogColumnEntry("id", CatalogColumnType.Int64, CatalogColumnFlags.PrimaryKey | CatalogColumnFlags.Indexed, 0, null)
                    }),
                new CatalogTableEntry(
                    TableId: 1,
                    Name: "users",
                    RootPageId: 4,
                    Columns: new[]
                    {
                        new CatalogColumnEntry("email", CatalogColumnType.Text, CatalogColumnFlags.Unique, 0, null),
                        new CatalogColumnEntry("active", CatalogColumnType.Boolean, CatalogColumnFlags.None, 1, "true")
                    })
            });

        byte[] encoded = CatalogBinaryCodecV2.Encode(snapshot, sortTablesAndColumns: true);
        CatalogSnapshotV2 decoded = CatalogBinaryCodecV2.Decode(encoded);

        Assert.Equal(42UL, decoded.SchemaVersion);
        Assert.Equal(2, decoded.Tables.Count);
        Assert.Equal("users", decoded.Tables[0].Name);
        Assert.Equal("orders_ñ", decoded.Tables[1].Name);
        Assert.Equal("id", decoded.Tables[1].Columns[0].Name);
        Assert.Equal("0.0", decoded.Tables[1].Columns[1].DefaultLiteral);
        Assert.Null(decoded.Tables[0].Columns[0].DefaultLiteral);
    }

    [Fact]
    public void CatalogBinaryCodecV2_RejectsCorruptChecksumTrailingBytesAndDuplicates()
    {
        var snapshot = new CatalogSnapshotV2(
            1,
            1000,
            new[]
            {
                new CatalogTableEntry(1, "t1", 3, new[]
                {
                    new CatalogColumnEntry("a", CatalogColumnType.Int64, CatalogColumnFlags.PrimaryKey, 0)
                })
            });

        byte[] encoded = CatalogBinaryCodecV2.Encode(snapshot);

        byte[] badChecksum = (byte[])encoded.Clone();
        badChecksum[10] ^= 0xFF;
        Assert.False(CatalogBinaryCodecV2.TryDecode(badChecksum, out _, out string? checksumErr));
        Assert.Contains("checksum", checksumErr, StringComparison.OrdinalIgnoreCase);

        byte[] withTrailing = new byte[encoded.Length + 1];
        Array.Copy(encoded, withTrailing, encoded.Length);
        Assert.False(CatalogBinaryCodecV2.TryDecode(withTrailing, out _, out string? trailingErr));
        Assert.Contains("checksum", trailingErr, StringComparison.OrdinalIgnoreCase);

        byte[] badMagic = (byte[])encoded.Clone();
        badMagic[0] = 0x00;
        Assert.Throws<InvalidDataException>(() => CatalogBinaryCodecV2.Decode(badMagic));

        var duplicateTable = new CatalogSnapshotV2(
            1,
            1000,
            new[]
            {
                new CatalogTableEntry(1, "dup", 3, Array.Empty<CatalogColumnEntry>()),
                new CatalogTableEntry(2, "DUP", 4, Array.Empty<CatalogColumnEntry>())
            });
        Assert.Throws<ArgumentException>(() => CatalogBinaryCodecV2.Encode(duplicateTable));
    }

    [Fact]
    public void TablePageHeaderCodec_RoundTripsAndUpdatesFreeSpace()
    {
        TablePageHeader empty = TablePageHeaderCodec.CreateEmpty(
            pageId: 10,
            tableId: 3,
            kind: TablePageKind.Data,
            pageSize: 8192,
            flags: TablePageFlags.Checksummed | TablePageFlags.HasOverflow);

        TablePageHeader updated = TablePageHeaderCodec.UpdateFreeSpace(
            empty,
            newFreeStart: 96,
            newFreeEnd: 7900,
            newSlotCount: 4,
            newLsn: 555UL,
            pageSize: 8192);

        byte[] raw = TablePageHeaderCodec.EncodeToArray(updated, pageSize: 8192);
        Assert.Equal(TablePageHeaderCodec.HeaderSize, raw.Length);
        Assert.True(TablePageHeaderCodec.VerifyChecksum(raw));

        TablePageHeader decoded = TablePageHeaderCodec.Decode(raw, pageSize: 8192);
        Assert.Equal(10u, decoded.PageId);
        Assert.Equal(555UL, decoded.Lsn);
        Assert.Equal(4, decoded.SlotCount);
        Assert.Equal(7900 - 96, TablePageHeaderCodec.GetContiguousFreeBytes(decoded));

        raw[20] ^= 0x01;
        Assert.False(TablePageHeaderCodec.VerifyChecksum(raw));
        Assert.Throws<InvalidDataException>(() => TablePageHeaderCodec.Decode(raw, 8192));
    }

    [Fact]
    public void TablePageHeaderCodec_RejectsInvalidInvariants()
    {
        TablePageHeader badStart = TablePageHeaderCodec.CreateEmpty(1, 1, TablePageKind.Data) with
        {
            FreeSpaceStart = 12
        };
        Assert.False(TablePageHeaderCodec.ValidateInvariants(badStart, 8192, out string? startErr));
        Assert.NotNull(startErr);

        TablePageHeader selfLink = TablePageHeaderCodec.CreateEmpty(7, 1, TablePageKind.IndexLeaf) with
        {
            NextPageId = 7
        };
        Assert.Throws<ArgumentException>(() => TablePageHeaderCodec.EncodeToArray(selfLink));

        byte[] tooShort = new byte[16];
        Assert.False(TablePageHeaderCodec.TryDecode(tooShort, out _, out _));
    }

    [Fact]
    public void OverflowDirectoryCodec_RoundTripsVerifiesAndCompacts()
    {
        var dir = new OverflowDirectory(
            ChunkPageSize: 1024,
            Generation: 3,
            Entries: new[]
            {
                new OverflowDirectoryEntry(20, 2050, 100, 3, 2, 0xAABBCCDDu, OverflowEntryFlags.Pinned),
                new OverflowDirectoryEntry(10, 512, 200, 1, 512, 0x11223344u, OverflowEntryFlags.Orphaned),
                new OverflowDirectoryEntry(30, 0, 0, 0, 0, 0u, OverflowEntryFlags.None)
            });

        Assert.Empty(OverflowDirectoryCodec.VerifyDirectoryIntegrity(dir));

        byte[] bytes = OverflowDirectoryCodec.Encode(dir);
        OverflowDirectory decoded = OverflowDirectoryCodec.Decode(bytes);
        Assert.Equal(3, decoded.Entries.Count);
        Assert.Equal(100u, OverflowDirectoryCodec.FindEntryByBlobId(decoded, 20)?.FirstPageId);

        OverflowDirectory compacted = OverflowDirectoryCodec.Compact(decoded);
        Assert.Equal(4UL, compacted.Generation);
        Assert.Equal(2, compacted.Entries.Count);
        Assert.Equal(20UL, compacted.Entries[0].BlobId);
        Assert.Equal(30UL, compacted.Entries[1].BlobId);

        var corrupt = new OverflowDirectory(1024, 1, new[]
        {
            new OverflowDirectoryEntry(1, 5000, 50, 2, 100, 0u, OverflowEntryFlags.None)
        });
        IReadOnlyList<string> issues = OverflowDirectoryCodec.VerifyDirectoryIntegrity(corrupt);
        Assert.Contains(issues, msg => msg.Contains("page count mismatch", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void IndexRootDirectoryCodec_RoundTripsUpsertsRemovesAndValidates()
    {
        var initial = new IndexRootDirectory(
            DirectoryVersion: 1,
            Entries: new[]
            {
                new IndexRootEntry(1, 10, "pk_users", IndexKind.BTree, IndexKeyEncoding.Int64Signed,
                    IndexRootFlags.Primary | IndexRootFlags.Unique | IndexRootFlags.Clustered, 5, 3, 1000, 99)
            });

        var hashIndex = new IndexRootEntry(2, 10, "idx_users_email", IndexKind.Hash, IndexKeyEncoding.Utf8NoCase,
            IndexRootFlags.Unique, 12, 1, 1000, 105);

        IndexRootDirectory updated = IndexRootDirectoryCodec.UpsertEntry(initial, hashIndex);
        Assert.Equal(2UL, updated.DirectoryVersion);

        byte[] encoded = IndexRootDirectoryCodec.Encode(updated);
        IndexRootDirectory decoded = IndexRootDirectoryCodec.Decode(encoded);
        Assert.Equal(2, IndexRootDirectoryCodec.FindByTableId(decoded, 10).Count);
        Assert.NotNull(IndexRootDirectoryCodec.FindByName(decoded, 10, "IDX_USERS_EMAIL"));
        Assert.Empty(IndexRootDirectoryCodec.ValidateConsistency(decoded));

        var badClustered = new IndexRootDirectory(1, new[]
        {
            initial.Entries[0],
            hashIndex with { Flags = IndexRootFlags.Clustered, TreeHeight = 4 }
        });
        IReadOnlyList<string> issues = IndexRootDirectoryCodec.ValidateConsistency(badClustered);
        Assert.Equal(2, issues.Count);

        IndexRootDirectory afterRemove = IndexRootDirectoryCodec.RemoveEntry(decoded, 2);
        Assert.Single(afterRemove.Entries);
        Assert.Equal(3UL, afterRemove.DirectoryVersion);
    }

    [Fact]
    public void DatabaseMetadataFooter_TailReadWriteValidateAndCompareGeneration()
    {
        var dbId = Guid.NewGuid();
        var footer = new DatabaseFooterData(
            FormatVersion: DatabaseMetadataFooter.CurrentFormatVersion,
            PageSize: 4096,
            TotalPageCount: 8,
            CatalogRootPageId: 1,
            IndexRootDirectoryPageId: 2,
            OverflowDirectoryPageId: 3,
            LastCheckpointLsn: 1200,
            CreatedUtcMs: 1_700_000_000_000L,
            UpdatedUtcMs: 1_700_000_010_000L,
            DatabaseId: dbId,
            Flags: DatabaseFooterFlags.CleanShutdown | DatabaseFooterFlags.Checksummed,
            Generation: 5,
            Checksum: 0);

        byte[] fileImage = new byte[(8 * 4096) + DatabaseMetadataFooter.FooterSize];
        DatabaseMetadataFooter.WriteToTail(footer, fileImage);

        DatabaseFooterData read = DatabaseMetadataFooter.ReadFromTail(fileImage);
        Assert.Equal(dbId, read.DatabaseId);
        Assert.Equal(4096, read.PageSize);
        Assert.Equal(5UL, read.Generation);

        DatabaseFooterValidationResult valid = DatabaseMetadataFooter.Validate(read, fileImage.Length);
        Assert.True(valid.IsValid);
        Assert.Empty(valid.Errors);

        DatabaseFooterValidationResult wrongSize = DatabaseMetadataFooter.Validate(read, fileImage.Length - 16);
        Assert.False(wrongSize.IsValid);

        DatabaseFooterData newer = read with { Generation = 6 };
        Assert.True(DatabaseMetadataFooter.CompareGeneration(newer, read) > 0);

        fileImage[^10] ^= 0xFF;
        Assert.Throws<InvalidDataException>(() => DatabaseMetadataFooter.ReadFromTail(fileImage));
        Assert.False(DatabaseMetadataFooter.IsPowerOfTwoPageSize(3000));
        Assert.True(DatabaseMetadataFooter.IsPowerOfTwoPageSize(8192));
    }
}
