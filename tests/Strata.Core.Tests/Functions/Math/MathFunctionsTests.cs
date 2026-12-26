using System;
using System.Collections.Generic;
using Strata.Core.DataTypes.Decimal;
using Strata.Core.Functions.Math;
using Strata.Core.Storage;
using Xunit;

namespace Strata.Core.Tests.Functions.Math;

public sealed class MathFunctionsTests
{
    private static void AssertClose(double expected, double actual, double tolerance = 1e-12)
    {
        Assert.False(double.IsNaN(actual), $"Valor atual inesperado: NaN (esperado {expected}).");
        Assert.True(
            System.Math.Abs(expected - actual) <= tolerance,
            $"Esperado {expected} (±{tolerance}), obtido {actual}.");
    }

    [Fact]
    public void MathScalarFunctions_ShouldComputeCoreScalarArithmeticNullsAndBuckets()
    {
        Assert.Equal(42L, MathScalarFunctions.Abs(-42L));
        Assert.Equal(0.0, MathScalarFunctions.Abs(-0.0));
        Assert.Null(MathScalarFunctions.Abs((long?)null));
        Assert.Equal(new Decimal128(125, 2), MathScalarFunctions.Abs(new Decimal128(-125, 2)));

        Assert.Equal(-1, MathScalarFunctions.Sign(-99L));
        Assert.Equal(0.0, MathScalarFunctions.Sign(-0.0));
        Assert.True(double.IsNaN(MathScalarFunctions.Sign(double.NaN)));

        Assert.Equal(0.0, MathScalarFunctions.Ceil(-0.5));
        Assert.Equal(-1.0, MathScalarFunctions.Floor(-0.5));
        Assert.Equal(new Decimal128(3, 0), MathScalarFunctions.Ceil(new Decimal128(201, 2)));

        AssertClose(1200.0, MathScalarFunctions.Round(1234.56, -2));
        AssertClose(12.35, MathScalarFunctions.Round(12.345, 2));
        AssertClose(-12.35, MathScalarFunctions.Round(-12.345, 2));
        AssertClose(1200.0, MathScalarFunctions.Trunc(1299.99, -2));
        AssertClose(12.34, MathScalarFunctions.Trunc(12.349, 2));

        Assert.Equal(0L, MathScalarFunctions.Mod(long.MinValue, -1L));
        Assert.Equal(2L, MathScalarFunctions.Mod(17L, 5L));
        Assert.Equal(-3L, MathScalarFunctions.Div(17L, -5L));
        AssertClose(1.5, MathScalarFunctions.Mod(7.5, 3.0));

        AssertClose(1.0, MathScalarFunctions.Power(0.0, 0.0));
        AssertClose(-8.0, MathScalarFunctions.Power(-2.0, 3.0));
        AssertClose(4.0, MathScalarFunctions.Sqrt(16.0));
        AssertClose(-3.0, MathScalarFunctions.Cbrt(-27.0));
        AssertClose(System.Math.E * System.Math.E, MathScalarFunctions.Exp(2.0));
        AssertClose(3.0, MathScalarFunctions.Log(2.0, 8.0));
        AssertClose(2.0, MathScalarFunctions.Log10(100.0));
        AssertClose(1.0, MathScalarFunctions.Ln(System.Math.E));

        Assert.Equal(2_432_902_008_176_640_000L, MathScalarFunctions.Factorial(20));
        Assert.Equal(6L, MathScalarFunctions.Gcd(54L, -24L));
        Assert.Equal(2L, MathScalarFunctions.Gcd(long.MinValue, 2L));
        Assert.Equal(36L, MathScalarFunctions.Lcm(12L, 18L));
        Assert.Equal(0L, MathScalarFunctions.Lcm(0L, 18L));

        Assert.Equal(0, MathScalarFunctions.WidthBucket(-1.0, 0.0, 100.0, 4));
        Assert.Equal(1, MathScalarFunctions.WidthBucket(0.0, 0.0, 100.0, 4));
        Assert.Equal(3, MathScalarFunctions.WidthBucket(60.0, 0.0, 100.0, 4));
        Assert.Equal(5, MathScalarFunctions.WidthBucket(100.0, 0.0, 100.0, 4));
        Assert.Equal(0, MathScalarFunctions.WidthBucket(120.0, 100.0, 0.0, 4));
        Assert.Equal(1, MathScalarFunctions.WidthBucket(90.0, 100.0, 0.0, 4));
        Assert.Equal(5, MathScalarFunctions.WidthBucket(0.0, 100.0, 0.0, 4));
        Assert.Equal(2, MathScalarFunctions.WidthBucketThresholds(15.0, new[] { 10.0, 15.0, 30.0 }));

        Assert.Null(MathScalarFunctions.Evaluate("POWER", new double?[] { 2.0, null }));
        AssertClose(System.Math.PI, MathScalarFunctions.Evaluate("pi", Array.Empty<double?>())!.Value);
        AssertClose(25.0, MathScalarFunctions.Evaluate("pow", new double?[] { 5.0, 2.0 })!.Value);
        AssertClose(10.0, MathScalarFunctions.Evaluate("clamp", new double?[] { 15.0, 0.0, 10.0 })!.Value);
    }

    [Fact]
    public void MathScalarFunctions_ShouldRejectOverflowDomainAndDivisionByZero()
    {
        Assert.Equal("ST4301", Assert.Throws<StrataStorageException>(() => MathScalarFunctions.Abs(long.MinValue)).Code);
        Assert.Equal("ST4301", Assert.Throws<StrataStorageException>(() => MathScalarFunctions.Div(long.MinValue, -1L)).Code);
        Assert.Equal("ST4301", Assert.Throws<StrataStorageException>(() => MathScalarFunctions.Factorial(21)).Code);
        Assert.Equal("ST4301", Assert.Throws<StrataStorageException>(() => MathScalarFunctions.Gcd(long.MinValue, 0L)).Code);
        Assert.Equal("ST4301", Assert.Throws<StrataStorageException>(() => MathScalarFunctions.Lcm(long.MaxValue, long.MaxValue - 1L)).Code);
        Assert.Equal("ST4301", Assert.Throws<StrataStorageException>(() => MathScalarFunctions.Exp(800.0)).Code);
        Assert.Equal("ST4301", Assert.Throws<StrataStorageException>(() => MathScalarFunctions.Power(1e200, 2.0)).Code);

        Assert.Equal("ST4303", Assert.Throws<StrataStorageException>(() => MathScalarFunctions.Mod(10L, 0L)).Code);
        Assert.Equal("ST4303", Assert.Throws<StrataStorageException>(() => MathScalarFunctions.Mod(10.0, 0.0)).Code);
        Assert.Equal("ST4303", Assert.Throws<StrataStorageException>(() => MathScalarFunctions.Div(10L, 0L)).Code);
        Assert.Equal("ST4303", Assert.Throws<StrataStorageException>(() => MathScalarFunctions.Power(0.0, -2.0)).Code);

        Assert.Equal("ST4304", Assert.Throws<StrataStorageException>(() => MathScalarFunctions.Sqrt(-0.01)).Code);
        Assert.Equal("ST4304", Assert.Throws<StrataStorageException>(() => MathScalarFunctions.Ln(0.0)).Code);
        Assert.Equal("ST4304", Assert.Throws<StrataStorageException>(() => MathScalarFunctions.Log(1.0, 10.0)).Code);
        Assert.Equal("ST4304", Assert.Throws<StrataStorageException>(() => MathScalarFunctions.Power(-4.0, 0.5)).Code);
        Assert.Equal("ST4304", Assert.Throws<StrataStorageException>(() => MathScalarFunctions.Factorial(-1)).Code);

        Assert.Equal("ST4302", Assert.Throws<StrataStorageException>(() => MathScalarFunctions.Round(1.23, 16)).Code);
        Assert.Equal("ST4305", Assert.Throws<StrataStorageException>(() => MathScalarFunctions.WidthBucket(5.0, 10.0, 10.0, 4)).Code);
        Assert.Equal("ST4306", Assert.Throws<StrataStorageException>(() => MathScalarFunctions.Evaluate("UNKNOWN_FN", new double?[] { 1.0 })).Code);
        Assert.Equal("ST4306", Assert.Throws<StrataStorageException>(() => MathScalarFunctions.Evaluate("ABS", new double?[] { null, 1.0 })).Code);
    }

    [Fact]
    public void TrigonometricEvaluator_ShouldSupportExactDegreesHyperbolicsAndDomainValidation()
    {
        Assert.Equal(0.0, TrigonometricEvaluator.SinDeg(0.0));
        Assert.Equal(0.5, TrigonometricEvaluator.SinDeg(30.0));
        Assert.Equal(1.0, TrigonometricEvaluator.SinDeg(90.0));
        Assert.Equal(0.0, TrigonometricEvaluator.SinDeg(180.0));
        Assert.Equal(-1.0, TrigonometricEvaluator.SinDeg(270.0));
        Assert.Equal(0.0, TrigonometricEvaluator.SinDeg(360.0));
        Assert.Equal(-0.5, TrigonometricEvaluator.SinDeg(-30.0));

        Assert.Equal(1.0, TrigonometricEvaluator.CosDeg(0.0));
        Assert.Equal(0.5, TrigonometricEvaluator.CosDeg(60.0));
        Assert.Equal(0.0, TrigonometricEvaluator.CosDeg(90.0));
        Assert.Equal(-1.0, TrigonometricEvaluator.CosDeg(180.0));
        Assert.Equal(0.0, TrigonometricEvaluator.CosDeg(270.0));

        Assert.Equal(1.0, TrigonometricEvaluator.TanDeg(45.0));
        Assert.Equal(-1.0, TrigonometricEvaluator.TanDeg(135.0));
        Assert.Equal(1.0, TrigonometricEvaluator.CotDeg(45.0));
        Assert.Equal(0.0, TrigonometricEvaluator.CotDeg(90.0));

        Assert.Equal(30.0, TrigonometricEvaluator.AsinDeg(0.5));
        Assert.Equal(60.0, TrigonometricEvaluator.AcosDeg(0.5));
        Assert.Equal(45.0, TrigonometricEvaluator.AtanDeg(1.0));
        AssertClose(135.0, TrigonometricEvaluator.Atan2Deg(1.0, -1.0));

        TrigonometricEvaluator degEval = new(AngleUnit.Degrees);
        Assert.Equal(0.5, degEval.EvaluateSin(30.0));
        Assert.Equal(0.0, degEval.EvaluateCos(90.0));
        Assert.Equal(1.0, degEval.EvaluateTan(45.0));

        AssertClose(200.0, TrigonometricEvaluator.ConvertAngle(180.0, AngleUnit.Degrees, AngleUnit.Gradians));
        AssertClose(0.5 * System.Math.PI, TrigonometricEvaluator.NormalizeAngle(-1.5 * System.Math.PI, AngleUnit.Radians));

        AssertClose(1.0, TrigonometricEvaluator.Cosh(0.0));
        AssertClose(2.0, TrigonometricEvaluator.Acosh(TrigonometricEvaluator.Cosh(2.0)));
        AssertClose(0.5, TrigonometricEvaluator.Atanh(TrigonometricEvaluator.Tanh(0.5)));
        Assert.Null(TrigonometricEvaluator.Evaluate("SIN", new double?[] { null }));
        Assert.Equal(0.5, TrigonometricEvaluator.Evaluate("sind", new double?[] { 30.0 }));

        Assert.Equal("ST4313", Assert.Throws<StrataStorageException>(() => TrigonometricEvaluator.TanDeg(90.0)).Code);
        Assert.Equal("ST4313", Assert.Throws<StrataStorageException>(() => TrigonometricEvaluator.CotDeg(180.0)).Code);
        Assert.Equal("ST4313", Assert.Throws<StrataStorageException>(() => TrigonometricEvaluator.Cot(0.0)).Code);
        Assert.Equal("ST4313", Assert.Throws<StrataStorageException>(() => TrigonometricEvaluator.Atanh(1.0)).Code);
        Assert.Equal("ST4312", Assert.Throws<StrataStorageException>(() => TrigonometricEvaluator.Asin(1.01)).Code);
        Assert.Equal("ST4312", Assert.Throws<StrataStorageException>(() => TrigonometricEvaluator.Acosh(0.99)).Code);
        Assert.Equal("ST4314", Assert.Throws<StrataStorageException>(() => TrigonometricEvaluator.Sinh(800.0)).Code);
        Assert.Equal("ST4311", Assert.Throws<StrataStorageException>(() => TrigonometricEvaluator.Sin(double.PositiveInfinity)).Code);
    }

    [Fact]
    public void RandomAndSeedFunctions_ShouldBeReproducibleWithSetSeedAndSupportSampling()
    {
        RandomAndSeedFunctions rngA = new();
        RandomAndSeedFunctions rngB = new();
        rngA.SetSeed(0.375);
        rngB.SetSeed(0.375);

        Assert.True(rngA.IsExplicitlySeeded);
        Assert.Equal(rngA.NextDoubleBatch(16), rngB.NextDoubleBatch(16));

        PrngStateSnapshot snapshot = rngA.CaptureState();
        long[] intSeq1 = { rngA.NextInt64(-50L, 50L), rngA.NextInt64(long.MinValue, long.MaxValue), rngA.NextInt64(7L, 7L) };
        double norm1 = rngA.NextNormal(10.0, 2.5);
        rngA.RestoreState(snapshot);
        long[] intSeq2 = { rngA.NextInt64(-50L, 50L), rngA.NextInt64(long.MinValue, long.MaxValue), rngA.NextInt64(7L, 7L) };
        double norm2 = rngA.NextNormal(10.0, 2.5);
        Assert.Equal(intSeq1, intSeq2);
        Assert.Equal(norm1, norm2);
        Assert.Equal(7L, intSeq1[2]);

        Assert.Equal(10.0, rngA.NextNormal(10.0, 0.0));
        double bounded = rngA.NextDouble(-1e308, 1e308);
        Assert.True(double.IsFinite(bounded) && bounded >= -1e308 && bounded < 1e308);

        rngA.SetSeedInt64(12345L);
        int[] counts = new int[3];
        double[] weights = { 1.0, 3.0, 6.0 };
        for (int i = 0; i < 1000; i++)
        {
            counts[rngA.NextWeightedIndex(weights)]++;
        }
        Assert.True(counts[2] > counts[1] && counts[1] > counts[0]);

        IReadOnlyList<int> sample = rngA.ReservoirSample(new[] { 10, 20, 30, 40, 50, 60 }, 3);
        Assert.Equal(3, sample.Count);
        Assert.Equal(16, rngA.NextBytes(16).Length);

        Assert.Null(rngA.SetSeedNullable(null));
        Assert.Null(rngA.NextInt64Nullable(1L, null));

        rngA.ResetToCryptoEntropy();
        Assert.False(rngA.IsExplicitlySeeded);

        Assert.Equal("ST4320", Assert.Throws<StrataStorageException>(() => rngA.SetSeed(1.01)).Code);
        Assert.Equal("ST4320", Assert.Throws<StrataStorageException>(() => rngA.SetSeed(-1.01)).Code);
        Assert.Equal("ST4321", Assert.Throws<StrataStorageException>(() => rngA.NextInt64(10L, 9L)).Code);
        Assert.Equal("ST4321", Assert.Throws<StrataStorageException>(() => rngA.NextDouble(5.0, 5.0)).Code);
        Assert.Equal("ST4322", Assert.Throws<StrataStorageException>(() => rngA.NextNormal(0.0, -1.0)).Code);
        Assert.Equal("ST4323", Assert.Throws<StrataStorageException>(() => rngA.RestoreState(new PrngStateSnapshot(0, 0, 0, 0, false, 0))).Code);
        Assert.Equal("ST4325", Assert.Throws<StrataStorageException>(() => rngA.NextWeightedIndex(new[] { 0.0, 0.0 })).Code);
    }

    [Fact]
    public void BitwiseScalarFunctions_ShouldEvaluateShiftsRotationsBitFieldsAndBuffers()
    {
        Assert.Equal(0b1010L, BitwiseScalarFunctions.BitwiseAnd(0b1110L, 0b1011L));
        Assert.Equal(0b1111L, BitwiseScalarFunctions.BitwiseOr(0b1100L, 0b0011L));
        Assert.Equal(0b0110L, BitwiseScalarFunctions.BitwiseXor(0b1100L, 0b1010L));
        Assert.Equal(-1L, BitwiseScalarFunctions.BitwiseNot(0L));

        Assert.Equal(16L, BitwiseScalarFunctions.ShiftLeft(1L, 4));
        Assert.Equal(-4L, BitwiseScalarFunctions.ShiftRightArithmetic(-16L, 2));
        Assert.Equal(long.MaxValue, BitwiseScalarFunctions.ShiftRightLogical(-1L, 1));
        Assert.Equal(long.MinValue, BitwiseScalarFunctions.RotateRight(1L, 1));
        Assert.Equal(1L, BitwiseScalarFunctions.RotateLeft(long.MinValue, 1));

        Assert.Equal(1, BitwiseScalarFunctions.GetBit(0b1000L, 3));
        Assert.Equal(0b1010L, BitwiseScalarFunctions.SetBit(0b0010L, 3, 1));
        Assert.Equal(0b0010L, BitwiseScalarFunctions.ClearBit(0b1010L, 3));
        Assert.Equal(0b0000L, BitwiseScalarFunctions.ToggleBit(0b0010L, 1));

        long packed = BitwiseScalarFunctions.InsertBitField(0L, offset: 4, width: 4, fieldValue: 0b1011L);
        Assert.Equal(0b1011_0000L, packed);
        Assert.Equal(0b1011L, BitwiseScalarFunctions.ExtractBitField(packed, offset: 4, width: 4));

        Assert.Equal(64, BitwiseScalarFunctions.BitCount(-1L));
        Assert.Equal(64, BitwiseScalarFunctions.LeadingZeroCount(0L));
        Assert.Equal(-1, BitwiseScalarFunctions.HighestSetBitIndex(0L));
        Assert.Equal(3, BitwiseScalarFunctions.LowestSetBitIndex(0b1000L));
        Assert.True(BitwiseScalarFunctions.IsPowerOfTwo(1024L));
        Assert.False(BitwiseScalarFunctions.IsPowerOfTwo(long.MinValue));
        Assert.Equal(1L, BitwiseScalarFunctions.ReverseBits(long.MinValue));

        byte[] maskA = { 0xF0, 0x0F };
        byte[] maskB = { 0xCC, 0xAA };
        Assert.Equal(new byte[] { 0xC0, 0x0A }, BitwiseScalarFunctions.BitwiseAndBytes(maskA, maskB));
        Assert.Equal(new byte[] { 0xFC, 0xAF }, BitwiseScalarFunctions.BitwiseOrBytes(maskA, maskB));
        Assert.Equal(new byte[] { 0x3C, 0xA5 }, BitwiseScalarFunctions.BitwiseXorBytes(maskA, maskB));
        Assert.Equal(new byte[] { 0x0F, 0xF0 }, BitwiseScalarFunctions.BitwiseNotBytes(maskA));
        Assert.Equal(8L, BitwiseScalarFunctions.BitCountBytes(maskA));

        Assert.Equal("00101010", BitwiseScalarFunctions.ToBinaryString(42L, minWidth: 8));
        Assert.Equal(42L, BitwiseScalarFunctions.FromBinaryString("0b0010_1010"));
        Assert.Equal(-1L, BitwiseScalarFunctions.FromBinaryString(new string('1', 64)));

        Assert.Null(BitwiseScalarFunctions.Evaluate("SHL", new long?[] { 1L, null }));
        Assert.Equal(8L, BitwiseScalarFunctions.Evaluate("shl", new long?[] { 2L, 2L }));

        Assert.Equal("ST4330", Assert.Throws<StrataStorageException>(() => BitwiseScalarFunctions.ShiftLeft(1L, 64)).Code);
        Assert.Equal("ST4330", Assert.Throws<StrataStorageException>(() => BitwiseScalarFunctions.ShiftRightLogical(1L, -1)).Code);
        Assert.Equal("ST4331", Assert.Throws<StrataStorageException>(() => BitwiseScalarFunctions.GetBit(0L, 64)).Code);
        Assert.Equal("ST4331", Assert.Throws<StrataStorageException>(() => BitwiseScalarFunctions.ExtractBitField(0L, 60, 5)).Code);
        Assert.Equal("ST4332", Assert.Throws<StrataStorageException>(() => BitwiseScalarFunctions.SetBit(0L, 0, 2)).Code);
        Assert.Equal("ST4333", Assert.Throws<StrataStorageException>(() => BitwiseScalarFunctions.BitwiseAndBytes(maskA, new byte[] { 0x01 })).Code);
        Assert.Equal("ST4334", Assert.Throws<StrataStorageException>(() => BitwiseScalarFunctions.FromBinaryString("0b102")).Code);
    }

    [Fact]
    public void StatisticalWindowHelpers_ShouldComputeStableStatsRegressionQuantilesAndFrames()
    {
        double?[] shiftedSeries = { 1e9 + 1.0, null, 1e9 + 2.0, 1e9 + 3.0 };
        AssertClose(1.0, StatisticalWindowHelpers.VarianceSample(shiftedSeries)!.Value);
        AssertClose(2.0 / 3.0, StatisticalWindowHelpers.VariancePopulation(shiftedSeries)!.Value);
        AssertClose(1.0, StatisticalWindowHelpers.StdDevSample(shiftedSeries)!.Value);

        WelfordAccumulator partA = new();
        partA.Add(2.0);
        partA.Add(4.0);
        WelfordAccumulator partB = new();
        partB.Add(4.0);
        partB.Add(4.0);
        partB.Add(5.0);
        partB.Add(5.0);
        partB.Add(7.0);
        partB.Add(9.0);
        partA.Merge(partB);
        Assert.Equal(8L, partA.Count);
        AssertClose(5.0, partA.Mean!.Value);
        AssertClose(4.0, partA.VariancePopulation!.Value);
        AssertClose(2.0, partA.StdDevPopulation!.Value);

        double?[] xs = { 1.0, 2.0, 3.0, null, 4.0 };
        double?[] ys = { 3.0, 5.0, 7.0, 99.0, 9.0 };
        LinearRegressionStats regr = StatisticalWindowHelpers.ComputeLinearRegression(ys, xs);
        Assert.Equal(4L, regr.Count);
        AssertClose(2.0, regr.Slope!.Value);
        AssertClose(1.0, regr.Intercept!.Value);
        AssertClose(1.0, regr.R2!.Value);
        AssertClose(1.0, StatisticalWindowHelpers.PearsonCorrelation(ys, xs)!.Value);
        AssertClose(2.5, StatisticalWindowHelpers.CovariancePopulation(ys, xs)!.Value);
        AssertClose(10.0 / 3.0, StatisticalWindowHelpers.CovarianceSample(ys, xs)!.Value);

        double?[] flatY = { 5.0, 5.0, 5.0 };
        double?[] linX = { 1.0, 2.0, 3.0 };
        LinearRegressionStats horizontal = StatisticalWindowHelpers.ComputeLinearRegression(flatY, linX);
        AssertClose(0.0, horizontal.Slope!.Value);
        AssertClose(1.0, horizontal.R2!.Value);
        Assert.Null(StatisticalWindowHelpers.PearsonCorrelation(flatY, linX));

        double?[] quantileInput = { 40.0, 10.0, null, 20.0, 30.0 };
        AssertClose(25.0, StatisticalWindowHelpers.Median(quantileInput)!.Value);
        AssertClose(17.5, StatisticalWindowHelpers.PercentileCont(quantileInput, 0.25)!.Value);
        AssertClose(10.0, StatisticalWindowHelpers.PercentileDisc(quantileInput, 0.25)!.Value);
        AssertClose(20.0, StatisticalWindowHelpers.PercentileDisc(quantileInput, 0.26)!.Value);

        double[] sortedWithTies = { 10.0, 20.0, 20.0, 40.0 };
        double[] cume = StatisticalWindowHelpers.CumeDist(sortedWithTies);
        Assert.Equal(new[] { 0.25, 0.75, 0.75, 1.0 }, cume);
        double[] pctRank = StatisticalWindowHelpers.PercentRank(sortedWithTies);
        AssertClose(0.0, pctRank[0]);
        AssertClose(1.0 / 3.0, pctRank[1]);
        AssertClose(1.0 / 3.0, pctRank[2]);
        AssertClose(1.0, pctRank[3]);
        Assert.Equal(new[] { 0.0 }, StatisticalWindowHelpers.PercentRank(new[] { 5.0 }));

        int[] buckets = new int[10];
        for (int row = 1; row <= 10; row++)
        {
            buckets[row - 1] = StatisticalWindowHelpers.Ntile(row, 10, 3);
        }
        Assert.Equal(new[] { 1, 1, 1, 1, 2, 2, 2, 3, 3, 3 }, buckets);

        double?[] moving = StatisticalWindowHelpers.MovingAverage(new double?[] { 10.0, null, 20.0, 30.0 }, 1, 1);
        AssertClose(10.0, moving[0]!.Value);
        AssertClose(15.0, moving[1]!.Value);
        AssertClose(25.0, moving[2]!.Value);
        AssertClose(25.0, moving[3]!.Value);

        double?[] running = StatisticalWindowHelpers.RunningSum(new double?[] { null, 5.0, null, 10.0 });
        Assert.Null(running[0]);
        AssertClose(5.0, running[1]!.Value);
        AssertClose(5.0, running[2]!.Value);
        AssertClose(15.0, running[3]!.Value);

        double?[] zScores = StatisticalWindowHelpers.ZScores(new double?[] { 10.0, 20.0, 30.0, null });
        AssertClose(-1.0, zScores[0]!.Value);
        AssertClose(0.0, zScores[1]!.Value);
        AssertClose(1.0, zScores[2]!.Value);
        Assert.Null(zScores[3]);

        Assert.Equal("ST4340", Assert.Throws<StrataStorageException>(() => StatisticalWindowHelpers.ComputeLinearRegression(ys, new double?[] { 1.0 })).Code);
        Assert.Equal("ST4341", Assert.Throws<StrataStorageException>(() => StatisticalWindowHelpers.PercentileCont(quantileInput, 1.1)).Code);
        Assert.Equal("ST4342", Assert.Throws<StrataStorageException>(() => StatisticalWindowHelpers.Ntile(5, 4, 2)).Code);
        Assert.Equal("ST4343", Assert.Throws<StrataStorageException>(() => StatisticalWindowHelpers.MovingAverage(xs, -1, 1)).Code);
        Assert.Equal("ST4345", Assert.Throws<StrataStorageException>(() => StatisticalWindowHelpers.CumeDist(new[] { 3.0, 1.0 })).Code);
    }
}
