using System;
using System.IO;
using System.Linq;
using System.Text;
using Strata.Core.TimeSeries.Compression;
using Xunit;

namespace Strata.Core.Tests.TimeSeries.Compression;

public sealed class TsCompressionTests
{
    [Fact]
    public void DeltaOfDeltaCodec_RoundTripsRegularJitteredAndLargeJumps()
    {
        var codec = new DeltaOfDeltaTimestampCodec();
        long[] empty = Array.Empty<long>();
        Assert.Empty(codec.Decode(codec.Encode(empty), 0));

        long[] single = new[] { 1_700_000_000_000L };
        Assert.Equal(single, codec.Decode(codec.Encode(single), 1));

        long[] pair = new[] { 100L, 160L };
        Assert.Equal(pair, codec.Decode(codec.Encode(pair), 2));

        long[] regular = Enumerable.Range(0, 200).Select(i => 1_000_000L + i * 1_000L).ToArray();
        byte[] encodedRegular = codec.Encode(regular);
        Assert.Equal(regular, codec.Decode(encodedRegular, regular.Length));
        Assert.True(codec.EstimateCompressionRatio(regular) > 5.0);

        long[] mixed = new[]
        {
            10_000L,
            11_000L,
            12_010L,
            13_180L,
            15_200L,
            1_000_000L,
            999_500L,
            1_000_500L
        };
        byte[] encodedMixed = codec.Encode(mixed);
        Assert.Equal(mixed, codec.Decode(encodedMixed, mixed.Length));
    }

    [Fact]
    public void DeltaOfDeltaCodec_HandlesErrorsAndTruncation()
    {
        var codec = new DeltaOfDeltaTimestampCodec();
        Assert.False(codec.TryDecode(Array.Empty<byte>(), -1, out _, out string? negErr));
        Assert.NotNull(negErr);

        Assert.False(codec.TryDecode(new byte[4], 1, out _, out string? singleErr));
        Assert.NotNull(singleErr);

        long[] series = new[] { 10L, 20L, 35L, 70L, 5000L };
        byte[] encoded = codec.Encode(series);
        byte[] truncated = encoded[..^1];

        Assert.False(codec.TryDecode(truncated, series.Length, out _, out string? truncErr));
        Assert.NotNull(truncErr);
        Assert.Throws<FormatException>(() => codec.Decode(truncated, series.Length));
        Assert.Throws<ArgumentNullException>(() => codec.Encode(null!));
    }

    [Fact]
    public void Simple8bPacker_RoundTripsZeroRunsMixedWidthsAndSigned()
    {
        var packer = new Simple8bIntegerPacker();
        Assert.Empty(packer.Pack(Array.Empty<ulong>()));

        ulong[] zeros = new ulong[365];
        ulong[] packedZeros = packer.Pack(zeros);
        Assert.True(packedZeros.Length <= 10);
        Assert.Equal(zeros, packer.Unpack(packedZeros, zeros.Length));

        ulong[] mixed = new ulong[]
        {
            0, 1, 1, 0, 1, 3, 7, 15, 31, 63, 127, 255,
            1023, 4095, 32767, 1_048_575, 1_073_741_823, Simple8bIntegerPacker.MaxPackableValue
        };
        ulong[] packedMixed = packer.Pack(mixed);
        Assert.Equal(mixed, packer.Unpack(packedMixed, mixed.Length));

        long[] signed = new long[] { 0, -1, 1, -42, 42, -100_000, 100_000, -1_000_000_000L, 1_000_000_000L };
        ulong[] packedSigned = packer.PackSigned(signed);
        Assert.Equal(signed, packer.UnpackSigned(packedSigned, signed.Length));

        Assert.Equal(240, Simple8bIntegerPacker.GetSelectorCount(0));
        Assert.Equal(60, Simple8bIntegerPacker.GetSelectorBitWidth(15));
    }

    [Fact]
    public void Simple8bPacker_RejectsOverflowInvalidSelectorAndShortStream()
    {
        var packer = new Simple8bIntegerPacker();
        ulong overflow = Simple8bIntegerPacker.MaxPackableValue + 1UL;

        Assert.Throws<ArgumentOutOfRangeException>(() => packer.Pack(new[] { overflow }));
        Assert.Throws<ArgumentOutOfRangeException>(() => packer.Unpack(Array.Empty<ulong>(), -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => Simple8bIntegerPacker.GetSelectorCount(16));
        Assert.Throws<ArgumentOutOfRangeException>(() => Simple8bIntegerPacker.GetSelectorBitWidth(-1));
        Assert.Throws<FormatException>(() => packer.Unpack(packer.Pack(new ulong[] { 1, 2, 3 }), 500));
    }

    [Fact]
    public void DeadbandSwingCompressor_CompressesWithinDeviationAndHonorsHeartbeat()
    {
        var options = new SwingCompressionOptions(Deviation: 0.5, MaxIntervalTicks: 50, MinValue: -100, MaxValue: 100);
        var compressor = new DeadbandSwingCompressor(options);

        TimeSeriesSample[] linear = Enumerable.Range(0, 41)
            .Select(i => new TimeSeriesSample(i, i * 0.25))
            .ToArray();

        TimeSeriesSample[] compressed = compressor.Compress(linear);
        Assert.Equal(2, compressed.Length);
        Assert.Equal(0.0, DeadbandSwingCompressor.ComputeMaxError(linear, compressed), precision: 6);

        TimeSeriesSample[] longFlat = Enumerable.Range(0, 121)
            .Select(i => new TimeSeriesSample(i, 10.0))
            .ToArray();

        TimeSeriesSample[] withHeartbeats = compressor.Compress(longFlat);
        Assert.True(withHeartbeats.Length >= 3);

        TimeSeriesSample[] noisy = Enumerable.Range(0, 100)
            .Select(i => new TimeSeriesSample(i, Math.Sin(i * 0.2) * 5.0 + (i % 2 == 0 ? 0.1 : -0.1)))
            .ToArray();

        TimeSeriesSample[] compressedNoisy = compressor.Compress(noisy);
        Assert.True(compressedNoisy.Length < noisy.Length);
        Assert.True(DeadbandSwingCompressor.ComputeMaxError(noisy, compressedNoisy) <= options.Deviation + 1e-6);
    }

    [Fact]
    public void DeadbandSwingCompressor_ValidatesOptionsAndInputs()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new DeadbandSwingCompressor(new SwingCompressionOptions(-1.0, 10)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DeadbandSwingCompressor(new SwingCompressionOptions(0.1, 0)));
        Assert.Throws<ArgumentException>(() => new DeadbandSwingCompressor(new SwingCompressionOptions(0.1, 10, 5.0, 2.0)));

        var compressor = new DeadbandSwingCompressor(new SwingCompressionOptions(0.5, 100, 0.0, 10.0));
        Assert.Throws<ArgumentException>(() => compressor.Push(new TimeSeriesSample(1, double.NaN), out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => compressor.Push(new TimeSeriesSample(1, 12.0), out _));

        compressor.Push(new TimeSeriesSample(10, 5.0), out _);
        Assert.Throws<ArgumentException>(() => compressor.Push(new TimeSeriesSample(5, 5.0), out _));
    }

    [Fact]
    public void PiecewiseLinearReducer_SimplifiesEvaluatesAndBoundsError()
    {
        var reducer = new PiecewiseLinearReducer();
        LinearPoint[] collinear = Enumerable.Range(0, 20)
            .Select(i => new LinearPoint(i * 10, i * 2.0))
            .ToArray();

        LinearPoint[] simplified = reducer.ReduceByEpsilon(collinear, 0.01);
        Assert.Equal(2, simplified.Length);
        Assert.Equal(2.0, reducer.EvaluateAt(simplified, 10), precision: 6);
        Assert.Equal(0.2, reducer.ComputeSegmentSlopes(simplified)[0], precision: 6);

        LinearPoint[] spiked = new[]
        {
            new LinearPoint(0, 0),
            new LinearPoint(10, 0.1),
            new LinearPoint(20, 10.0),
            new LinearPoint(30, 0.2),
            new LinearPoint(40, 0.0)
        };

        LinearPoint[] byEps = reducer.ReduceByEpsilon(spiked, 0.5);
        Assert.Contains(spiked[2], byEps);
        Assert.True(reducer.ComputeMaxVerticalError(spiked, byEps) <= 0.5 + 1e-9);

        LinearPoint[] byCount = reducer.ReduceToMaxPoints(spiked, 3);
        Assert.Equal(3, byCount.Length);
        Assert.Equal(spiked[0], byCount[0]);
        Assert.Equal(spiked[^1], byCount[^1]);
    }

    [Fact]
    public void PiecewiseLinearReducer_RejectsInvalidArguments()
    {
        var reducer = new PiecewiseLinearReducer();
        LinearPoint[] points = new[] { new LinearPoint(0, 1), new LinearPoint(10, 2) };

        Assert.Throws<ArgumentOutOfRangeException>(() => reducer.ReduceByEpsilon(points, -0.1));
        Assert.Throws<ArgumentOutOfRangeException>(() => reducer.ReduceToMaxPoints(points, 1));
        Assert.Throws<ArgumentException>(() => reducer.EvaluateAt(Array.Empty<LinearPoint>(), 0));
        Assert.Throws<ArgumentException>(() => reducer.ReduceByEpsilon(new[] { new LinearPoint(5, 1), new LinearPoint(2, 1) }, 0.1));
    }

    [Fact]
    public void ChunkFooterChecksumCodec_VerifiesCrcAndDetectsCorruption()
    {
        byte[] vector = Encoding.ASCII.GetBytes("123456789");
        Assert.Equal(0xE3069283U, ChunkFooterChecksumCodec.ComputeCrc32C(vector));

        var codec = new ChunkFooterChecksumCodec();
        byte[] payload = Encoding.UTF8.GetBytes("compressed-ts-payload-bytes");
        var meta = new ChunkFooterMetadata(
            Version: ChunkFooterChecksumCodec.CurrentVersion,
            CodecId: 7,
            Flags: 3U,
            SampleCount: 128,
            PayloadLength: payload.Length,
            MinTimestamp: 1000L,
            MaxTimestamp: 2000L,
            Checksum: 0U);

        byte[] chunk = codec.AppendFooter(payload, meta);
        ChunkFooterMetadata readMeta = codec.ReadAndVerify(chunk, out ReadOnlySpan<byte> readPayload);
        Assert.Equal(payload, readPayload.ToArray());
        Assert.Equal(meta.CodecId, readMeta.CodecId);
        Assert.Equal(meta.SampleCount, readMeta.SampleCount);
        Assert.Equal(meta.MinTimestamp, readMeta.MinTimestamp);
        Assert.Equal(meta.MaxTimestamp, readMeta.MaxTimestamp);

        byte[] badPayload = (byte[])chunk.Clone();
        badPayload[0] ^= 0x01;
        Assert.False(codec.TryReadFooter(badPayload, out _, out _, out ChunkValidationStatus payloadStatus));
        Assert.Equal(ChunkValidationStatus.ChecksumMismatch, payloadStatus);

        byte[] badMagic = (byte[])chunk.Clone();
        badMagic[payload.Length] ^= 0xFF;
        Assert.False(codec.TryReadFooter(badMagic, out _, out _, out ChunkValidationStatus magicStatus));
        Assert.Equal(ChunkValidationStatus.InvalidMagic, magicStatus);

        byte[] badVersion = (byte[])chunk.Clone();
        badVersion[payload.Length + 4] = 99;
        Assert.False(codec.TryReadFooter(badVersion, out _, out _, out ChunkValidationStatus versionStatus));
        Assert.Equal(ChunkValidationStatus.UnsupportedVersion, versionStatus);

        Assert.False(codec.TryReadFooter(new byte[12], out _, out _, out ChunkValidationStatus shortStatus));
        Assert.Equal(ChunkValidationStatus.LengthMismatch, shortStatus);
        Assert.Throws<InvalidDataException>(() => codec.ReadAndVerify(badPayload, out _));
    }
}
