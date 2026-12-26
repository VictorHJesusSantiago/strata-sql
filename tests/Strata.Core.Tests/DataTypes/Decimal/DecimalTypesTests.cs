using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Strata.Core.DataTypes.Decimal;
using Strata.Core.Storage;
using Xunit;

namespace Strata.Core.Tests.DataTypes.Decimal;

public sealed class DecimalTypesTests
{
    [Fact]
    public void RoundingModePolicy_ShouldApplyAllNineModesAndIncrementRounding()
    {
        RoundingModePolicy policy = new();

        Assert.Equal(new BigInteger(3), policy.ScaleAndRound(25, 1, 0, SqlRoundingMode.HalfAwayFromZero));
        Assert.Equal(new BigInteger(-3), policy.ScaleAndRound(-25, 1, 0, SqlRoundingMode.HalfAwayFromZero));
        Assert.Equal(new BigInteger(2), policy.ScaleAndRound(25, 1, 0, SqlRoundingMode.HalfEven));
        Assert.Equal(new BigInteger(-2), policy.ScaleAndRound(-25, 1, 0, SqlRoundingMode.HalfEven));
        Assert.Equal(new BigInteger(-4), policy.ScaleAndRound(-35, 1, 0, SqlRoundingMode.HalfEven));
        Assert.Equal(new BigInteger(2), policy.ScaleAndRound(25, 1, 0, SqlRoundingMode.HalfTowardZero));
        Assert.Equal(new BigInteger(-2), policy.ScaleAndRound(-25, 1, 0, SqlRoundingMode.HalfTowardZero));
        Assert.Equal(new BigInteger(3), policy.ScaleAndRound(25, 1, 0, SqlRoundingMode.HalfCeiling));
        Assert.Equal(new BigInteger(-2), policy.ScaleAndRound(-25, 1, 0, SqlRoundingMode.HalfCeiling));
        Assert.Equal(new BigInteger(2), policy.ScaleAndRound(25, 1, 0, SqlRoundingMode.HalfFloor));
        Assert.Equal(new BigInteger(-3), policy.ScaleAndRound(-25, 1, 0, SqlRoundingMode.HalfFloor));

        Assert.Equal(new BigInteger(2), policy.ScaleAndRound(21, 1, 0, SqlRoundingMode.TowardZero));
        Assert.Equal(new BigInteger(-2), policy.ScaleAndRound(-21, 1, 0, SqlRoundingMode.TowardZero));
        Assert.Equal(new BigInteger(3), policy.ScaleAndRound(21, 1, 0, SqlRoundingMode.AwayFromZero));
        Assert.Equal(new BigInteger(-3), policy.ScaleAndRound(-21, 1, 0, SqlRoundingMode.AwayFromZero));
        Assert.Equal(new BigInteger(3), policy.ScaleAndRound(21, 1, 0, SqlRoundingMode.Ceiling));
        Assert.Equal(new BigInteger(-2), policy.ScaleAndRound(-21, 1, 0, SqlRoundingMode.Ceiling));
        Assert.Equal(new BigInteger(2), policy.ScaleAndRound(29, 1, 0, SqlRoundingMode.Floor));
        Assert.Equal(new BigInteger(-3), policy.ScaleAndRound(-21, 1, 0, SqlRoundingMode.Floor));

        (BigInteger nickelDown, int scaleA) = policy.RoundToIncrement(1237, 2, 5, 2);
        Assert.Equal(new BigInteger(1235), nickelDown);
        Assert.Equal(2, scaleA);

        (BigInteger nickelEvenOdd, int scaleB) = policy.RoundToIncrement(12375, 3, 5, 2, SqlRoundingMode.HalfEven);
        Assert.Equal(new BigInteger(1240), nickelEvenOdd);
        Assert.Equal(2, scaleB);

        (BigInteger nickelEvenLow, _) = policy.RoundToIncrement(12325, 3, 5, 2, SqlRoundingMode.HalfEven);
        Assert.Equal(new BigInteger(1230), nickelEvenLow);

        Assert.True(RoundingModePolicy.WouldLosePrecision(125, 2, 1));
        Assert.False(RoundingModePolicy.WouldLosePrecision(120, 2, 1));
        Assert.Equal(new BigInteger(12), RoundingModePolicy.StrictExact.ScaleAndRound(120, 2, 1));

        StrataStorageException exInexact = Assert.Throws<StrataStorageException>(() =>
            RoundingModePolicy.StrictExact.ScaleAndRound(125, 2, 1));
        Assert.Equal("ST2603", exInexact.Code);
        Assert.Throws<StrataStorageException>(() => policy.RoundToIncrement(100, 2, 0, 2));
        Assert.Throws<StrataStorageException>(() => policy.ScaleAndRound(10, -1, 0));
    }

    [Fact]
    public void NumericOverflowGuard_ShouldValidateSpecsCountDigitsDeriveResultsAndDetectCarryOverflow()
    {
        NumericOverflowGuard guard = new();

        Assert.Throws<StrataStorageException>(() => new DecimalPrecisionSpec(0, 0));
        Assert.Throws<StrataStorageException>(() => new DecimalPrecisionSpec(39, 0));
        Assert.Throws<StrataStorageException>(() => new DecimalPrecisionSpec(5, 6));

        Assert.Equal(1, guard.CountDigits(Int128.Zero));
        Assert.Equal(1, guard.CountDigits((Int128)(-9)));
        Assert.Equal(2, guard.CountDigits((Int128)10));
        Assert.Equal(38, guard.CountDigits(Decimal128.MaxMantissa));
        Assert.Equal(39, guard.CountDigits(Int128.MinValue));
        Assert.Equal(40, guard.CountDigits(BigInteger.Pow(10, 39)));

        DecimalPrecisionSpec addSpec = guard.DeriveResultSpec(
            new DecimalPrecisionSpec(10, 2),
            new DecimalPrecisionSpec(8, 4),
            DecimalBinaryOp.Add);
        Assert.Equal(new DecimalPrecisionSpec(13, 4), addSpec);

        DecimalPrecisionSpec mulSpec = guard.DeriveResultSpec(
            new DecimalPrecisionSpec(30, 10),
            new DecimalPrecisionSpec(20, 10),
            DecimalBinaryOp.Multiply);
        Assert.Equal((byte)38, mulSpec.Precision);
        Assert.Equal((byte)7, mulSpec.Scale);

        DecimalPrecisionSpec divSpec = guard.DeriveResultSpec(
            new DecimalPrecisionSpec(10, 2),
            new DecimalPrecisionSpec(5, 2),
            DecimalBinaryOp.Divide);
        Assert.Equal(new DecimalPrecisionSpec(18, 8), divSpec);

        OverflowCheckReport zeroFits = guard.AnalyzeFit(BigInteger.Zero, 0, new DecimalPrecisionSpec(2, 2));
        Assert.True(zeroFits.Succeeded);

        OverflowCheckReport carryOverflow = guard.AnalyzeFit(999, 2, new DecimalPrecisionSpec(2, 1));
        Assert.False(carryOverflow.Succeeded);
        Assert.Equal("ST2616", carryOverflow.ViolationCode);

        OverflowCheckReport intOverflow = guard.AnalyzeFit(12345, 2, new DecimalPrecisionSpec(4, 2));
        Assert.False(intOverflow.Succeeded);

        Decimal128 coerced = guard.EnforceSpec(12345, 3, new DecimalPrecisionSpec(5, 2));
        Assert.Equal(new Decimal128(1235, 2), coerced);
        Assert.Throws<StrataStorageException>(() => guard.EnforceSpec(12345, 2, new DecimalPrecisionSpec(4, 2)));

        Assert.False(guard.TryCheckedAdd(Int128.MaxValue, Int128.One, out _));
        Assert.False(guard.TryCheckedSubtract(Int128.MinValue, Int128.One, out _));
        Assert.False(guard.TryCheckedMultiply(guard.GetPowerOf10Int128(25), guard.GetPowerOf10Int128(20), out _));
        Assert.True(guard.TryCheckedMultiply((Int128)1_000_000, (Int128)2_000_000, out Int128 product));
        Assert.Equal((Int128)2_000_000_000_000, product);
    }

    [Fact]
    public void Decimal128Arithmetic_ShouldExecuteExactOperationsPowersAggregatesAndConversions()
    {
        Decimal128Arithmetic arith = new();

        Decimal128 a = new(150, 2);
        Decimal128 b = new(15, 1);
        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());

        Decimal128 large = new(arith.Guard.GetPowerOf10Int128(29), 0);
        Decimal128 tiny = new(12345678, 8);
        Decimal128 sum38 = arith.Add(large, tiny);
        Assert.Equal((byte)8, sum38.Scale);
        Assert.Equal(38, arith.Guard.CountDigits(sum38.Mantissa));

        Decimal128 tooLarge = new(arith.Guard.GetPowerOf10Int128(30), 0);
        Assert.Throws<StrataStorageException>(() => arith.Add(tooLarge, tiny));
        Assert.False(arith.TryAdd(tooLarge, tiny, out _, out string? overflowCode));
        Assert.Equal("ST2614", overflowCode);

        Decimal128 quotient = arith.Divide(Decimal128Arithmetic.FromInt64(1), Decimal128Arithmetic.FromInt64(3), resultScale: 6);
        Assert.Equal(new Decimal128(333333, 6), quotient);

        Decimal128 tieDiv = arith.Divide(Decimal128Arithmetic.FromInt64(-10), Decimal128Arithmetic.FromInt64(4), resultScale: 0);
        Assert.Equal(Decimal128Arithmetic.FromInt64(-3), tieDiv);

        Decimal128 mod = arith.Modulo(new Decimal128(105, 1), new Decimal128(32, 1));
        Assert.Equal(new Decimal128(9, 1), mod);

        Assert.Equal(Decimal128Arithmetic.FromInt64(1200), arith.Round(new Decimal128(123456, 2), -2));
        Assert.Equal(Decimal128Arithmetic.FromInt64(-1), arith.Ceiling(new Decimal128(-12, 1)));
        Assert.Equal(Decimal128Arithmetic.FromInt64(-2), arith.Floor(new Decimal128(-12, 1)));
        Assert.Equal(Decimal128Arithmetic.FromInt64(-1), arith.Truncate(new Decimal128(-19, 1), 0));

        Assert.Equal(new Decimal128(3375, 3), arith.Power(new Decimal128(15, 1), 3));
        Assert.Equal(new Decimal128(125, 3), arith.Power(Decimal128Arithmetic.FromInt64(2), -3, maxScale: 6));
        Assert.Equal(Decimal128.One, arith.Power(Decimal128.Zero, 0));
        Assert.Throws<StrataStorageException>(() => arith.Power(Decimal128.Zero, -1));
        Assert.Throws<StrataStorageException>(() => arith.Power(Decimal128Arithmetic.FromInt64(100), 20));

        Decimal128[] series = { new(105, 1), new(2025, 2), new(-75, 2) };
        Assert.Equal(new Decimal128(3000, 2), arith.Sum(series));
        Assert.Equal(new Decimal128(10000000, 6), arith.Average(series, resultScale: 6));
        Assert.Throws<StrataStorageException>(() => arith.Average(Array.Empty<Decimal128>()));

        Assert.False(arith.TryDivide(Decimal128.One, Decimal128.Zero, out _, out string? divZeroCode));
        Assert.Equal("ST2624", divZeroCode);

        decimal clrVal = -987654321.123456789m;
        Decimal128 fromClr = Decimal128Arithmetic.FromDecimal(clrVal);
        Assert.Equal(clrVal, Decimal128Arithmetic.ToDecimal(fromClr));
        Assert.Throws<StrataStorageException>(() => Decimal128Arithmetic.ToDecimal(tooLarge));
    }

    [Fact]
    public void DecimalFormattingCodec_ShouldParseFormatSerializeAndPreserveSortableKeyOrder()
    {
        DecimalFormattingCodec codec = new();

        Decimal128 parsedSci = codec.Parse("  -1.25E-4  ");
        Assert.Equal(new Decimal128(-125, 6), parsedSci);
        Assert.Equal("-0.000125", codec.FormatCanonical(parsedSci));

        Decimal128 parsedGrouped = codec.Parse("1,234,567.890", options: new DecimalParseOptions(AllowGroupingSeparators: true));
        Assert.Equal("1,234,567.890", codec.FormatDisplay(parsedGrouped, new DecimalFormatOptions(UseGrouping: true)));
        Assert.Equal("+1234567.89", codec.FormatDisplay(parsedGrouped, new DecimalFormatOptions(TrimTrailingZeros: true, AlwaysShowPlusSign: true)));

        Assert.Equal(new Decimal128(25, 2), codec.Parse(".25"));
        Assert.Equal(new Decimal128(42, 0), codec.Parse("42."));
        Assert.Equal(new Decimal128(0, 2), codec.Parse("-0.00"));

        Decimal128 roundedUnderflow = codec.Parse(
            "1.23456e-36",
            options: new DecimalParseOptions(AllowRoundingOnScaleOverflow: true));
        Assert.Equal((byte)38, roundedUnderflow.Scale);
        Assert.Equal(new Decimal128(123, 38), roundedUnderflow);
        Assert.Throws<StrataStorageException>(() => codec.Parse("1.23456e-36"));

        Assert.False(codec.TryParse("", out _));
        Assert.False(codec.TryParse("12,34,", out _, options: new DecimalParseOptions(AllowGroupingSeparators: true)));
        Assert.False(codec.TryParse("1e9999999", out _));
        Assert.False(codec.TryParse("1e40", out _));

        Assert.Equal("1.0E+02", codec.FormatScientific(new Decimal128(999, 1), significantDigits: 2));
        Assert.Equal("-5.00E-03", codec.FormatScientific(new Decimal128(-5, 3), significantDigits: 3));
        Assert.Equal("0.00E+00", codec.FormatScientific(Decimal128.Zero, significantDigits: 3));

        Decimal128[] extremes =
        {
            new(Decimal128.MinMantissa, 0),
            new(-12005, 1),
            new(-1200, 0),
            new(-120, 0),
            new(Decimal128.MinMantissa, 38),
            new(-51, 2),
            new(-5, 1),
            new(-5, 3),
            new(-1, 38),
            Decimal128.Zero,
            new(1, 38),
            new(5, 3),
            new(5, 1),
            new(51, 2),
            new(Decimal128.MaxMantissa, 38),
            new(120, 0),
            new(1200, 0),
            new(12005, 1),
            new(Decimal128.MaxMantissa, 0)
        };

        byte[][] encodedKeys = new byte[extremes.Length][];
        for (int i = 0; i < extremes.Length; i++)
        {
            byte[] fixedBytes = codec.EncodeFixed17(extremes[i]);
            Assert.Equal(DecimalFormattingCodec.FixedBinaryByteCount, fixedBytes.Length);
            Assert.Equal(extremes[i], codec.DecodeFixed17(fixedBytes));

            encodedKeys[i] = codec.EncodeSortableKey(extremes[i]);
            Assert.Equal(extremes[i], codec.DecodeSortableKey(encodedKeys[i]));

            if (i > 0)
            {
                Assert.True(
                    codec.CompareSortableKeys(encodedKeys[i - 1], encodedKeys[i]) < 0,
                    $"Falha na ordem lexicográfica entre {extremes[i - 1]} e {extremes[i]}.");
            }
        }

        Assert.Equal(codec.EncodeSortableKey(new Decimal128(15, 1)), codec.EncodeSortableKey(new Decimal128(1500, 3)));
        Assert.Throws<StrataStorageException>(() => codec.DecodeFixed17(new byte[16]));
        Assert.Throws<StrataStorageException>(() => codec.DecodeSortableKey(Array.Empty<byte>()));
    }

    [Fact]
    public void CurrencyPrecisionHelper_ShouldEnforceIsoPrecisionConvertAllocateAndParse()
    {
        CurrencyPrecisionHelper helper = new();
        Assert.True(helper.CurrencyCount >= 16);

        MoneyAmount usd = helper.CreateMoney(new Decimal128(1005, 2), "usd");
        Assert.Equal("USD", usd.CurrencyCode);
        Assert.Equal((Int128)1005, helper.ToMinorUnits(usd));
        Assert.Equal(usd, helper.FromMinorUnits(1005, "USD"));

        MoneyAmount jpy = helper.CreateMoney(new Decimal128(5005, 1), "JPY");
        Assert.Equal((byte)0, jpy.Amount.Scale);
        Assert.Equal(Decimal128Arithmetic.FromInt64(500), jpy.Amount);

        MoneyAmount brlA = helper.CreateMoney(new Decimal128(2550, 2), "BRL");
        MoneyAmount brlB = helper.CreateMoney(new Decimal128(450, 2), "BRL");
        Assert.Equal(new Decimal128(3000, 2), helper.Add(brlA, brlB).Amount);
        Assert.Equal(new Decimal128(2100, 2), helper.Subtract(brlA, brlB).Amount);
        Assert.Throws<StrataStorageException>(() => helper.Add(usd, brlA));

        MoneyAmount convertedJpy = helper.Convert(
            helper.CreateMoney(Decimal128Arithmetic.FromInt64(100), "USD"),
            "JPY",
            new Decimal128(151345, 3));
        Assert.Equal(Decimal128Arithmetic.FromInt64(15134), convertedJpy.Amount);
        Assert.Throws<StrataStorageException>(() => helper.Convert(usd, "BRL", Decimal128.Zero));

        IReadOnlyList<MoneyAmount> evenPositive = helper.SplitEvenly(helper.CreateMoney(Decimal128Arithmetic.FromInt64(10), "USD"), 3);
        Assert.Equal(new Decimal128(334, 2), evenPositive[0].Amount);
        Assert.Equal(new Decimal128(333, 2), evenPositive[1].Amount);
        Assert.Equal(new Decimal128(333, 2), evenPositive[2].Amount);
        Assert.Equal(new Decimal128(1000, 2), new Decimal128Arithmetic().Sum(evenPositive.Select(m => m.Amount)));

        IReadOnlyList<MoneyAmount> evenNegative = helper.SplitEvenly(helper.CreateMoney(Decimal128Arithmetic.FromInt64(-10), "USD"), 3);
        Assert.Equal(new Decimal128(-334, 2), evenNegative[0].Amount);
        Assert.Equal(new Decimal128(-333, 2), evenNegative[1].Amount);
        Assert.Equal(new Decimal128(-333, 2), evenNegative[2].Amount);
        Assert.Equal(new Decimal128(-1000, 2), new Decimal128Arithmetic().Sum(evenNegative.Select(m => m.Amount)));

        IReadOnlyList<MoneyAmount> weighted = helper.AllocateByWeights(
            helper.CreateMoney(new Decimal128(5, 2), "USD"),
            new[] { Decimal128.One, Decimal128.One, Decimal128.One });
        Assert.Equal(new Decimal128(2, 2), weighted[0].Amount);
        Assert.Equal(new Decimal128(2, 2), weighted[1].Amount);
        Assert.Equal(new Decimal128(1, 2), weighted[2].Amount);
        Assert.Equal(new Decimal128(5, 2), new Decimal128Arithmetic().Sum(weighted.Select(m => m.Amount)));

        MoneyAmount parsedBrl = helper.Parse("R$ 1,234.50");
        Assert.Equal("BRL", parsedBrl.CurrencyCode);
        Assert.Equal(new Decimal128(123450, 2), parsedBrl.Amount);
        Assert.Equal("R$1,234.50 (BRL)", helper.Format(parsedBrl, includeIsoCode: true));

        MoneyAmount parsedEurNeg = helper.Parse("-€42.10");
        Assert.Equal("EUR", parsedEurNeg.CurrencyCode);
        Assert.Equal(new Decimal128(-4210, 2), parsedEurNeg.Amount);
        Assert.Equal("-€42.10", helper.Format(parsedEurNeg));

        MoneyAmount parsedCad = helper.Parse("CA$25.00");
        Assert.Equal("CAD", parsedCad.CurrencyCode);
        Assert.Equal(new Decimal128(2500, 2), parsedCad.Amount);
        MoneyAmount parsedAmbiguousByDefault = helper.Parse("25.00", defaultCurrencyCode: "CAD");
        Assert.Equal("CAD", parsedAmbiguousByDefault.CurrencyCode);

        Assert.Throws<StrataStorageException>(() => helper.SplitEvenly(usd, 0));
        Assert.Throws<StrataStorageException>(() => helper.AllocateByWeights(usd, new[] { Decimal128.MinusOne }));
        Assert.Throws<StrataStorageException>(() => helper.AllocateByWeights(usd, new[] { Decimal128.Zero }));
        Assert.Throws<StrataStorageException>(() => helper.Parse("-R$ -99.90"));
        Assert.Throws<StrataStorageException>(() => helper.GetProfileOrThrow("ZZZ"));
    }
}
