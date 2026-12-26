using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using Strata.Core.Catalog;
using Strata.Core.DataTypes.Decimal;
using Strata.Core.DataTypes.Misc;
using Strata.Core.DataTypes.Temporal;
using Strata.Core.Engine;
using Strata.Core.Functions.Conversion;
using Strata.Core.Storage;
using Xunit;

namespace Strata.Core.Tests.Functions.Conversion;

public sealed class ConversionFunctionsTests
{
    [Fact]
    public void ConditionalCaseEvaluator_ShouldEnforceThreeValuedLogicAndShortCircuitSearchedCase()
    {
        ConditionalCaseEvaluator evaluator = new();

        Assert.Equal(SqlTriState.False, ConditionalCaseEvaluator.And(SqlTriState.False, SqlTriState.Unknown));
        Assert.Equal(SqlTriState.Unknown, ConditionalCaseEvaluator.And(SqlTriState.True, SqlTriState.Unknown));
        Assert.Equal(SqlTriState.True, ConditionalCaseEvaluator.Or(SqlTriState.True, SqlTriState.Unknown));
        Assert.Equal(SqlTriState.Unknown, ConditionalCaseEvaluator.Or(SqlTriState.False, SqlTriState.Unknown));
        Assert.Equal(SqlTriState.Unknown, ConditionalCaseEvaluator.Not(SqlTriState.Unknown));
        Assert.True(ConditionalCaseEvaluator.IsNotTrue(SqlTriState.Unknown));
        Assert.True(ConditionalCaseEvaluator.IsNotFalse(SqlTriState.Unknown));
        Assert.False(ConditionalCaseEvaluator.IsNotUnknown(SqlTriState.Unknown));
        Assert.Null(ConditionalCaseEvaluator.ToNullableBool(SqlTriState.Unknown));
        Assert.Equal(SqlTriState.True, ConditionalCaseEvaluator.FromDbValue(DbValue.FromInt(7)));
        Assert.Equal(SqlTriState.False, ConditionalCaseEvaluator.FromDbValue(DbValue.FromInt(0)));
        Assert.Equal(SqlTriState.Unknown, ConditionalCaseEvaluator.FromDbValue(DbValue.Null(ColumnType.Bool)));
        Assert.Throws<StrataStorageException>(() => ConditionalCaseEvaluator.FromDbValue(DbValue.FromText("true")));

        int divisor = 0;
        int skippedBranchHits = 0;
        int? safeResult = evaluator.EvaluateSearched<int?>(
            [
                new CaseWhenBranch<int?>(() => null, () => { skippedBranchHits++; return 999; }),
                new CaseWhenBranch<int?>(() => divisor == 0, () => 0),
                new CaseWhenBranch<int?>(() => { skippedBranchHits++; return true; }, () => 10 / divisor)
            ],
            () => { skippedBranchHits++; return -1; });

        Assert.Equal((int?)0, safeResult);
        Assert.Equal(0, skippedBranchHits);

        string? noElse = evaluator.EvaluateSearched<string?>(
            [
                new CaseWhenBranch<string?>(() => false, () => "A"),
                new CaseWhenBranch<string?>(() => null, () => "B")
            ]);
        Assert.Null(noElse);

        DbValue dbRes = evaluator.EvaluateSearchedDb(
            [
                new CaseWhenDbBranch(() => DbValue.Null(ColumnType.Bool), () => DbValue.FromText("unknown")),
                new CaseWhenDbBranch(() => DbValue.FromBool(true), () => DbValue.FromText("matched"))
            ]);
        Assert.Equal("matched", dbRes.TextValue);

        DbValue dbNullNoElse = evaluator.EvaluateSearchedDb(
            [new CaseWhenDbBranch(() => DbValue.FromBool(false), () => DbValue.FromInt(1))],
            fallbackNullType: ColumnType.Int);
        Assert.True(dbNullNoElse.IsNull);
        Assert.Equal(ColumnType.Int, dbNullNoElse.Type);
        Assert.Throws<StrataStorageException>(() => evaluator.EvaluateSearched(Array.Empty<CaseWhenBranch<int>>()));
    }

    [Fact]
    public void ConditionalCaseEvaluator_ShouldHandleSimpleCaseDecodeIifChooseAndTypeInference()
    {
        ConditionalCaseEvaluator evaluator = new();

        int selectorCalls = 0;
        string? nullSelectorSql = evaluator.EvaluateSimple<string?, string?>(
            () => { selectorCalls++; return null; },
            [new SimpleCaseBranch<string?, string?>(() => null, () => "matched-null")],
            () => "else-branch",
            nullMatchesNull: false);
        Assert.Equal(1, selectorCalls);
        Assert.Equal("else-branch", nullSelectorSql);

        string? decodeResult = evaluator.Decode<string?, string?>(
            null,
            [(null, "is-null"), ("X", "x-val")],
            defaultResult: "other");
        Assert.Equal("is-null", decodeResult);

        DbValue simpleDb = evaluator.EvaluateSimpleDb(
            () => DbValue.FromInt(1),
            [
                new SimpleCaseDbBranch(() => DbValue.FromReal(2.0), () => DbValue.FromText("two")),
                new SimpleCaseDbBranch(() => DbValue.FromReal(1.0), () => DbValue.FromText("one-real"))
            ]);
        Assert.Equal("one-real", simpleDb.TextValue);

        DbValue decodeDb = evaluator.DecodeDb(
            DbValue.Null(ColumnType.Text),
            [(DbValue.FromText("a"), DbValue.FromInt(10)), (DbValue.Null(ColumnType.Text), DbValue.FromInt(99))]);
        Assert.Equal(99L, decodeDb.IntValue);

        int falseSideCalls = 0;
        string iifRes = evaluator.Iif(true, () => "yes", () => { falseSideCalls++; return "no"; });
        Assert.Equal("yes", iifRes);
        Assert.Equal(0, falseSideCalls);
        Assert.Equal("no", evaluator.IifValue(null, "yes", "no"));
        Assert.Equal(20L, evaluator.IifDb(DbValue.Null(ColumnType.Bool), () => DbValue.FromInt(10), () => DbValue.FromInt(20)).IntValue);

        Assert.Equal("Beta", evaluator.Choose(2, ["Alpha", "Beta", "Gamma"]));
        Assert.Null(evaluator.Choose(0, ["Alpha", "Beta"]));
        Assert.Null(evaluator.Choose<string>(null, ["Alpha", "Beta"]));
        Assert.True(evaluator.ChooseDb(DbValue.FromInt(99), [DbValue.FromInt(1)]).IsNull);
        Assert.Throws<StrataStorageException>(() => evaluator.ChooseDb(DbValue.FromText("1"), [DbValue.FromInt(1)]));

        Assert.Equal(SqlTypeKind.Decimal128, evaluator.ResolveResultType([SqlTypeKind.Null, SqlTypeKind.Int32, SqlTypeKind.Decimal128]));
        Assert.Throws<StrataStorageException>(() => evaluator.ResolveResultType([SqlTypeKind.Int32, SqlTypeKind.Text]));
        Assert.Throws<StrataStorageException>(() => evaluator.ResolveResultType(Array.Empty<SqlTypeKind>()));
        Assert.Throws<StrataStorageException>(() => ConditionalCaseEvaluator.AreDbValuesEqualForCase(DbValue.FromInt(1), DbValue.FromBool(true)));
    }

    [Fact]
    public void CoalesceNullIfFunctions_ShouldCoalesceNullIfDistinctZeroAndExtremes()
    {
        int thirdFactoryCalls = 0;
        string? coalesced = CoalesceNullIfFunctions.Coalesce<string>(
            () => null,
            () => "chosen",
            () => { thirdFactoryCalls++; return "never"; });
        Assert.Equal("chosen", coalesced);
        Assert.Equal(0, thirdFactoryCalls);
        Assert.Null(CoalesceNullIfFunctions.CoalesceValues<int?>([null, null]));
        Assert.Throws<StrataStorageException>(() => CoalesceNullIfFunctions.Coalesce<string>());

        DbValue numericCoalesce = CoalesceNullIfFunctions.CoalesceDb(
            [DbValue.Null(ColumnType.Int), DbValue.FromInt(5), DbValue.FromReal(2.5)]);
        Assert.Equal(ColumnType.Real, numericCoalesce.Type);
        Assert.Equal(5.0, numericCoalesce.RealValue);
        Assert.True(CoalesceNullIfFunctions.CoalesceDb([DbValue.Null(ColumnType.Int), DbValue.Null(ColumnType.Int)]).IsNull);
        Assert.Throws<StrataStorageException>(() => CoalesceNullIfFunctions.CoalesceDb([DbValue.FromInt(1), DbValue.FromText("x")]));

        Assert.Null(CoalesceNullIfFunctions.NullIf("dup", "dup"));
        Assert.Equal("keep", CoalesceNullIfFunctions.NullIf("keep", null));
        Assert.Null(CoalesceNullIfFunctions.NullIfText("ABC", "abc", StringComparison.OrdinalIgnoreCase));
        Assert.True(CoalesceNullIfFunctions.NullIfDb(DbValue.FromInt(4), DbValue.FromReal(4.0)).IsNull);
        Assert.Equal(4L, CoalesceNullIfFunctions.NullIfDb(DbValue.FromInt(4), DbValue.Null(ColumnType.Int)).IntValue);
        Assert.Throws<StrataStorageException>(() => CoalesceNullIfFunctions.NullIfDb(DbValue.FromInt(1), DbValue.FromBool(true)));

        DbValue isNullCoerced = CoalesceNullIfFunctions.IfNullDb(DbValue.Null(ColumnType.Real), DbValue.FromInt(12));
        Assert.Equal(ColumnType.Real, isNullCoerced.Type);
        Assert.Equal(12.0, isNullCoerced.RealValue);

        int nullBranchCalls = 0;
        string nvl2Out = CoalesceNullIfFunctions.Nvl2("present", () => "ok", () => { nullBranchCalls++; return "missing"; });
        Assert.Equal("ok", nvl2Out);
        Assert.Equal(0, nullBranchCalls);
        Assert.Equal(99L, CoalesceNullIfFunctions.Nvl2Db(DbValue.Null(ColumnType.Text), () => DbValue.FromInt(1), () => DbValue.FromInt(99)).IntValue);

        Assert.False(CoalesceNullIfFunctions.IsDistinctFrom<string?>(null, null));
        Assert.True(CoalesceNullIfFunctions.IsDistinctFrom<string?>(null, "a"));
        Assert.True(CoalesceNullIfFunctions.IsNotDistinctFrom<int?>(42, 42));
        Assert.False(CoalesceNullIfFunctions.IsDistinctFromDb(DbValue.FromInt(3), DbValue.FromReal(3.0)));

        Assert.Equal(0L, CoalesceNullIfFunctions.ZeroIfNull((long?)null));
        Assert.Equal(Decimal128.Zero, CoalesceNullIfFunctions.ZeroIfNull((Decimal128?)null));
        Assert.Null(CoalesceNullIfFunctions.NullIfZero(0L));
        Assert.Null(CoalesceNullIfFunctions.NullIfZero(1e-11, tolerance: 1e-9));
        Assert.Throws<StrataStorageException>(() => CoalesceNullIfFunctions.NullIfZero(1.0, tolerance: -0.1));
        Assert.Equal(string.Empty, CoalesceNullIfFunctions.EmptyIfNull(null));
        Assert.Null(CoalesceNullIfFunctions.NullIfEmpty("   ", trimWhitespace: true));

        Assert.Equal((int?)9, CoalesceNullIfFunctions.Greatest<int?>([3, null, 9, 1], NullComparisonPolicy.IgnoreNull));
        Assert.Null(CoalesceNullIfFunctions.Greatest<int?>([3, null, 9], NullComparisonPolicy.PropagateNull));
        Assert.Equal((int?)1, CoalesceNullIfFunctions.Least<int?>([3, null, 9, 1], NullComparisonPolicy.IgnoreNull));
        Assert.Throws<StrataStorageException>(() => CoalesceNullIfFunctions.Greatest<int?>(Array.Empty<int?>()));
    }

    [Fact]
    public void TypeCastConverter_ShouldParseTypesCastAndRespectTryCastAndStrictTruncation()
    {
        TypeCastConverter converter = new();

        SqlTargetTypeSpec decSpec = TypeCastConverter.ParseTargetType("  numeric ( 10 , 2 ) ");
        Assert.Equal(SqlTypeKind.Decimal128, decSpec.Kind);
        Assert.Equal((byte)10, decSpec.Precision);
        Assert.Equal((byte)2, decSpec.Scale);
        Assert.Equal(SqlTypeKind.TimestampTz, TypeCastConverter.ParseTargetType("timestamp with time zone").Kind);
        Assert.Null(TypeCastConverter.ParseTargetType("VARCHAR").Length);
        Assert.Equal(1, TypeCastConverter.ParseTargetType("CHAR").Length);
        Assert.False(TypeCastConverter.TryParseTargetType("UNKNOWN_SQL_TYPE", out _));
        Assert.Throws<StrataStorageException>(() => TypeCastConverter.ParseTargetType("NUMERIC(2, 5)"));
        Assert.Throws<StrataStorageException>(() => TypeCastConverter.ParseTargetType("INT(4)"));

        Assert.Null(converter.Cast(null, "BIGINT"));
        Assert.Equal(42, Assert.IsType<int>(converter.Cast(42.9, "INT")));
        Assert.True(Assert.IsType<bool>(converter.Cast("yes", "BOOLEAN")));
        Assert.False(Assert.IsType<bool>(converter.Cast("off", "BOOL")));
        Assert.Equal("123.46", Assert.IsType<Decimal128>(converter.Cast("123.456", "DECIMAL(10, 2)")).ToString());
        Assert.Equal("hi   ", Assert.IsType<string>(converter.Cast("hi", "CHAR(5)")));
        Assert.Equal("trunc", Assert.IsType<string>(converter.Cast("truncated", "VARCHAR(5)", CastTruncationPolicy.Truncate)));
        Assert.Throws<StrataStorageException>(() => converter.Cast("truncated", "VARCHAR(5)", CastTruncationPolicy.StrictError));

        SqlDate date = Assert.IsType<SqlDate>(converter.Cast("2026-06-15", "DATE"));
        Assert.Equal(new SqlDate(2026, 6, 15), date);
        SqlTimestamp ts = Assert.IsType<SqlTimestamp>(converter.Cast(date, "TIMESTAMP"));
        Assert.Equal(new SqlTimestamp(2026, 6, 15, 0, 0, 0), ts);
        DateTimeOffset dto = Assert.IsType<DateTimeOffset>(converter.Cast("2026-06-15T14:30:00-03:00", "TIMESTAMPTZ"));
        Assert.Equal(TimeSpan.FromHours(-3), dto.Offset);
        SqlInterval interval = Assert.IsType<SqlInterval>(converter.Cast("2 days 03:00:00", "INTERVAL"));
        Assert.Equal(2, interval.Days);

        Guid guid = Guid.Parse("11223344-5566-7788-99aa-bbccddeeff00");
        byte[] guidBlob = Assert.IsType<byte[]>(converter.Cast(guid, "BYTEA"));
        Assert.Equal(16, guidBlob.Length);
        Assert.Equal(guid, Assert.IsType<Guid>(converter.Cast(guidBlob, "UUID")));

        BitStringValue bits = Assert.IsType<BitStringValue>(converter.Cast("B'101'", "BIT(5)"));
        Assert.Equal("10100", bits.ToBinaryString());
        byte[] jsonBinary = Assert.IsType<byte[]>(converter.Cast("{\"k\":1,\"a\":2}", "JSONB"));
        string jsonRoundTrip = Assert.IsType<string>(converter.CastTyped(jsonBinary, SqlTypeKind.Jsonb, TypeCastConverter.ParseTargetType("TEXT")));
        using JsonDocument doc = JsonDocument.Parse(jsonRoundTrip);
        Assert.Equal(1, doc.RootElement.GetProperty("k").GetInt32());

        Assert.False(converter.TryCast("not-a-number", "INT", out object? badInt));
        Assert.Null(badInt);
        Assert.False(converter.TryCast(double.PositiveInfinity, "BIGINT", out _));
        Assert.Throws<StrataStorageException>(() => converter.Cast(true, "DATE"));

        DbValue castReal = converter.CastDbValue(DbValue.FromText("3.5"), "DOUBLE PRECISION");
        Assert.Equal(ColumnType.Real, castReal.Type);
        Assert.Equal(3.5, castReal.RealValue);
        Assert.False(converter.TryCastDbValue(DbValue.FromText("bad"), "BIGINT", out DbValue failedDb));
        Assert.True(failedDb.IsNull);
        Assert.Equal(ColumnType.Int, failedDb.Type);
    }

    [Fact]
    public void HashDigestFunctions_ShouldMatchRfcVectorsHmacPbkdf2AndConstantTimeVerify()
    {
        Assert.Equal("d41d8cd98f00b204e9800998ecf8427e", HashDigestFunctions.Md5Hex(string.Empty));
        Assert.Equal("900150983cd24fb0d6963f7d28e17f72", HashDigestFunctions.Md5Hex("abc"));
        Assert.Equal("A9993E364706816ABA3E25717850C26C9CD0D89D", HashDigestFunctions.Sha1Hex("abc", uppercase: true));
        Assert.Equal(
            "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
            HashDigestFunctions.Sha256Hex("abc"));
        Assert.Equal(HashDigestFunctions.Sha256Hex("abc"), HashDigestFunctions.Sha2Hex("abc", 0));
        Assert.Equal(HashDigestFunctions.Sha512Hex("abc"), HashDigestFunctions.Sha2Hex("abc", 512));
        Assert.Null(HashDigestFunctions.DigestHex(null, "sha-256"));
        Assert.Throws<StrataStorageException>(() => HashDigestFunctions.Sha2Hex("abc", 128));
        Assert.Throws<StrataStorageException>(() => HashDigestFunctions.DigestHex("abc", "blake9"));

        Assert.Equal((uint?)0xCBF43926u, HashDigestFunctions.Crc32("123456789"));
        Assert.Equal((uint?)2166136261u, HashDigestFunctions.Fnv1a32(string.Empty));
        Assert.Equal((ulong?)14695981039346656037UL, HashDigestFunctions.Fnv1a64(string.Empty));

        const string expectedHmac = "5bdcc146bf60754e6a042426089575c75a003f089d2739839dec58b964ec3843";
        Assert.Equal(expectedHmac, HashDigestFunctions.HmacHex("what do ya want for nothing?", "Jefe", "hmac-sha256"));
        Assert.Null(HashDigestFunctions.HmacHex("msg", null, "sha256"));

        string dk = Assert.IsType<string>(HashDigestFunctions.Pbkdf2Hex("password", Encoding.UTF8.GetBytes("salt"), iterations: 10, outputBytes: 16));
        Assert.Equal(32, dk.Length);
        Assert.Throws<StrataStorageException>(() => HashDigestFunctions.Pbkdf2Hex("pw", [1, 2], iterations: 0));
        Assert.Throws<StrataStorageException>(() => HashDigestFunctions.Pbkdf2Hex("pw", [1, 2], iterations: 1, outputBytes: 1024));

        Assert.True(HashDigestFunctions.VerifyHexDigest(expectedHmac, expectedHmac.ToUpperInvariant()));
        Assert.False(HashDigestFunctions.VerifyHexDigest(expectedHmac, "0000"));
        Assert.False(HashDigestFunctions.VerifyHexDigest("not-hex!", expectedHmac));

        Assert.NotEqual(HashDigestFunctions.HashTuple64(1, "ab"), HashDigestFunctions.HashTuple64("1", "ab"));
        Assert.NotEqual(HashDigestFunctions.HashTuple64(null, 1), HashDigestFunctions.HashTuple64(1, null));

        Assert.Equal("900150983cd24fb0d6963f7d28e17f72", HashDigestFunctions.Md5Db(DbValue.FromText("abc")).TextValue);
        Assert.True(HashDigestFunctions.Sha256Db(DbValue.Null(ColumnType.Text)).IsNull);
        Assert.Equal(0xCBF43926L, HashDigestFunctions.Crc32Db(DbValue.FromInt(123456789)).IntValue);
    }

    [Fact]
    public void Base64HexFunctions_ShouldRoundTripBase64Base64UrlHexBase32AndPostgresEscape()
    {
        Assert.Null(Base64HexFunctions.ToBase64(null));
        string? b64 = Base64HexFunctions.ToBase64Utf8("Strata SQL rocks!");
        Assert.Equal("U3RyYXRhIFNRTCByb2NrcyE=", b64);
        Assert.Equal("Strata SQL rocks!", Base64HexFunctions.FromBase64ToUtf8("U3Ry\nYXRhIFNR\r\nTCByb2NrcyE="));
        Assert.False(Base64HexFunctions.TryFromBase64("ABC", out _));
        Assert.Throws<StrataStorageException>(() => Base64HexFunctions.FromBase64("!!!="));

        byte[] urlSample = [0xFB, 0xFF, 0xBF];
        string urlSafe = Base64HexFunctions.ToBase64UrlSpan(urlSample);
        Assert.Equal("-_-_", urlSafe);
        Assert.Equal(urlSample, Assert.IsType<byte[]>(Base64HexFunctions.FromBase64Url(urlSafe)));
        Assert.Equal(new byte[] { 0x61 }, Assert.IsType<byte[]>(Base64HexFunctions.FromBase64Url("YQ")));
        Assert.Throws<StrataStorageException>(() => Base64HexFunctions.FromBase64Url("A"));
        Assert.Throws<StrataStorageException>(() => Base64HexFunctions.FromBase64Url("YQ="));
        Assert.Throws<StrataStorageException>(() => Base64HexFunctions.FromBase64Url("-+/_"));

        byte[] raw = [0xDE, 0xAD, 0xBE, 0xEF];
        Assert.Equal("DEADBEEF", Base64HexFunctions.ToHex(raw, HexFormatStyle.UpperRaw));
        Assert.Equal("\\xdeadbeef", Base64HexFunctions.ToHex(raw, HexFormatStyle.PostgresBytea));
        Assert.Equal("X'DEADBEEF'", Base64HexFunctions.ToHex(raw, HexFormatStyle.SqlLiteral));
        Assert.Equal("0xDEADBEEF", Base64HexFunctions.ToHex(raw, HexFormatStyle.Prefixed0x));
        Assert.Equal(raw, Assert.IsType<byte[]>(Base64HexFunctions.FromHex("X'DE AD BE EF'")));
        Assert.Equal("FF", Base64HexFunctions.ToHexFromInt64(255));
        Assert.Equal("FFFFFFFFFFFFFFFF", Base64HexFunctions.ToHexFromInt64(-1));
        Assert.Equal("SQL", Base64HexFunctions.UnhexToUtf8("53514C"));
        Assert.Throws<StrataStorageException>(() => Base64HexFunctions.FromHex("ABC"));
        Assert.Throws<StrataStorageException>(() => Base64HexFunctions.FromHex("DEADBEEF", new HexParseOptions(RequirePrefix: true)));

        Assert.Equal("MY======", Base64HexFunctions.ToBase32(Encoding.ASCII.GetBytes("f")));
        Assert.Equal("MZXW6YTBOI======", Base64HexFunctions.ToBase32(Encoding.ASCII.GetBytes("foobar")));
        Assert.Equal(Encoding.ASCII.GetBytes("foobar"), Assert.IsType<byte[]>(Base64HexFunctions.FromBase32("mzxw6ytboi======")));
        Assert.Throws<StrataStorageException>(() => Base64HexFunctions.FromBase32("MY====="));
        Assert.Throws<StrataStorageException>(() => Base64HexFunctions.FromBase32("MZ======"));

        byte[] escInput = [0x00, (byte)'A', (byte)'\\', (byte)'Z', 0xFF];
        string? escaped = Base64HexFunctions.ToPostgresEscape(escInput);
        Assert.Equal("\\000A\\\\Z\\377", escaped);
        Assert.Equal(escInput, Assert.IsType<byte[]>(Base64HexFunctions.FromPostgresEscape(escaped)));
        Assert.Throws<StrataStorageException>(() => Base64HexFunctions.FromPostgresEscape("bad\\999"));
        Assert.Throws<StrataStorageException>(() => Base64HexFunctions.FromPostgresEscape("trail\\"));

        Assert.Equal("deadbeef", Base64HexFunctions.Encode(raw, "hex"));
        Assert.Equal(raw, Assert.IsType<byte[]>(Base64HexFunctions.Decode(Base64HexFunctions.Encode(raw, "base32"), "base32")));
        Assert.Throws<StrataStorageException>(() => Base64HexFunctions.Encode(raw, "ebcdic"));
        Assert.Equal("FF", Base64HexFunctions.HexDb(DbValue.FromInt(255)).TextValue);
        Assert.True(Base64HexFunctions.ToBase64Db(DbValue.Null(ColumnType.Text)).IsNull);
    }
}
