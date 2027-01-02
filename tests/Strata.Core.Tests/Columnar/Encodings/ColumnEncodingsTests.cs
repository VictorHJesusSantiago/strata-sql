using System;
using System.IO;
using System.Linq;
using System.Text;
using Strata.Core.Columnar.Encodings;
using Xunit;

namespace Strata.Core.Tests.Columnar.Encodings;

public class ColumnEncodingsTests
{
    [Fact]
    public void BitPacking_EmptyAndAllZeros_RoundTripCompactly()
    {
        byte[] emptyEncoded = BitPackingIntegerCodec.Encode(Array.Empty<ulong>());
        Assert.Equal(BitPackingIntegerCodec.HeaderSize, emptyEncoded.Length);
        Assert.Empty(BitPackingIntegerCodec.Decode(emptyEncoded));

        ulong[] zeros = new ulong[64];
        byte[] zeroEncoded = BitPackingIntegerCodec.Encode(zeros);
        Assert.Equal(BitPackingIntegerCodec.HeaderSize, zeroEncoded.Length);
        Assert.Equal(zeros, BitPackingIntegerCodec.Decode(zeroEncoded));
    }

    [Fact]
    public void BitPacking_OddBitWidthsAndFull64Bit_RoundTripExact()
    {
        ulong[] oddValues = { 0, 1, 3, 7, 15, 29, 31, 17, 5, 11 };
        byte[] packedOdd = BitPackingIntegerCodec.Encode(oddValues);
        Assert.Equal(BitPackingIntegerCodec.HeaderSize + 7, packedOdd.Length);
        Assert.Equal(oddValues, BitPackingIntegerCodec.Decode(packedOdd));
        Assert.True(BitPackingIntegerCodec.ComputeCompressionRatio(oddValues.Length, packedOdd.Length) > 5.0);

        ulong[] fullWidth = { 0UL, 1UL, (1UL << 33) - 1UL, ulong.MaxValue / 2, ulong.MaxValue };
        byte[] packedFull = BitPackingIntegerCodec.Encode(fullWidth);
        Assert.Equal(fullWidth, BitPackingIntegerCodec.Decode(packedFull));

        ulong[] destination = new ulong[fullWidth.Length + 2];
        int decoded = BitPackingIntegerCodec.DecodeInto(packedFull, destination);
        Assert.Equal(fullWidth.Length, decoded);
        Assert.Equal(fullWidth, destination.Take(decoded).ToArray());
    }

    [Fact]
    public void BitPacking_SignedZigZagAndErrorPaths()
    {
        long[] signed = { 0, -1, 1, -128, 127, -1_000_000, 1_000_000, long.MinValue, long.MaxValue };
        byte[] encoded = BitPackingIntegerCodec.EncodeSigned(signed);
        Assert.Equal(signed, BitPackingIntegerCodec.DecodeSigned(encoded));

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            BitPackingIntegerCodec.Encode(new ulong[] { 16 }, forcedBitWidth: 4));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            BitPackingIntegerCodec.Encode(new ulong[] { 1 }, forcedBitWidth: 65));
        Assert.Throws<ArgumentException>(() =>
            BitPackingIntegerCodec.DecodeInto(encoded, new ulong[2]));

        byte[] corrupt = (byte[])encoded.Clone();
        corrupt[0] = 0x00;
        Assert.Throws<InvalidDataException>(() => BitPackingIntegerCodec.Decode(corrupt));
        Assert.Throws<InvalidDataException>(() => BitPackingIntegerCodec.Decode(corrupt.AsSpan(0, 3)));
    }

    [Fact]
    public void FrameOfReference_SingleFrameAndFull64BitSpan_RoundTrip()
    {
        long[] values = { 10_000, 10_005, 10_002, 10_031, 10_010, 10_000 };
        byte[] encoded = FrameOfReferenceEncoder.Encode(values);
        Assert.Equal(values, FrameOfReferenceEncoder.Decode(encoded));
        Assert.True(FrameOfReferenceEncoder.TryGetStatistics(
            encoded,
            out long minVal,
            out int count,
            out int bitWidth,
            out bool isDelta));
        Assert.Equal(10_000, minVal);
        Assert.Equal(values.Length, count);
        Assert.Equal(5, bitWidth);
        Assert.False(isDelta);

        long[] extremes = { long.MinValue, -1, 0, 1, long.MaxValue };
        byte[] extremeEncoded = FrameOfReferenceEncoder.Encode(extremes);
        Assert.Equal(extremes, FrameOfReferenceEncoder.Decode(extremeEncoded));

        long[] slice = FrameOfReferenceEncoder.ReadRange(encoded, 2, 3);
        Assert.Equal(new long[] { 10_002, 10_031, 10_010 }, slice);
    }

    [Fact]
    public void FrameOfReference_DeltaAndBlockwise_AndErrors()
    {
        long[] timestamps = Enumerable.Range(0, 200).Select(i => 1_700_000_000L + i * 10L + (i % 3)).ToArray();
        byte[] deltaEncoded = FrameOfReferenceEncoder.EncodeDelta(timestamps);
        Assert.True(deltaEncoded.Length < timestamps.Length * 2);
        Assert.Equal(timestamps, FrameOfReferenceEncoder.Decode(deltaEncoded));

        long[] withOutlier = Enumerable.Range(0, 150).Select(i => (long)(i % 8)).ToArray();
        withOutlier[100] = 9_999_999_999L;
        byte[] blockEncoded = FrameOfReferenceEncoder.EncodeBlockwise(withOutlier, blockSize: 32);
        byte[] singleEncoded = FrameOfReferenceEncoder.Encode(withOutlier);
        Assert.True(blockEncoded.Length < singleEncoded.Length);
        Assert.Equal(withOutlier, FrameOfReferenceEncoder.Decode(blockEncoded));

        Assert.Throws<ArgumentOutOfRangeException>(() => FrameOfReferenceEncoder.EncodeBlockwise(withOutlier, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => FrameOfReferenceEncoder.ReadRange(singleEncoded, 140, 20));
        Assert.Throws<NotSupportedException>(() => FrameOfReferenceEncoder.ReadRange(deltaEncoded, 0, 2));
        Assert.Throws<InvalidDataException>(() => FrameOfReferenceEncoder.Decode(new byte[] { 1, 2, 3 }));
    }

    [Fact]
    public void FloatXorGorilla_SpecialValuesAndSeries_RoundTripBitExact()
    {
        Assert.Empty(FloatXorGorillaCodec.Decode(FloatXorGorillaCodec.Encode(Array.Empty<double>())));

        double[] constant = Enumerable.Repeat(42.125, 100).ToArray();
        byte[] constantEncoded = FloatXorGorillaCodec.Encode(constant);
        Assert.Equal(constant, FloatXorGorillaCodec.Decode(constantEncoded));
        Assert.True(FloatXorGorillaCodec.ComputeCompressionRatio(constant.Length, constantEncoded.Length) > 20.0);

        double[] special =
        {
            0.0,
            -0.0,
            double.NaN,
            double.PositiveInfinity,
            double.NegativeInfinity,
            double.Epsilon,
            1e-300,
            1e300,
            -3.141592653589793
        };
        byte[] specialEncoded = FloatXorGorillaCodec.Encode(special);
        Assert.Equal(special.Length, FloatXorGorillaCodec.PeekCount(specialEncoded));
        double[] specialDecoded = FloatXorGorillaCodec.Decode(specialEncoded);
        for (int i = 0; i < special.Length; i++)
        {
            Assert.Equal(
                BitConverter.DoubleToUInt64Bits(special[i]),
                BitConverter.DoubleToUInt64Bits(specialDecoded[i]));
        }

        float[] singles = { 1.5f, 1.5f, 1.75f, -2.25f };
        Assert.Equal(singles, FloatXorGorillaCodec.DecodeSingles(FloatXorGorillaCodec.EncodeSingles(singles)));
        Assert.Throws<InvalidDataException>(() => FloatXorGorillaCodec.Decode(specialEncoded.AsSpan(0, 8)));
    }

    [Fact]
    public void ZstdDictionaryStub_TrainCompressAndValidateErrors()
    {
        byte[][] samples = Enumerable.Range(0, 20)
            .Select(i => Encoding.UTF8.GetBytes($"strata_columnar_page_header_v1|tenant=acme_corp|row={i:D4}|status=ACTIVE;"))
            .ToArray();
        byte[] dictionary = ZstdDictionaryStubCodec.TrainDictionary(samples, maxDictionarySize: 512);
        Assert.NotEmpty(dictionary);
        uint dictId = ZstdDictionaryStubCodec.ComputeDictionaryId(dictionary);
        Assert.NotEqual(0u, dictId);

        byte[] payload = samples[5];
        byte[] withDict = ZstdDictionaryStubCodec.Compress(payload, dictionary);
        byte[] withoutDict = ZstdDictionaryStubCodec.Compress(payload);
        Assert.True(ZstdDictionaryStubCodec.IsStubCompressed(withDict));
        Assert.True(withDict.Length < withoutDict.Length);
        Assert.Equal(payload, ZstdDictionaryStubCodec.Decompress(withDict, dictionary));
        Assert.Equal(payload, ZstdDictionaryStubCodec.Decompress(withoutDict));

        Assert.True(ZstdDictionaryStubCodec.TryReadHeader(withDict, out int rawLen, out uint hdrDictId, out bool usesDict));
        Assert.Equal(payload.Length, rawLen);
        Assert.Equal(dictId, hdrDictId);
        Assert.True(usesDict);

        Assert.Throws<InvalidDataException>(() => ZstdDictionaryStubCodec.Decompress(withDict));
        Assert.Throws<InvalidDataException>(() =>
            ZstdDictionaryStubCodec.Decompress(withDict, Encoding.UTF8.GetBytes("wrong_dict")));

        byte[] badChecksum = (byte[])withoutDict.Clone();
        badChecksum[14] ^= 0xFF;
        Assert.Throws<InvalidDataException>(() => ZstdDictionaryStubCodec.Decompress(badChecksum));
    }

    [Fact]
    public void StringLengthPrefixPacker_AllModesAndErrors()
    {
        string?[] values = { "alpha", null, "", "alpha_beta", "alpha_gamma", "strata-🚀-utf8", null, "omega" };

        byte[] varintPacked = StringLengthPrefixPacker.Pack(values);
        Assert.Equal(values, StringLengthPrefixPacker.Unpack(varintPacked));

        byte[] offsetPacked = StringLengthPrefixPacker.PackWithOffsets(values);
        Assert.Equal(values, StringLengthPrefixPacker.UnpackWithOffsets(offsetPacked));
        Assert.Null(StringLengthPrefixPacker.GetStringAt(offsetPacked, 1));
        Assert.Equal("strata-🚀-utf8", StringLengthPrefixPacker.GetStringAt(offsetPacked, 5));
        Assert.True(StringLengthPrefixPacker.TryGetUtf8Span(offsetPacked, 3, out ReadOnlySpan<byte> utf8, out bool isNull));
        Assert.False(isNull);
        Assert.Equal("alpha_beta", Encoding.UTF8.GetString(utf8));
        Assert.False(StringLengthPrefixPacker.TryGetUtf8Span(offsetPacked, 99, out _, out _));

        string?[] sorted = { "analytics_001", "analytics_002", "analytics_003", null, "analytics_004", "analytics_010" };
        byte[] frontCoded = StringLengthPrefixPacker.PackFrontCoded(sorted);
        Assert.True(frontCoded.Length < StringLengthPrefixPacker.Pack(sorted).Length);
        Assert.Equal(sorted, StringLengthPrefixPacker.UnpackFrontCoded(frontCoded));

        Assert.Throws<ArgumentOutOfRangeException>(() => StringLengthPrefixPacker.GetStringAt(offsetPacked, -1));
        Assert.Throws<InvalidDataException>(() => StringLengthPrefixPacker.Unpack(offsetPacked));
        Assert.Throws<InvalidDataException>(() => StringLengthPrefixPacker.UnpackFrontCoded(varintPacked));
    }
}
