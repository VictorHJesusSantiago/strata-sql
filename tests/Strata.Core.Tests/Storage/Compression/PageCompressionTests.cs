using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Strata.Core.Storage;
using Strata.Core.Storage.Compression;
using Xunit;

namespace Strata.Core.Tests.Storage.Compression;

public sealed class PageCompressionTests
{
    [Fact]
    public void Lz4LitePageCompressor_ShouldCompressRepetitivePagesFallbackOnEntropyAndHandleLongMatches()
    {
        Lz4LitePageCompressor compressor = new();
        byte[] repetitivePage = new byte[PageManager.PageSize];
        byte[] rowPattern = Encoding.UTF8.GetBytes("ROW|tenant_alpha|status=ACTIVE|currency=BRL|amount=00012500|");
        for (int i = 0; i < repetitivePage.Length; i++)
        {
            repetitivePage[i] = rowPattern[i % rowPattern.Length];
        }

        byte[] compressedFrame = compressor.CompressPage(repetitivePage);
        Lz4FrameHeader header = compressor.InspectFrame(compressedFrame);
        Assert.True(header.IsCompressed);
        Assert.True(header.IsChecksumValid);
        Assert.Equal(PageManager.PageSize, header.UncompressedSize);
        Assert.True(header.CompressionRatio > 3.0);
        Assert.True(compressor.VerifyChecksum(compressedFrame));
        Assert.True(compressor.TryDecompressPage(compressedFrame, out byte[] restoredPage));
        Assert.Equal(repetitivePage, restoredPage);

        byte[] allZeros = new byte[1200];
        Array.Fill(allZeros, (byte)0x5A);
        byte[] zeroCompressed = compressor.CompressBlock(allZeros);
        Assert.True(zeroCompressed.Length < 40);
        Assert.Equal(allZeros, compressor.DecompressBlock(zeroCompressed, allZeros.Length));

        byte[] longLiteralPlusMatch = new byte[700];
        for (int i = 0; i < 320; i++)
        {
            longLiteralPlusMatch[i] = (byte)((i * 73 + (i >> 2) * 19) & 0xFF);
        }
        for (int i = 320; i < 660; i++)
        {
            longLiteralPlusMatch[i] = 0xAA;
        }
        for (int i = 660; i < 700; i++)
        {
            longLiteralPlusMatch[i] = (byte)(i & 0xFF);
        }
        byte[] longBlock = compressor.CompressBlock(longLiteralPlusMatch);
        Assert.Equal(longLiteralPlusMatch, compressor.DecompressBlock(longBlock, longLiteralPlusMatch.Length));

        byte[] randomPage = new byte[PageManager.PageSize];
        new Random(42).NextBytes(randomPage);
        byte[] rawFallbackFrame = compressor.CompressPage(randomPage, allowRawFallback: true);
        Lz4FrameHeader rawHeader = compressor.InspectFrame(rawFallbackFrame);
        Assert.False(rawHeader.IsCompressed);
        Assert.Equal(PageManager.PageSize, rawHeader.PayloadSize);
        Assert.Equal(randomPage, compressor.DecompressPage(rawFallbackFrame));

        byte[] forcedCompressed = compressor.CompressPage(randomPage, allowRawFallback: false);
        Assert.True(compressor.InspectFrame(forcedCompressed).IsCompressed);
        Assert.Equal(randomPage, compressor.DecompressPage(forcedCompressed));
    }

    [Fact]
    public void Lz4LitePageCompressor_ShouldHandleTinyInputsAndRejectCorruptOrOversizedFrames()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new Lz4LitePageCompressor(512));
        Lz4LitePageCompressor bounded = new(PageManager.PageSize);

        for (int len = 0; len <= 13; len++)
        {
            byte[] tiny = new byte[len];
            for (int i = 0; i < len; i++)
            {
                tiny[i] = (byte)(0x30 + i);
            }
            byte[] block = bounded.CompressBlock(tiny);
            Assert.Equal(tiny, bounded.DecompressBlock(block, len));

            byte[] frame = bounded.CompressPage(tiny);
            Assert.Equal(tiny, bounded.DecompressPage(frame));
        }

        byte[] sampleFrame = bounded.CompressPage(Encoding.UTF8.GetBytes(new string('A', 64)));
        byte[] tampered = (byte[])sampleFrame.Clone();
        tampered[15] ^= 0x01;
        Assert.False(bounded.VerifyChecksum(tampered));
        Assert.False(bounded.TryDecompressPage(tampered, out byte[] failedOut));
        Assert.Empty(failedOut);
        Assert.Equal("ST6604", Assert.Throws<StrataStorageException>(() => bounded.DecompressPage(tampered)).Code);

        byte[] badMagic = (byte[])sampleFrame.Clone();
        badMagic[0] = (byte)'X';
        Assert.Equal("ST6602", Assert.Throws<StrataStorageException>(() => bounded.DecompressPage(badMagic)).Code);

        Assert.Equal("ST6601", Assert.Throws<StrataStorageException>(() => bounded.CompressPage(new byte[PageManager.PageSize + 1])).Code);
        Assert.Equal("ST6608", Assert.Throws<StrataStorageException>(() => bounded.DecompressBlock(new byte[] { 0x10, 0x41, 0x00, 0x00 }, 5)).Code);
        Assert.Equal("ST6606", Assert.Throws<StrataStorageException>(() => bounded.DecompressBlock(new byte[] { 0x10, 0x41 }, 5)).Code);
    }

    [Fact]
    public void PrefixStringCompressor_ShouldCompressUtf8KeysSupportRandomAccessAndBinarySearch()
    {
        PrefixStringCompressor compressor = new(restartInterval: 4);
        string[] keys =
        [
            "catalog/br/ação",
            "catalog/br/açúcar",
            "catalog/br/banco/conta",
            "catalog/br/banco/extrato",
            "catalog/br/banco/pix",
            "catalog/br/álgebra",
            "catalog/br/âmbar",
            "catalog/us/billing/invoice",
            "catalog/us/billing/payment",
            "catalog/us/users/admin",
            "catalog/us/users/guest"
        ];

        byte[] compressed = compressor.CompressSorted(keys);
        Assert.Equal(keys.Length, compressor.GetEntryCount(compressed));
        Assert.Equal(keys, compressor.Decompress(compressed));

        PrefixCompressionStats stats = compressor.ComputeStatistics(keys.Cast<string?>().ToArray());
        Assert.Equal(11, stats.EntryCount);
        Assert.Equal(11, stats.NonNullCount);
        Assert.Equal(0, stats.NullCount);
        Assert.True(stats.TotalSharedPrefixBytes > 80);
        Assert.True(stats.CompressionRatio > 1.1);

        for (int i = 0; i < keys.Length; i++)
        {
            Assert.Equal(keys[i], compressor.GetAt(compressed, i));
            Assert.Equal(i, compressor.BinarySearch(compressed, keys[i]));
        }

        Assert.Equal(~0, compressor.BinarySearch(compressed, "catalog/ar/first"));
        Assert.Equal(~3, compressor.BinarySearch(compressed, "catalog/br/banco/credito"));
        Assert.Equal(~7, compressor.BinarySearch(compressed, "catalog/ca/other"));
        Assert.Equal(~11, compressor.BinarySearch(compressed, "catalog/zz/tail"));
    }

    [Fact]
    public void PrefixStringCompressor_ShouldHandleNullsEmptyAndCorruptedPayloads()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PrefixStringCompressor(0));
        PrefixStringCompressor compressor = new(restartInterval: 3);

        byte[] empty = compressor.Compress(Array.Empty<string?>());
        Assert.Empty(compressor.Decompress(empty));
        Assert.Equal(~0, compressor.BinarySearch(empty, "anything"));
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = compressor.GetAt(empty, 0); });

        string?[] withNulls = ["idx_a_1", null, "idx_a_2", "idx_a_3", null, null, "idx_b_1"];
        byte[] encodedNulls = compressor.Compress(withNulls);
        Assert.Equal(withNulls, compressor.Decompress(encodedNulls));
        Assert.Null(compressor.GetAt(encodedNulls, 1));
        Assert.Equal("idx_a_2", compressor.GetAt(encodedNulls, 2));
        Assert.Equal("idx_b_1", compressor.GetAt(encodedNulls, 6));
        Assert.Equal("ST6615", Assert.Throws<StrataStorageException>(() => compressor.BinarySearch(encodedNulls, "idx_a_2")).Code);

        Assert.Equal("ST6610", Assert.Throws<StrataStorageException>(() => compressor.CompressSorted(["zeta", "alpha"])).Code);
        Assert.Throws<ArgumentNullException>(() => compressor.Compress(null!));

        byte[] tampered = (byte[])encodedNulls.Clone();
        tampered[^1] ^= 0xFF;
        Assert.Equal("ST6616", Assert.Throws<StrataStorageException>(() => compressor.Decompress(tampered)).Code);
        Assert.Equal("ST6612", Assert.Throws<StrataStorageException>(() => compressor.Decompress([0x01, 0x02])).Code);
    }

    [Fact]
    public void DictionaryPageEncoder_ShouldAdaptCodeWidthHandleNullsAndPushDownPredicates()
    {
        DictionaryPageEncoder encoder = new();
        List<string?> rows = new();
        for (int i = 0; i < 120; i++)
        {
            string? val = (i % 5) switch
            {
                0 => "PENDING",
                1 => "PAID",
                2 => "SHIPPED",
                3 => null,
                _ => "PAID"
            };
            rows.Add(val);
        }

        Assert.True(encoder.ShouldUseDictionary(rows));
        byte[] encoded = encoder.Encode(rows);
        DictionaryPageStats stats = encoder.Inspect(encoded);
        Assert.Equal(120, stats.RowCount);
        Assert.Equal(3, stats.DictionaryCardinality);
        Assert.Equal(24, stats.NullCount);
        Assert.Equal(1, stats.CodeWidthBytes);
        Assert.True(stats.IsChecksumValid);
        Assert.True(stats.CompressionRatio > 4.0);

        Assert.Equal(rows, encoder.Decode(encoded));
        Assert.Equal(new string?[] { "PAID", "SHIPPED", null }, encoder.DecodeRange(encoded, 1, 3));
        Assert.Equal("PENDING", encoder.GetValueAt(encoded, 0));
        Assert.Null(encoder.GetValueAt(encoded, 3));
        Assert.Equal(new[] { "PENDING", "PAID", "SHIPPED" }, encoder.ReadDictionary(encoded));

        int[] shippedRows = encoder.FindMatchingIndices(encoded, "SHIPPED");
        Assert.Equal(24, shippedRows.Length);
        Assert.Equal(2, shippedRows[0]);
        Assert.Equal(7, shippedRows[1]);
        Assert.Empty(encoder.FindMatchingIndices(encoded, "CANCELLED"));
        Assert.Equal(24, encoder.FindMatchingIndices(encoded, null).Length);

        string?[] exact256 = Enumerable.Range(0, 256).Select(i => $"code_{i}").ToArray();
        byte[] width1Boundary = encoder.Encode(exact256);
        Assert.Equal(1, encoder.Inspect(width1Boundary).CodeWidthBytes);
        Assert.Equal(exact256, encoder.Decode(width1Boundary));

        string?[] exact257 = Enumerable.Range(0, 257).Select(i => $"code_{i}").ToArray();
        byte[] width2Encoded = encoder.Encode(exact257);
        Assert.Equal(2, encoder.Inspect(width2Encoded).CodeWidthBytes);
        Assert.Equal(exact257, encoder.Decode(width2Encoded));
        Assert.Equal("code_256", encoder.GetValueAt(width2Encoded, 256));
        Assert.False(encoder.ShouldUseDictionary(exact257, maxDistinctRatio: 0.5));
    }

    [Fact]
    public void DictionaryPageEncoder_ShouldHandleAllNullsEmptyAndErrorConditions()
    {
        DictionaryPageEncoder smallCap = new(maxDictionaryEntries: 2);
        Assert.Equal("ST6620", Assert.Throws<StrataStorageException>(() => smallCap.Encode(["a", "b", "c"])).Code);
        Assert.Throws<ArgumentOutOfRangeException>(() => new DictionaryPageEncoder(0));

        byte[] empty = smallCap.Encode(Array.Empty<string?>());
        Assert.Empty(smallCap.Decode(empty));
        Assert.Empty(smallCap.FindMatchingIndices(empty, null));

        byte[] allNulls = smallCap.Encode([null, null, null]);
        Assert.Equal(new string?[] { null, null, null }, smallCap.Decode(allNulls));
        Assert.Equal(new[] { 0, 1, 2 }, smallCap.FindMatchingIndices(allNulls, null));
        Assert.Empty(smallCap.FindMatchingIndices(allNulls, "x"));

        byte[] valid = smallCap.Encode(["x", "y", "x"]);
        Assert.Empty(smallCap.FindMatchingIndices(valid, null));
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = smallCap.GetValueAt(valid, 3); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = smallCap.DecodeRange(valid, 2, 2); });
        Assert.Throws<ArgumentNullException>(() => smallCap.Encode(null!));

        byte[] tampered = (byte[])valid.Clone();
        tampered[^1] ^= 0x55;
        Assert.False(smallCap.Inspect(tampered).IsChecksumValid);
        Assert.Equal("ST6625", Assert.Throws<StrataStorageException>(() => smallCap.Decode(tampered)).Code);
        Assert.Equal("ST6622", Assert.Throws<StrataStorageException>(() => smallCap.Decode([0x53, 0x44, 0x43])).Code);
    }

    [Fact]
    public void RunLengthColumnEncoder_ShouldEncodeAggregateFilterInt64AndBoolColumns()
    {
        RunLengthColumnEncoder encoder = new();
        List<long?> intColumn = new();
        for (int i = 0; i < 40; i++) intColumn.Add(100L);
        for (int i = 0; i < 15; i++) intColumn.Add(null);
        for (int i = 0; i < 25; i++) intColumn.Add(-42L);
        intColumn.Add(long.MinValue);
        intColumn.Add(long.MaxValue);

        byte[] encodedInts = encoder.EncodeInt64(intColumn);
        Assert.Equal(intColumn, encoder.DecodeInt64(encodedInts));
        Assert.Equal(100L, encoder.GetInt64At(encodedInts, 25));
        Assert.False(encoder.GetInt64At(encodedInts, 45).HasValue);
        Assert.Equal(-42L, encoder.GetInt64At(encodedInts, 60));
        Assert.Equal(long.MaxValue, encoder.GetInt64At(encodedInts, 81));

        RleInt64Aggregate agg = encoder.AggregateInt64(encodedInts);
        Assert.Equal(82, agg.TotalCount);
        Assert.Equal(67, agg.NonNullCount);
        Assert.Equal(15, agg.NullCount);
        Assert.Equal(5, agg.RunCount);
        Assert.Equal(40L * 100L + 25L * -42L - 1L, agg.Sum);
        Assert.Equal(long.MinValue, agg.Min);
        Assert.Equal(long.MaxValue, agg.Max);

        int[] nullIndices = encoder.FindInt64MatchingIndices(encodedInts, null);
        Assert.Equal(15, nullIndices.Length);
        Assert.Equal(40, nullIndices[0]);
        Assert.Equal(54, nullIndices[^1]);
        Assert.Equal(25, encoder.FindInt64MatchingIndices(encodedInts, -42L).Length);
        Assert.True(encoder.EstimateInt64CompressionRatio(intColumn) > 5.0);

        IReadOnlyList<RleRunEntry> intRuns = encoder.InspectRuns(encodedInts);
        Assert.Equal(5, intRuns.Count);
        Assert.Equal(new RleRunEntry(40, 15, true, null, null), intRuns[1]);

        bool?[] bools = [true, true, true, false, false, null, null, true];
        byte[] encodedBools = encoder.EncodeBool(bools);
        Assert.Equal(bools, encoder.DecodeBool(encodedBools));
        RleBoolCounts boolCounts = encoder.CountBoolValues(encodedBools);
        Assert.Equal(8, boolCounts.TotalCount);
        Assert.Equal(4, boolCounts.TrueCount);
        Assert.Equal(2, boolCounts.FalseCount);
        Assert.Equal(2, boolCounts.NullCount);
        Assert.Equal(4, boolCounts.RunCount);
        Assert.Equal(4, encoder.InspectRuns(encodedBools).Count);
    }

    [Fact]
    public void RunLengthColumnEncoder_ShouldDetectEmptyStreamsOverflowAndCorruption()
    {
        RunLengthColumnEncoder encoder = new();
        byte[] emptyInt = encoder.EncodeInt64(Array.Empty<long?>());
        Assert.Empty(encoder.DecodeInt64(emptyInt));
        RleInt64Aggregate emptyAgg = encoder.AggregateInt64(emptyInt);
        Assert.Equal(0, emptyAgg.TotalCount);
        Assert.False(emptyAgg.Min.HasValue);

        byte[] emptyBool = encoder.EncodeBool(Array.Empty<bool?>());
        Assert.Empty(encoder.DecodeBool(emptyBool));
        Assert.Equal(0, encoder.CountBoolValues(emptyBool).TotalCount);

        byte[] overflowStream = encoder.EncodeInt64([long.MaxValue, long.MaxValue]);
        Assert.Equal("ST6636", Assert.Throws<StrataStorageException>(() => encoder.AggregateInt64(overflowStream)).Code);

        Assert.Equal("ST6631", Assert.Throws<StrataStorageException>(() => encoder.DecodeInt64(emptyBool)).Code);
        Assert.Equal("ST6631", Assert.Throws<StrataStorageException>(() => encoder.DecodeBool(emptyInt)).Code);
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = encoder.GetInt64At(emptyInt, 0); });
        Assert.Throws<ArgumentNullException>(() => encoder.EncodeInt64(null!));
        Assert.Throws<ArgumentNullException>(() => encoder.EncodeBool(null!));

        byte[] tampered = (byte[])overflowStream.Clone();
        tampered[^1] ^= 0x0F;
        Assert.Equal("ST6632", Assert.Throws<StrataStorageException>(() => encoder.DecodeInt64(tampered)).Code);
        Assert.Equal("ST6630", Assert.Throws<StrataStorageException>(() => encoder.DecodeInt64([0x00, 0x01])).Code);
    }

    [Fact]
    public void DeltaIntegerEncoder_ShouldSupportAllModesRandomAccessAndBinarySearch()
    {
        DeltaIntegerEncoder encoder = new();

        long[] timestamps = new long[128];
        for (int i = 0; i < timestamps.Length; i++)
        {
            timestamps[i] = 1_700_000_000_000L + i * 1000L;
        }
        byte[] autoTs = encoder.Encode(timestamps, DeltaEncodingMode.Auto);
        DeltaEncodedStats tsStats = encoder.Inspect(autoTs);
        Assert.Equal(DeltaEncodingMode.DeltaOfDelta, tsStats.Mode);
        Assert.True(tsStats.IsChecksumValid);
        Assert.True(tsStats.CompressionRatio > 4.0);
        Assert.Equal(timestamps, encoder.Decode(autoTs));
        Assert.Equal(timestamps[77], encoder.GetAt(autoTs, 77));
        Assert.Equal(42, encoder.BinarySearch(autoTs, timestamps[42]));
        Assert.Equal(~43, encoder.BinarySearch(autoTs, timestamps[42] + 500L));

        long[] clustered = Enumerable.Range(0, 64).Select(i => 10_000L + (i % 16) + i / 8).OrderBy(x => x).ToArray();
        byte[] forEncoded = encoder.Encode(clustered, DeltaEncodingMode.FrameOfReferenceBitPacked);
        DeltaEncodedStats forStats = encoder.Inspect(forEncoded);
        Assert.Equal(DeltaEncodingMode.FrameOfReferenceBitPacked, forStats.Mode);
        Assert.Equal(5, forStats.BitWidth);
        Assert.Equal(clustered, encoder.Decode(forEncoded));
        Assert.Equal(clustered[0], encoder.GetAt(forEncoded, 0));
        Assert.Equal(clustered[^1], encoder.GetAt(forEncoded, clustered.Length - 1));
        Assert.True(encoder.BinarySearch(forEncoded, clustered[20]) >= 0);
        Assert.Equal(~0, encoder.BinarySearch(forEncoded, 9999L));
        Assert.Equal(~64, encoder.BinarySearch(forEncoded, 99_999L));

        long[] constant = Enumerable.Repeat(-555_555L, 32).ToArray();
        byte[] constEncoded = encoder.Encode(constant, DeltaEncodingMode.FrameOfReferenceBitPacked);
        Assert.Equal(0, encoder.Inspect(constEncoded).BitWidth);
        Assert.Equal(constant, encoder.Decode(constEncoded));
        Assert.Equal(-555_555L, encoder.GetAt(constEncoded, 15));

        long[] extremes = [long.MinValue, -10L, 0L, 10L, long.MaxValue];
        foreach (DeltaEncodingMode mode in new[] { DeltaEncodingMode.DeltaZigZag, DeltaEncodingMode.DeltaOfDelta, DeltaEncodingMode.FrameOfReferenceBitPacked })
        {
            byte[] encoded = encoder.Encode(extremes, mode);
            Assert.Equal(extremes, encoder.Decode(encoded));
            Assert.Equal(long.MaxValue, encoder.GetAt(encoded, 4));
            Assert.Equal(1, encoder.BinarySearch(encoded, -10L));
            Assert.Equal(~3, encoder.BinarySearch(encoded, 5L));
        }

        Assert.True(DeltaIntegerEncoder.IsMonotonicNonDecreasing(extremes));
        Assert.False(DeltaIntegerEncoder.IsMonotonicNonDecreasing([1L, 3L, 2L]));
        Assert.Equal(long.MinValue, DeltaIntegerEncoder.DecodeZigZag64(DeltaIntegerEncoder.EncodeZigZag64(long.MinValue)));
        Assert.Equal(long.MaxValue, DeltaIntegerEncoder.DecodeZigZag64(DeltaIntegerEncoder.EncodeZigZag64(long.MaxValue)));
    }

    [Fact]
    public void DeltaIntegerEncoder_ShouldHandleEdgeCasesAndRejectInvalidStreams()
    {
        DeltaIntegerEncoder encoder = new();
        byte[] empty = encoder.Encode(Array.Empty<long>());
        Assert.Empty(encoder.Decode(empty));
        Assert.Equal(~0, encoder.BinarySearch(empty, 123L));

        byte[] single = encoder.EncodeList(new List<long> { 987654321L }, DeltaEncodingMode.DeltaOfDelta);
        Assert.Equal(new[] { 987654321L }, encoder.Decode(single));
        Assert.Equal(987654321L, encoder.GetAt(single, 0));
        Assert.Equal(0, encoder.BinarySearch(single, 987654321L));
        Assert.Equal(~1, encoder.BinarySearch(single, 999999999L));

        byte[] unsortedDelta = encoder.Encode([10L, 20L, 15L], DeltaEncodingMode.DeltaZigZag);
        Assert.Equal(new[] { 10L, 20L, 15L }, encoder.Decode(unsortedDelta));
        Assert.Equal("ST6646", Assert.Throws<StrataStorageException>(() => encoder.BinarySearch(unsortedDelta, 30L)).Code);

        byte[] unsortedDod = encoder.Encode([10L, 20L, 15L], DeltaEncodingMode.DeltaOfDelta);
        Assert.Equal("ST6646", Assert.Throws<StrataStorageException>(() => encoder.BinarySearch(unsortedDod, 30L)).Code);

        Assert.Throws<ArgumentNullException>(() => encoder.EncodeList(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => encoder.Encode([1L], (DeltaEncodingMode)99));
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = encoder.GetAt(single, 1); });

        byte[] tampered = (byte[])single.Clone();
        tampered[^1] ^= 0xFF;
        Assert.False(encoder.Inspect(tampered).IsChecksumValid);
        Assert.Equal("ST6645", Assert.Throws<StrataStorageException>(() => encoder.Decode(tampered)).Code);
        Assert.Equal("ST6640", Assert.Throws<StrataStorageException>(() => encoder.Decode([0x53, 0x44, 0x4C])).Code);
    }
}
