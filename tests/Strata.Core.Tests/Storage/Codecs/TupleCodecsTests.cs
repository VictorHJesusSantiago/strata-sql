using System;
using System.Collections.Generic;
using System.IO;
using Strata.Core.Catalog;
using Strata.Core.Engine;
using Strata.Core.Storage;
using Strata.Core.Storage.Codecs;
using Xunit;

namespace Strata.Core.Tests.Storage.Codecs;

public sealed class TupleCodecsTests : IDisposable
{
    private readonly string _tempDir;

    public TupleCodecsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"strata_b12_codecs_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void VarIntLeb128Serializer_ShouldRoundTripBoundariesZigZagStreamsAndRejectMalformedBytes()
    {
        ulong[] u64Boundaries =
        [
            0UL,
            1UL,
            127UL,
            128UL,
            16_383UL,
            16_384UL,
            uint.MaxValue,
            (1UL << 56) - 1UL,
            1UL << 56,
            ulong.MaxValue
        ];

        foreach (ulong value in u64Boundaries)
        {
            byte[] encoded = VarIntLeb128Serializer.EncodeUInt64(value);
            Assert.Equal(VarIntLeb128Serializer.GetEncodedLength(value), encoded.Length);
            ulong decoded = VarIntLeb128Serializer.ReadUInt64(encoded, out int bytesRead);
            Assert.Equal(value, decoded);
            Assert.Equal(encoded.Length, bytesRead);
            Assert.Equal(encoded.Length, VarIntLeb128Serializer.MeasureVarIntSpan(encoded));
        }

        long[] i64Samples = [0L, -1L, 1L, -2L, 63L, -64L, 64L, -65L, int.MinValue, int.MaxValue, long.MinValue, long.MaxValue];
        foreach (long sample in i64Samples)
        {
            byte[] encoded = VarIntLeb128Serializer.EncodeInt64(sample);
            Assert.Equal(VarIntLeb128Serializer.GetSignedEncodedLength(sample), encoded.Length);
            Assert.Equal(sample, VarIntLeb128Serializer.ReadInt64(encoded, out int readLen));
            Assert.Equal(encoded.Length, readLen);
        }

        int[] i32Samples = [0, -1, 1, -64, 63, int.MinValue, int.MaxValue];
        foreach (int sample in i32Samples)
        {
            byte[] encoded = VarIntLeb128Serializer.EncodeInt32(sample);
            Assert.Equal(VarIntLeb128Serializer.GetSignedEncodedLength(sample), encoded.Length);
            Assert.Equal(sample, VarIntLeb128Serializer.ReadInt32(encoded, out int readLen));
            Assert.Equal(encoded.Length, readLen);
        }

        Assert.Equal(5, VarIntLeb128Serializer.GetEncodedLength(uint.MaxValue));
        Assert.Equal(10, VarIntLeb128Serializer.GetEncodedLength(ulong.MaxValue));
        Assert.Equal(1, VarIntLeb128Serializer.GetSignedEncodedLength(-64L));
        Assert.Equal(2, VarIntLeb128Serializer.GetSignedEncodedLength(-65L));

        byte[] sequenceBytes = VarIntLeb128Serializer.EncodeSequenceUInt64([0UL, 128UL, 999_999UL, ulong.MaxValue]);
        ulong[] decodedSeq = VarIntLeb128Serializer.DecodeSequenceUInt64(sequenceBytes, 4, out int seqConsumed);
        Assert.Equal(sequenceBytes.Length, seqConsumed);
        Assert.Equal(new ulong[] { 0UL, 128UL, 999_999UL, ulong.MaxValue }, decodedSeq);

        byte[] payload = [0x11, 0x22, 0x33, 0x44];
        byte[] framed = new byte[16];
        int framedBytes = VarIntLeb128Serializer.WriteLengthPrefixedBytes(framed, payload);
        Assert.Equal(5, framedBytes);
        byte[] sliced = VarIntLeb128Serializer.ReadLengthPrefixedBytes(framed, out int consumedFramed).ToArray();
        Assert.Equal(5, consumedFramed);
        Assert.Equal(payload, sliced);

        using (MemoryStream ms = new())
        {
            Assert.Equal(1, VarIntLeb128Serializer.WriteToStream(ms, 42UL));
            Assert.Equal(3, VarIntLeb128Serializer.WriteToStream(ms, 300_000UL));
            ms.Position = 0;
            Assert.Equal(42UL, VarIntLeb128Serializer.ReadFromStream(ms, out int s1));
            Assert.Equal(1, s1);
            Assert.Equal(300_000UL, VarIntLeb128Serializer.ReadFromStream(ms, out int s2));
            Assert.Equal(3, s2);
            StrataStorageException eofEx = Assert.Throws<StrataStorageException>(() => { _ = VarIntLeb128Serializer.ReadFromStream(ms, out _); });
            Assert.Equal("ST6002", eofEx.Code);
        }

        byte[] truncated = [0x80, 0x80];
        Assert.Equal(VarIntDecodeStatus.Truncated, VarIntLeb128Serializer.TryReadUInt64(truncated, out _, out _));
        Assert.Equal(VarIntDecodeStatus.Truncated, VarIntLeb128Serializer.TryReadUInt64(Array.Empty<byte>(), out _, out _));

        byte[] overlong = [0x81, 0x80, 0x00];
        Assert.Equal(VarIntDecodeStatus.NonCanonicalOverlong, VarIntLeb128Serializer.TryReadUInt64(overlong, out _, out _, rejectOverlong: true));
        Assert.Equal(VarIntDecodeStatus.Success, VarIntLeb128Serializer.TryReadUInt64(overlong, out ulong nonCanonicalVal, out int nonCanonicalBytes, rejectOverlong: false));
        Assert.Equal(1UL, nonCanonicalVal);
        Assert.Equal(3, nonCanonicalBytes);

        byte[] overflow64 = [0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x02];
        byte[] overflow32 = [0x80, 0x80, 0x80, 0x80, 0x10];
        byte[] continuation32 = [0x80, 0x80, 0x80, 0x80, 0x80];
        Assert.Equal(VarIntDecodeStatus.Overflow, VarIntLeb128Serializer.TryReadUInt64(overflow64, out _, out _));
        Assert.Equal(VarIntDecodeStatus.Overflow, VarIntLeb128Serializer.TryReadUInt32(overflow32, out _, out _));
        Assert.Equal(VarIntDecodeStatus.Overflow, VarIntLeb128Serializer.TryReadUInt32(continuation32, out _, out _));

        byte[] tinyDest = new byte[1];
        Assert.False(VarIntLeb128Serializer.TryWriteUInt64(tinyDest, 300UL, out int zeroWritten));
        Assert.Equal(0, zeroWritten);
        Assert.Equal("ST6001", Assert.Throws<StrataStorageException>(() => { _ = VarIntLeb128Serializer.WriteUInt64(tinyDest, 300UL); }).Code);
        Assert.Equal("ST6004", Assert.Throws<StrataStorageException>(() => { _ = VarIntLeb128Serializer.ReadUInt64(overlong, out _); }).Code);
        Assert.Equal("ST6008", Assert.Throws<StrataStorageException>(() => { _ = VarIntLeb128Serializer.ReadLengthPrefixedBytes(framed, out _, maxPayloadLength: 2); }).Code);
    }

    [Fact]
    public void NullBitmapPacker_ShouldPackUnpackScanBitsAndRejectDirtyTailBits()
    {
        Assert.Equal(0, NullBitmapPacker.GetRequiredByteCount(0));
        Assert.Equal(1, NullBitmapPacker.GetRequiredByteCount(1));
        Assert.Equal(1, NullBitmapPacker.GetRequiredByteCount(8));
        Assert.Equal(2, NullBitmapPacker.GetRequiredByteCount(9));
        Assert.Equal((byte)0x1F, NullBitmapPacker.GetLastByteValidMask(5));
        Assert.Equal((byte)0xFF, NullBitmapPacker.GetLastByteValidMask(16));

        bool[] flags = [true, false, false, true, false, true, false, false, true, false, true, false, true];
        byte[] bitmap = NullBitmapPacker.Pack(flags);
        Assert.Equal(2, bitmap.Length);
        Assert.Equal(flags, NullBitmapPacker.Unpack(bitmap, flags.Length));
        Assert.Equal("1001010010101", NullBitmapPacker.FormatBitMask(bitmap, flags.Length));

        NullBitmapSummary summary = NullBitmapPacker.Summarize(bitmap, flags.Length);
        Assert.Equal(6, summary.NullCount);
        Assert.Equal(7, summary.NonNullCount);
        Assert.True(summary.HasAnyNull);
        Assert.False(summary.AreAllNull);

        Assert.True(NullBitmapPacker.IsNull(bitmap, 0, flags.Length));
        Assert.False(NullBitmapPacker.IsNull(bitmap, 1, flags.Length));
        Assert.True(NullBitmapPacker.IsNull(bitmap, 12, flags.Length));

        Assert.Equal(0, NullBitmapPacker.FindNextNullColumn(bitmap, flags.Length, 0));
        Assert.Equal(3, NullBitmapPacker.FindNextNullColumn(bitmap, flags.Length, 1));
        Assert.Equal(8, NullBitmapPacker.FindNextNullColumn(bitmap, flags.Length, 6));
        Assert.Equal(-1, NullBitmapPacker.FindNextNullColumn(bitmap, flags.Length, 13));
        Assert.Equal(1, NullBitmapPacker.FindNextNonNullColumn(bitmap, flags.Length, 0));
        Assert.Equal(11, NullBitmapPacker.FindNextNonNullColumn(bitmap, flags.Length, 10));

        NullBitmapPacker.SetNull(bitmap, 1, flags.Length, true);
        NullBitmapPacker.SetNull(bitmap, 12, flags.Length, false);
        Assert.True(NullBitmapPacker.IsNull(bitmap, 1, flags.Length));
        Assert.False(NullBitmapPacker.IsNull(bitmap, 12, flags.Length));

        byte[] maskA = NullBitmapPacker.Pack([true, false, true, false, false]);
        byte[] maskB = NullBitmapPacker.Pack([false, true, true, false, false]);
        Assert.Equal(new bool[] { true, true, true, false, false }, NullBitmapPacker.Unpack(NullBitmapPacker.CombineOr(maskA, maskB, 5), 5));
        Assert.Equal(new bool[] { false, false, true, false, false }, NullBitmapPacker.Unpack(NullBitmapPacker.CombineAnd(maskA, maskB, 5), 5));

        DbValue[] rowVals = [DbValue.FromInt(1), DbValue.Null(ColumnType.Text), DbValue.FromBool(true)];
        byte[] fromValues = NullBitmapPacker.PackFromValues(rowVals);
        Assert.Equal(new bool[] { false, true, false }, NullBitmapPacker.Unpack(fromValues, 3));
        Assert.True(NullBitmapPacker.AreAllNull(NullBitmapPacker.Pack([true, true, true]), 3));
        Assert.False(NullBitmapPacker.AreAllNull(Array.Empty<byte>(), 0));

        byte[] dirtyTail = [0x80];
        Assert.Equal("ST6023", Assert.Throws<StrataStorageException>(() => NullBitmapPacker.Validate(dirtyTail, 5)).Code);
        Assert.Equal("ST6022", Assert.Throws<StrataStorageException>(() => NullBitmapPacker.Validate(new byte[2], 5)).Code);
        Assert.Equal("ST6025", Assert.Throws<StrataStorageException>(() => NullBitmapPacker.IsNull(maskA, 5, 5)).Code);
        Assert.Equal("ST6020", Assert.Throws<StrataStorageException>(() => NullBitmapPacker.GetRequiredByteCount(-1)).Code);
    }

    [Fact]
    public void FixedWidthSlotLayout_ShouldAlignPackReorderAndReadWriteAtConstantOffsets()
    {
        TableSchema mixedNumericSchema = new(
            "metrics",
            [
                new ColumnDefinition("flag_a", ColumnType.Bool, IsNullable: false),
                new ColumnDefinition("metric_id", ColumnType.Int, IsPrimaryKey: true, IsNullable: false),
                new ColumnDefinition("flag_b", ColumnType.Bool, IsNullable: true),
                new ColumnDefinition("tenant_id", ColumnType.Int, IsNullable: false),
                new ColumnDefinition("flag_c", ColumnType.Bool, IsNullable: true),
                new ColumnDefinition("score", ColumnType.Real, IsNullable: true)
            ],
            FirstDataPageId: 1);

        FixedWidthLayoutPlan naturalPlan = FixedWidthSlotLayout.BuildLayout(
            mixedNumericSchema,
            SlotAlignmentMode.Natural,
            reorderForOptimalPacking: false);
        FixedWidthLayoutPlan reorderedPlan = FixedWidthSlotLayout.BuildLayout(
            mixedNumericSchema,
            SlotAlignmentMode.Natural,
            reorderForOptimalPacking: true);
        FixedWidthLayoutPlan packedPlan = FixedWidthSlotLayout.BuildLayout(
            mixedNumericSchema,
            SlotAlignmentMode.Packed,
            reorderForOptimalPacking: false);

        Assert.True(naturalPlan.IsFullyFixedWidth);
        Assert.Equal(48, naturalPlan.TotalFixedSlotSize);
        Assert.Equal(20, naturalPlan.AlignmentPaddingBytes);
        Assert.Equal(40, reorderedPlan.TotalFixedSlotSize);
        Assert.Equal(12, reorderedPlan.AlignmentPaddingBytes);
        Assert.Equal(0, packedPlan.AlignmentPaddingBytes);
        Assert.Equal(28, packedPlan.TotalFixedSlotSize);
        Assert.True(FixedWidthSlotLayout.ComputeRowsPerPage(reorderedPlan) > FixedWidthSlotLayout.ComputeRowsPerPage(naturalPlan));

        byte[] slot = new byte[reorderedPlan.TotalFixedSlotSize];
        DbValue[] inputRow =
        [
            DbValue.FromBool(true),
            DbValue.FromInt(-9876543210123L),
            DbValue.Null(ColumnType.Bool),
            DbValue.FromInt(1002L),
            DbValue.FromBool(false),
            DbValue.FromReal(3.1415926535)
        ];

        FixedWidthSlotLayout.WriteFixedTuple(reorderedPlan, inputRow, slot);
        DbValue[] readBack = FixedWidthSlotLayout.ReadFixedTuple(reorderedPlan, slot);
        Assert.Equal(inputRow, readBack);
        Assert.Equal(inputRow[1], FixedWidthSlotLayout.ReadFixedColumn(reorderedPlan, slot, 1));
        Assert.True(FixedWidthSlotLayout.ReadFixedColumn(reorderedPlan, slot, 2).IsNull);

        FixedWidthSlotLayout.UpdateFixedColumnInPlace(reorderedPlan, slot, 2, DbValue.FromBool(false));
        Assert.False(FixedWidthSlotLayout.ReadFixedColumn(reorderedPlan, slot, 2).BoolValue);
        FixedWidthSlotLayout.UpdateFixedColumnInPlace(reorderedPlan, slot, 5, DbValue.Null(ColumnType.Real));
        Assert.True(FixedWidthSlotLayout.ReadFixedColumn(reorderedPlan, slot, 5).IsNull);

        TableSchema withCharSchema = new(
            "codes",
            [
                new ColumnDefinition("id", ColumnType.Int, IsPrimaryKey: true, IsNullable: false),
                new ColumnDefinition("iso_code", ColumnType.Text, IsNullable: false)
            ],
            FirstDataPageId: 1);

        Dictionary<string, int> fixedWidths = new(StringComparer.OrdinalIgnoreCase) { ["iso_code"] = 8 };
        FixedWidthLayoutPlan charPlan = FixedWidthSlotLayout.BuildLayout(
            withCharSchema,
            SlotAlignmentMode.Natural,
            reorderForOptimalPacking: true,
            VariableTextHandling.RejectVariableColumns,
            fixedWidths);

        byte[] charBuf = new byte[charPlan.TotalFixedSlotSize];
        FixedWidthSlotLayout.WriteFixedTuple(charPlan, [DbValue.FromInt(77), DbValue.FromText("BR-SP")], charBuf);
        Assert.Equal("BR-SP", FixedWidthSlotLayout.ReadFixedColumn(charPlan, charBuf, 1).TextValue);

        FixedWidthLayoutPlan ptrPlan = FixedWidthSlotLayout.BuildLayout(
            withCharSchema,
            SlotAlignmentMode.Natural,
            reorderForOptimalPacking: false,
            VariableTextHandling.InlinePointerSlot);
        Assert.False(ptrPlan.IsFullyFixedWidth);
        Assert.Equal(FixedWidthSlotLayout.InlinePointerSlotBytes, ptrPlan.GetLogicalColumn("iso_code").ByteWidth);

        Assert.Equal("ST6041", Assert.Throws<StrataStorageException>(() => FixedWidthSlotLayout.BuildLayout(withCharSchema, variableTextHandling: VariableTextHandling.RejectVariableColumns)).Code);
        Assert.Equal("ST6047", Assert.Throws<StrataStorageException>(() => FixedWidthSlotLayout.WriteFixedTuple(charPlan, [DbValue.FromInt(1), DbValue.FromText("TOO-LONG-STRING")], charBuf)).Code);
        Assert.Equal("ST6043", Assert.Throws<StrataStorageException>(() => FixedWidthSlotLayout.UpdateFixedColumnInPlace(charPlan, charBuf, 0, DbValue.Null(ColumnType.Int))).Code);
    }

    [Fact]
    public void RowTupleBinaryCodec_ShouldEncodeProjectCheckIntegrityAndValidateErrors()
    {
        TableSchema schema = CreateCustomerSchema();
        RowTupleBinaryCodec compactCodec = new(new TupleCodecOptions(OmitNullBitmapWhenNoNulls: true, CompactSignedInts: true, AppendChecksum: false));
        RowTupleBinaryCodec checkedCodec = new(new TupleCodecOptions(OmitNullBitmapWhenNoNulls: false, CompactSignedInts: false, AppendChecksum: true));

        DbValue[] denseRow =
        [
            DbValue.FromInt(42),
            DbValue.FromText("Ana Júlia — 🚀"),
            DbValue.FromReal(1250.75),
            DbValue.FromBool(true)
        ];

        byte[] denseBytes = compactCodec.Encode(schema, denseRow);
        Assert.Equal(compactCodec.EstimateEncodedSize(schema, denseRow), denseBytes.Length);
        EncodedTupleInfo denseInfo = RowTupleBinaryCodec.InspectHeader(denseBytes);
        Assert.Equal(RowTupleBinaryCodec.CurrentFormatVersion, denseInfo.Version);
        Assert.False(denseInfo.HasNullBitmap);
        Assert.True(denseInfo.UsesCompactInts);
        Assert.False(denseInfo.HasChecksum);
        Assert.Equal(denseRow, compactCodec.Decode(schema, denseBytes));

        DbValue[] sparseRow =
        [
            DbValue.FromInt(long.MinValue),
            DbValue.Null(ColumnType.Text),
            DbValue.FromReal(-0.0),
            DbValue.FromBool(false)
        ];

        byte[] sparseBytes = checkedCodec.Encode(schema, sparseRow);
        EncodedTupleInfo sparseInfo = RowTupleBinaryCodec.InspectHeader(sparseBytes);
        Assert.True(sparseInfo.HasNullBitmap);
        Assert.False(sparseInfo.UsesCompactInts);
        Assert.True(sparseInfo.HasChecksum);
        Assert.Equal(sparseRow, checkedCodec.Decode(schema, sparseBytes));

        Assert.Equal(denseRow[2], compactCodec.DecodeColumn(schema, denseBytes, 2));
        Assert.True(checkedCodec.DecodeColumn(schema, sparseBytes, 1).IsNull);

        DbValue[] projected = compactCodec.DecodeProjection(schema, denseBytes, [3, 1, 3, 0]);
        Assert.Equal(4, projected.Length);
        Assert.Equal(denseRow[3], projected[0]);
        Assert.Equal(denseRow[1], projected[1]);
        Assert.Equal(denseRow[3], projected[2]);
        Assert.Equal(denseRow[0], projected[3]);
        Assert.Empty(compactCodec.DecodeProjection(schema, denseBytes, Array.Empty<int>()));

        byte[] shortDest = new byte[denseBytes.Length - 1];
        Assert.False(compactCodec.TryEncode(schema, denseRow, shortDest, out int notWritten));
        Assert.Equal(0, notWritten);
        byte[] exactDest = new byte[denseBytes.Length];
        Assert.True(compactCodec.TryEncode(schema, denseRow, exactDest, out int exactWritten));
        Assert.Equal(denseBytes.Length, exactWritten);
        Assert.Equal(denseBytes, exactDest);

        byte[] tampered = (byte[])sparseBytes.Clone();
        tampered[sparseInfo.PayloadOffset] ^= 0x55;
        Assert.Equal("ST6065", Assert.Throws<StrataStorageException>(() => checkedCodec.Decode(schema, tampered)).Code);

        byte[] badMagic = (byte[])denseBytes.Clone();
        badMagic[0] = 0x99;
        Assert.Equal("ST6062", Assert.Throws<StrataStorageException>(() => compactCodec.Decode(schema, badMagic)).Code);

        byte[] trailingJunk = new byte[denseBytes.Length + 2];
        denseBytes.CopyTo(trailingJunk, 0);
        Assert.Equal("ST6064", Assert.Throws<StrataStorageException>(() => compactCodec.Decode(schema, trailingJunk)).Code);

        Assert.Equal("ST6061", Assert.Throws<StrataStorageException>(() => compactCodec.Encode(schema, [DbValue.Null(ColumnType.Int), denseRow[1], denseRow[2], denseRow[3]])).Code);
        Assert.Equal("ST6067", Assert.Throws<StrataStorageException>(() => compactCodec.DecodeColumn(schema, denseBytes, 4)).Code);
    }

    [Fact]
    public void StorageFormatUpgrader_ShouldMigrateJsonToBinaryPreserveSlotsRollbackAndUpgradeDatabase()
    {
        TableSchema schema = CreateCustomerSchema();
        RowTupleBinaryCodec binaryCodec = new(new TupleCodecOptions(OmitNullBitmapWhenNoNulls: true, CompactSignedInts: true, AppendChecksum: false));
        RowTupleBinaryCodec checkedCodec = new(new TupleCodecOptions(OmitNullBitmapWhenNoNulls: true, CompactSignedInts: true, AppendChecksum: true));

        DbValue[] row0 = [DbValue.FromInt(1), DbValue.FromText("Alice Santos"), DbValue.FromReal(99.5), DbValue.FromBool(true)];
        DbValue[] row1 = [DbValue.FromInt(2), DbValue.FromText("Bruno Costa"), DbValue.Null(ColumnType.Real), DbValue.FromBool(false)];
        DbValue[] row2 = [DbValue.FromInt(3), DbValue.FromText("Carla Lima"), DbValue.FromReal(540.0), DbValue.FromBool(true)];

        byte[] json0 = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(row0);
        byte[] json1 = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(row1);
        byte[] json2 = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(row2);

        Assert.Equal(StorageRecordFormat.LegacyJsonV1, StorageFormatUpgrader.DetectRecordFormat(json0));
        RecordUpgradeResult recUpgrade = StorageFormatUpgrader.UpgradeRecord(schema, json0, binaryCodec);
        Assert.False(recUpgrade.AlreadyAtTarget);
        Assert.True(recUpgrade.BytesAfter < recUpgrade.BytesBefore);
        Assert.Equal(StorageRecordFormat.CompactBinaryV2, StorageFormatUpgrader.DetectRecordFormat(recUpgrade.UpgradedBytes));

        RecordUpgradeResult idempotentRec = StorageFormatUpgrader.UpgradeRecord(schema, recUpgrade.UpgradedBytes, binaryCodec);
        Assert.True(idempotentRec.AlreadyAtTarget);
        RecordUpgradeResult toCheckedRec = StorageFormatUpgrader.UpgradeRecord(schema, recUpgrade.UpgradedBytes, checkedCodec);
        Assert.False(toCheckedRec.AlreadyAtTarget);
        Assert.Equal(StorageRecordFormat.CompactBinaryCheckedV2, StorageFormatUpgrader.DetectRecordFormat(toCheckedRec.UpgradedBytes));

        SlottedPage page = SlottedPage.InitializeNew();
        Assert.True(page.TryInsert(json0, out int slot0));
        Assert.True(page.TryInsert(json1, out int slot1));
        Assert.True(page.TryInsert(json2, out int slot2));
        Assert.True(page.DeleteRecord(slot1));
        int freeBefore = page.FreeSpaceBytes;

        byte[] snapshotBeforeDryRun = (byte[])page.RawBytes.Clone();
        PageUpgradeReport dryReport = StorageFormatUpgrader.UpgradeSlottedPage(schema, page, binaryCodec, dryRun: true, pageId: 1);
        Assert.Equal(2, dryReport.UpgradedCount);
        Assert.Equal(snapshotBeforeDryRun, page.RawBytes);

        PageUpgradeReport liveReport = StorageFormatUpgrader.UpgradeSlottedPage(schema, page, binaryCodec, compactAfterUpgrade: true, dryRun: false, pageId: 1);
        Assert.Equal(2, liveReport.LiveRecordsScanned);
        Assert.Equal(2, liveReport.UpgradedCount);
        Assert.Equal(0, liveReport.AlreadyCurrentCount);
        Assert.True(liveReport.BytesAfter < liveReport.BytesBefore);
        Assert.True(page.FreeSpaceBytes > freeBefore);
        Assert.False(page.TryGetRecord(slot1, out _));
        Assert.True(page.TryGetRecord(slot0, out ReadOnlySpan<byte> v2Slot0));
        Assert.Equal(row0, binaryCodec.Decode(schema, v2Slot0));
        Assert.True(page.TryGetRecord(slot2, out ReadOnlySpan<byte> v2Slot2));
        Assert.Equal(row2, binaryCodec.Decode(schema, v2Slot2));

        SlottedPage corruptPage = SlottedPage.InitializeNew();
        Assert.True(corruptPage.TryInsert(json0, out _));
        Assert.True(corruptPage.TryInsert(new byte[] { 0x01, 0x02, 0x03 }, out _));
        byte[] corruptSnapshot = (byte[])corruptPage.RawBytes.Clone();
        Assert.Equal("ST6080", Assert.Throws<StrataStorageException>(() => StorageFormatUpgrader.UpgradeSlottedPage(schema, corruptPage, binaryCodec)).Code);
        Assert.Equal(corruptSnapshot, corruptPage.RawBytes);

        string dbPath = Path.Combine(_tempDir, "upgrade.strata");
        using (StrataDatabase db = StrataDatabase.OpenOrCreate(dbPath))
        {
            db.CreateTable(schema.Name, schema.Columns);
            db.InsertRow(schema.Name, row0);
            db.InsertRow(schema.Name, row1);
            db.InsertRow(schema.Name, row2);
        }

        using (PageManager pm = PageManager.OpenOrCreate(dbPath))
        {
            SchemaCatalog catalog = SchemaCatalog.LoadFrom(pm);
            DatabaseUpgradeReport dbUpgrade = StorageFormatUpgrader.UpgradeDatabase(pm, catalog, checkedCodec, dryRun: false);
            Assert.Equal(3, dbUpgrade.RecordsUpgraded);
            Assert.Equal(0, dbUpgrade.RecordsAlreadyCurrent);
            Assert.True(dbUpgrade.TotalBytesAfter < dbUpgrade.TotalBytesBefore);
            Assert.Contains("[APLICADO]", StorageFormatUpgrader.FormatUpgradeSummary(dbUpgrade));

            DatabaseUpgradeReport secondPass = StorageFormatUpgrader.UpgradeDatabase(pm, catalog, checkedCodec, dryRun: false);
            Assert.Equal(0, secondPass.RecordsUpgraded);
            Assert.Equal(3, secondPass.RecordsAlreadyCurrent);

            byte[] headerBuf = new byte[PageManager.PageSize];
            pm.ReadPage(new PageId(0), headerBuf);
            FileHeaderInfo headerBefore = StorageFormatUpgrader.InspectFileHeader(headerBuf);
            Assert.True(headerBefore.IsChecksumValid);
            Assert.Equal(1, headerBefore.FormatVersion);

            FileHeaderInfo migratedHeader = StorageFormatUpgrader.MigrateFileHeaderVersion(headerBuf, 2);
            Assert.True(migratedHeader.IsChecksumValid);
            Assert.Equal(2, migratedHeader.FormatVersion);

            headerBuf[10] ^= 0xFF;
            Assert.Equal("ST6089", Assert.Throws<StrataStorageException>(() => StorageFormatUpgrader.MigrateFileHeaderVersion(headerBuf, 3)).Code);
        }
    }

    private static TableSchema CreateCustomerSchema()
    {
        return new TableSchema(
            "customers",
            [
                new ColumnDefinition("id", ColumnType.Int, IsPrimaryKey: true, IsNullable: false),
                new ColumnDefinition("name", ColumnType.Text, IsNullable: true),
                new ColumnDefinition("balance", ColumnType.Real, IsNullable: true),
                new ColumnDefinition("active", ColumnType.Bool, IsNullable: false)
            ],
            FirstDataPageId: 1);
    }
}
