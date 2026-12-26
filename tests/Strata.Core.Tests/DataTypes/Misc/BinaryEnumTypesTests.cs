using System;
using System.Collections.Generic;
using Strata.Core.Catalog;
using Strata.Core.DataTypes.Misc;
using Strata.Core.Engine;
using Strata.Core.Storage;
using Xunit;

namespace Strata.Core.Tests.DataTypes.Misc;

public sealed class BinaryEnumTypesTests
{
    [Fact]
    public void UuidGeneratorV4AndV7_ShouldGenerateMonotonicV7ExtractTimestampsAndValidateFormats()
    {
        UuidGeneratorV4AndV7 defaultGen = new();
        Guid v4a = defaultGen.GenerateV4();
        Guid v4b = defaultGen.GenerateV4();
        Assert.NotEqual(v4a, v4b);
        Assert.Equal(4, UuidGeneratorV4AndV7.GetVersion(v4a));
        Assert.Equal(UuidVariant.Rfc9562, UuidGeneratorV4AndV7.GetVariant(v4a));
        Assert.False(UuidGeneratorV4AndV7.TryExtractUnixTimestampMs(v4a, out _));

        long[] clockTicks = [1_735_000_000_000L, 1_735_000_000_000L, 1_734_999_999_990L, 1_735_000_000_005L];
        int tickIndex = 0;
        UuidGeneratorV4AndV7 scriptedGen = new(() => clockTicks[Math.Min(tickIndex++, clockTicks.Length - 1)]);

        Guid u0 = scriptedGen.GenerateV7();
        Guid u1 = scriptedGen.GenerateV7();
        Guid u2 = scriptedGen.GenerateV7();
        Guid u3 = scriptedGen.GenerateV7();

        Assert.True(UuidGeneratorV4AndV7.CompareBigEndian(u0, u1) < 0);
        Assert.True(UuidGeneratorV4AndV7.CompareBigEndian(u1, u2) < 0);
        Assert.True(UuidGeneratorV4AndV7.CompareBigEndian(u2, u3) < 0);
        Assert.True(UuidGeneratorV4AndV7.TryExtractUnixTimestampMs(u2, out long tsRegressed));
        Assert.Equal(1_735_000_000_000L, tsRegressed);
        Assert.True(UuidGeneratorV4AndV7.TryExtractUnixTimestampMs(u3, out long tsForward));
        Assert.Equal(1_735_000_000_005L, tsForward);

        UuidGeneratorV4AndV7 rolloverGen = new(() => 5_000_000L);
        IReadOnlyList<Guid> burst = rolloverGen.GenerateBatchV7(4500);
        Assert.Equal(4500, burst.Count);
        for (int i = 1; i < burst.Count; i++)
        {
            Assert.True(UuidGeneratorV4AndV7.CompareBigEndian(burst[i - 1], burst[i]) < 0);
        }
        Assert.True(UuidGeneratorV4AndV7.TryExtractUnixTimestampMs(burst[^1], out long bumpedMs));
        Assert.True(bumpedMs > 5_000_000L);

        byte[] bigEndian = UuidGeneratorV4AndV7.ToBigEndianBytes(u3);
        Assert.Equal(16, bigEndian.Length);
        Assert.Equal(u3, UuidGeneratorV4AndV7.FromBigEndianBytes(bigEndian));

        string canonical = UuidGeneratorV4AndV7.FormatCanonical(u3);
        Assert.Equal(u3, UuidGeneratorV4AndV7.Parse("urn:uuid:" + canonical, requiredVersion: 7));
        Assert.Equal(u3, UuidGeneratorV4AndV7.Parse(canonical.Replace("-", string.Empty)));
        Assert.Equal(u3, UuidGeneratorV4AndV7.Parse($"{{{canonical}}}"));
        Assert.Equal(u3, UuidGeneratorV4AndV7.Parse($"({canonical})"));
        Assert.True(UuidGeneratorV4AndV7.Inspect(UuidGeneratorV4AndV7.NilUuid).IsNil);
        Assert.True(UuidGeneratorV4AndV7.Inspect(UuidGeneratorV4AndV7.MaxUuid).IsMax);

        Assert.Throws<StrataStorageException>(() => { _ = scriptedGen.GenerateV7(-1L); });
        Assert.Throws<StrataStorageException>(() => { _ = scriptedGen.GenerateV7(0x0001_0000_0000_0000L); });
        Assert.Throws<StrataStorageException>(() => { _ = UuidGeneratorV4AndV7.Parse(canonical, requiredVersion: 4); });
        Assert.Throws<StrataStorageException>(() => { _ = UuidGeneratorV4AndV7.Parse("not-a-uuid"); });
        Assert.Throws<StrataStorageException>(() => { _ = UuidGeneratorV4AndV7.FromBigEndianBytes(new byte[15]); });
        Assert.Throws<StrataStorageException>(() => { _ = rolloverGen.GenerateBatchV7(-5); });
    }

    [Fact]
    public void BinaryBlobSliceCodec_ShouldFrameSliceOverlayChunkAndDetectCorruption()
    {
        Assert.Throws<StrataStorageException>(() => new BinaryBlobSliceCodec(0, 64));
        Assert.Throws<StrataStorageException>(() => new BinaryBlobSliceCodec(128, 256));

        BinaryBlobSliceCodec codec = new(maxBlobBytes: 1024, defaultChunkSize: 4);
        byte[] payload = [0x10, 0x20, 0x30, 0x40, 0x50, 0x60];

        byte[] framedChecked = codec.EncodeFramed(payload, includeChecksum: true);
        Assert.Equal(payload, codec.DecodeFramed(framedChecked));
        byte[] framedRaw = codec.EncodeFramed(payload, includeChecksum: false);
        Assert.Equal(payload, codec.DecodeFramed(framedRaw));

        byte[] nullFrame = codec.EncodeFramed(null);
        Assert.Null(codec.DecodeNullableFramed(nullFrame));
        Assert.Throws<StrataStorageException>(() => codec.DecodeFramed(nullFrame));

        byte[] tampered = (byte[])framedChecked.Clone();
        tampered[6] ^= 0xFF;
        Assert.Throws<StrataStorageException>(() => codec.DecodeFramed(tampered));
        Assert.Throws<StrataStorageException>(() => codec.DecodeFramed(new byte[] { 0x7F, 0x00 }));
        Assert.Throws<StrataStorageException>(() => codec.EncodeFramed(new byte[1025]));

        Assert.Equal(new byte[] { 0x20, 0x30, 0x40 }, BinaryBlobSliceCodec.Slice(payload, 1, 3));
        Assert.Equal(new byte[] { 0x20, 0x30 }, BinaryBlobSliceCodec.SqlSubstring(payload, 2, 2));
        Assert.Equal(new byte[] { 0x50, 0x60 }, BinaryBlobSliceCodec.SqlSubstring(payload, 5, 100));
        Assert.Empty(BinaryBlobSliceCodec.SqlSubstring(payload, 99, 5));

        byte[] overlaid = BinaryBlobSliceCodec.Overlay(payload, new byte[] { 0xAA, 0xBB, 0xCC }, oneBasedStart: 3, replacedLength: 2);
        Assert.Equal(new byte[] { 0x10, 0x20, 0xAA, 0xBB, 0xCC, 0x50, 0x60 }, overlaid);
        Assert.Equal((byte)0x30, BinaryBlobSliceCodec.GetByte(payload, 2));
        Assert.Equal(new byte[] { 0x10, 0xFF, 0x30, 0x40, 0x50, 0x60 }, BinaryBlobSliceCodec.SetByte(payload, 1, 0xFF));

        Assert.Equal(2, BinaryBlobSliceCodec.IndexOf(payload, new byte[] { 0x30, 0x40 }));
        Assert.Equal(-1, BinaryBlobSliceCodec.IndexOf(payload, new byte[] { 0x30, 0x41 }));
        Assert.True(BinaryBlobSliceCodec.CompareLexicographical(new byte[] { 0x01, 0x02 }, new byte[] { 0x01, 0xFF }) < 0);

        byte[] joined = codec.Concat(new byte[] { 0x01, 0x02 }, new byte[] { 0x03 });
        Assert.Equal(new byte[] { 0x01, 0x02, 0x03 }, joined);
        Assert.Throws<StrataStorageException>(() => codec.Concat(new byte[600], new byte[600]));

        IReadOnlyList<BlobSliceChunk> chunks = codec.SplitIntoChunks(payload);
        Assert.Equal(2, chunks.Count);
        Assert.Equal(payload, codec.ReassembleChunks(chunks));
        Assert.Throws<StrataStorageException>(() => codec.ReassembleChunks(new[] { chunks[1], chunks[0] }));

        Assert.Equal("\\x1020ab", BinaryBlobSliceCodec.ToPostgresHex(new byte[] { 0x10, 0x20, 0xAB }));
        Assert.Equal("X'1020AB'", BinaryBlobSliceCodec.ToSqlHexLiteral(new byte[] { 0x10, 0x20, 0xAB }));
        Assert.Equal(new byte[] { 0x10, 0x20, 0xAB }, BinaryBlobSliceCodec.ParseHex("X'1020ab'"));
        Assert.Equal(new byte[] { 0xDE, 0xAD }, BinaryBlobSliceCodec.ParseHex("\\xdead"));
        Assert.Throws<StrataStorageException>(() => BinaryBlobSliceCodec.ParseHex("X'ABC'"));
        Assert.Throws<StrataStorageException>(() => BinaryBlobSliceCodec.SqlSubstring(payload, 0, 2));
        Assert.Throws<StrataStorageException>(() => BinaryBlobSliceCodec.Overlay(payload, new byte[] { 1 }, 9, 1));
        Assert.Throws<StrataStorageException>(() => BinaryBlobSliceCodec.DecodeUtf8(new byte[] { 0xFF, 0xFE }));
    }

    [Fact]
    public void BitStringOperations_ShouldHandleArbitraryWidthsBitwiseOpsShiftsAndMasks()
    {
        BitStringValue b5 = BitStringOperations.FromBinaryString("B'10110'");
        BitStringValue hexBits = BitStringOperations.FromHexLiteral("X'A5'");
        Assert.Equal(5, b5.BitLength);
        Assert.Equal("10110", b5.ToBinaryString());
        Assert.Equal("B'10110'", b5.ToSqlLiteral());
        Assert.Equal("10100101", hexBits.ToBinaryString());
        Assert.Equal(4, BitStringOperations.PopCount(hexBits));
        Assert.Equal(0, BitStringOperations.LeadingZeros(hexBits));

        BitStringValue masked = BitStringOperations.FromBytes(new byte[] { 0xFF }, bitLength: 5);
        Assert.Equal(new byte[] { 0xF8 }, masked.ToByteArray());
        Assert.Equal("00000", BitStringOperations.Not(masked).ToBinaryString());
        Assert.Equal("01001", BitStringOperations.Not(b5).ToBinaryString());
        Assert.Equal(new byte[] { 0x48 }, BitStringOperations.Not(b5).ToByteArray());

        BitStringValue mask5 = BitStringOperations.FromBinaryString("11001");
        Assert.Equal("10000", BitStringOperations.And(b5, mask5).ToBinaryString());
        Assert.Equal("11111", BitStringOperations.Or(b5, mask5).ToBinaryString());
        Assert.Equal("01111", BitStringOperations.Xor(b5, mask5).ToBinaryString());
        Assert.Equal("11000", BitStringOperations.ShiftLeft(b5, 2).ToBinaryString());
        Assert.Equal("00101", BitStringOperations.ShiftRight(b5, 2).ToBinaryString());
        Assert.Equal("00000", BitStringOperations.ShiftLeft(b5, 10).ToBinaryString());

        BitStringValue concat = BitStringOperations.Concat(b5, BitStringOperations.FromBinaryString("0110101"));
        Assert.Equal(12, concat.BitLength);
        Assert.Equal("101100110101", concat.ToBinaryString());
        Assert.Equal("110011", BitStringOperations.Substring(concat, 3, 6).ToBinaryString());

        BitStringValue padded = BitStringOperations.CastToFixedBit(b5, 8);
        Assert.Equal("10110000", padded.ToBinaryString());
        BitStringValue truncated = BitStringOperations.CastToFixedBit(b5, 3, allowTruncate: true);
        Assert.Equal("101", truncated.ToBinaryString());
        Assert.Equal("10110", BitStringOperations.CastToVarBit(b5, 8).ToBinaryString());

        BitStringValue fromSigned = BitStringOperations.FromInt64(-3, 4);
        Assert.Equal("1101", fromSigned.ToBinaryString());
        Assert.Equal(13L, BitStringOperations.ToInt64(fromSigned, signExtend: false));
        Assert.Equal(-3L, BitStringOperations.ToInt64(fromSigned, signExtend: true));
        Assert.True(BitStringOperations.Compare(BitStringOperations.FromBinaryString("10"), BitStringOperations.FromBinaryString("100")) < 0);
        Assert.True(BitStringOperations.Compare(BitStringOperations.FromBinaryString("101"), BitStringOperations.FromBinaryString("10")) > 0);
        Assert.Equal(3, BitStringOperations.LeadingZeros(BitStringOperations.FromBinaryString("00010")));

        Assert.Throws<StrataStorageException>(() => BitStringOperations.FromBinaryString("B'102'"));
        Assert.Throws<StrataStorageException>(() => BitStringOperations.And(b5, hexBits));
        Assert.Throws<StrataStorageException>(() => BitStringOperations.CastToFixedBit(b5, 3, allowTruncate: false));
        Assert.Throws<StrataStorageException>(() => BitStringOperations.CastToVarBit(b5, 4));
        Assert.Throws<StrataStorageException>(() => BitStringOperations.ShiftLeft(b5, -1));
    }

    [Fact]
    public void EnumTypeRegistry_ShouldOrderByDeclarationRebalanceSortOrderAndPersistJson()
    {
        EnumTypeRegistry registry = new();
        SqlEnumTypeDefinition created = registry.CreateEnum("billing", "invoice_status", ["draft", "sent", "paid"]);
        Assert.Equal(1, registry.Count);
        Assert.Equal(3, created.Labels.Count);
        Assert.Equal("draft", registry.GetFirstLabel("billing", "invoice_status"));
        Assert.Equal("paid", registry.GetLastLabel("billing", "invoice_status"));

        Assert.Throws<StrataStorageException>(() => registry.CreateEnum("billing", "invoice_status", ["other"]));
        SqlEnumTypeDefinition idempotent = registry.CreateEnum("billing", "invoice_status", ["other"], ifNotExists: true);
        Assert.Equal(3, idempotent.Labels.Count);

        registry.AddValue("billing", "invoice_status", "review", beforeLabel: "sent");
        registry.AddValue("billing", "invoice_status", "archived", afterLabel: "paid");
        Assert.True(registry.CompareLabels("billing", "invoice_status", "review", "sent") < 0);
        Assert.True(registry.CompareLabels("billing", "invoice_status", "sent", "archived") < 0);

        for (int i = 0; i < 65; i++)
        {
            registry.AddValue("billing", "invoice_status", $"step_{i}", beforeLabel: "sent");
        }
        IReadOnlyList<string> range = registry.GetRange("billing", "invoice_status", "review", "sent");
        Assert.Equal(67, range.Count);
        Assert.Equal("review", range[0]);
        Assert.Equal("sent", range[^1]);

        int sentIdBefore = registry.EncodeLabelToId("billing", "invoice_status", "sent");
        registry.RenameValue("billing", "invoice_status", "sent", "dispatched");
        Assert.Equal(sentIdBefore, registry.EncodeLabelToId("billing", "invoice_status", "dispatched"));
        Assert.Equal("dispatched", registry.DecodeIdToLabel("billing", "invoice_status", sentIdBefore));
        Assert.False(registry.IsValidLabel("billing", "invoice_status", "sent"));

        string snapshot = registry.ExportJson();
        EnumTypeRegistry reloaded = EnumTypeRegistry.ImportJson(snapshot);
        Assert.Equal(1, reloaded.Count);
        Assert.Equal(sentIdBefore, reloaded.EncodeLabelToId("billing", "invoice_status", "dispatched"));
        Assert.True(reloaded.DropEnum("billing", "invoice_status"));
        Assert.False(reloaded.DropEnum("billing", "invoice_status", ifExists: true));

        Assert.Throws<StrataStorageException>(() => registry.AddValue("billing", "invoice_status", "x", beforeLabel: "draft", afterLabel: "dispatched"));
        Assert.Throws<StrataStorageException>(() => registry.CreateEnum("bad_dup", ["a", "a"]));
        Assert.Throws<StrataStorageException>(() => { _ = registry.EncodeLabelToId("billing", "invoice_status", "unknown"); });
        Assert.Throws<StrataStorageException>(() => EnumTypeRegistry.ImportJson("{invalid_json"));
    }

    [Fact]
    public void TypeCoercionMatrix_ShouldResolveSupertypesOperatorsAndRuntimeDbValues()
    {
        TypeCoercionMatrix matrix = new();

        Assert.True(matrix.CanCoerce(SqlTypeKind.Int32, SqlTypeKind.Decimal128, CoercionContext.Implicit));
        Assert.True(matrix.CanCoerce(SqlTypeKind.Date, SqlTypeKind.TimestampTz, CoercionContext.Implicit));
        Assert.False(matrix.CanCoerce(SqlTypeKind.Text, SqlTypeKind.Uuid, CoercionContext.Assignment));
        Assert.True(matrix.CanCoerce(SqlTypeKind.Text, SqlTypeKind.Uuid, CoercionContext.Explicit));
        Assert.False(matrix.CanCoerce(SqlTypeKind.Uuid, SqlTypeKind.Boolean, CoercionContext.Explicit));
        Assert.False(matrix.CanCoerce(SqlTypeKind.Int32, SqlTypeKind.Null, CoercionContext.Explicit));

        Assert.Equal(SqlTypeKind.Decimal128, matrix.ResolveCommonSupertypeOrThrow([SqlTypeKind.Int32, SqlTypeKind.Int64, SqlTypeKind.Decimal128]));
        Assert.Equal(SqlTypeKind.Timestamp, matrix.ResolveCommonSupertypeOrThrow([SqlTypeKind.Null, SqlTypeKind.Date, SqlTypeKind.Timestamp]));
        Assert.Equal(SqlTypeKind.Text, matrix.ResolveCommonSupertypeOrThrow([SqlTypeKind.Null, SqlTypeKind.Null]));
        Assert.False(matrix.TryResolveCommonSupertype([SqlTypeKind.Uuid, SqlTypeKind.Int64], out _));

        Assert.Equal(SqlTypeKind.Timestamp, matrix.ResolveBinaryOperatorResult("+", SqlTypeKind.Date, SqlTypeKind.Interval));
        Assert.Equal(SqlTypeKind.Interval, matrix.ResolveBinaryOperatorResult("-", SqlTypeKind.TimestampTz, SqlTypeKind.TimestampTz));
        Assert.Equal(SqlTypeKind.BitString, matrix.ResolveBinaryOperatorResult("&", SqlTypeKind.BitString, SqlTypeKind.BitString));
        Assert.Equal(SqlTypeKind.Blob, matrix.ResolveBinaryOperatorResult("||", SqlTypeKind.Blob, SqlTypeKind.Blob));
        Assert.Equal(SqlTypeKind.Boolean, matrix.ResolveBinaryOperatorResult("=", SqlTypeKind.Jsonb, SqlTypeKind.Jsonb));
        Assert.Throws<StrataStorageException>(() => { _ = matrix.ResolveBinaryOperatorResult("<", SqlTypeKind.Jsonb, SqlTypeKind.Jsonb); });
        Assert.Throws<StrataStorageException>(() => { _ = matrix.ResolveBinaryOperatorResult("+", SqlTypeKind.Uuid, SqlTypeKind.Uuid); });
        Assert.Throws<StrataStorageException>(() => { _ = matrix.ResolveBinaryOperatorResult("%", SqlTypeKind.Int32, SqlTypeKind.Float64); });

        DbValue coercedReal = matrix.CoerceDbValue(DbValue.FromInt(42), SqlTypeKind.Float64, CoercionContext.Implicit);
        Assert.Equal(ColumnType.Real, coercedReal.Type);
        Assert.Equal(42.0, coercedReal.RealValue, 6);

        DbValue coercedBool = matrix.CoerceDbValue(DbValue.FromText("true"), SqlTypeKind.Boolean, CoercionContext.Explicit);
        Assert.True(coercedBool.BoolValue);
        DbValue coercedNull = matrix.CoerceDbValue(DbValue.Null(ColumnType.Int), SqlTypeKind.Text, CoercionContext.Assignment);
        Assert.True(coercedNull.IsNull);
        Assert.Equal(ColumnType.Text, coercedNull.Type);

        Assert.Throws<StrataStorageException>(() => matrix.CoerceDbValue(DbValue.FromText("42"), SqlTypeKind.Int32, CoercionContext.Implicit));
        Assert.Throws<StrataStorageException>(() => matrix.CoerceDbValue(DbValue.FromInt(5_000_000_000L), SqlTypeKind.Int32, CoercionContext.Assignment));
        Assert.Throws<StrataStorageException>(() => matrix.CoerceDbValue(DbValue.FromReal(double.NaN), SqlTypeKind.Int64, CoercionContext.Assignment));
        Assert.Throws<StrataStorageException>(() => { _ = TypeCoercionMatrix.ToColumnType(SqlTypeKind.Uuid); });
    }
}
