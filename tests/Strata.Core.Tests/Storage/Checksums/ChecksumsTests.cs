using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Text;
using Strata.Core.Storage;
using Strata.Core.Storage.Checksums;
using Xunit;

namespace Strata.Core.Tests.Storage.Checksums;

public sealed class ChecksumsTests
{
    [Fact]
    public void Crc32CastagnoliChecksum_ShouldMatchStandardVectorsAndStreaming()
    {
        Assert.Equal(0x00000000u, Crc32CastagnoliChecksum.Compute(ReadOnlySpan<byte>.Empty));
        Assert.Equal(0xE3069283u, Crc32CastagnoliChecksum.Compute(Encoding.ASCII.GetBytes("123456789")));
        Assert.Equal(0x8A9136AAu, Crc32CastagnoliChecksum.Compute(new byte[32]));

        byte[] allOnes = Enumerable.Repeat((byte)0xFF, 32).ToArray();
        Assert.Equal(0x62A8AB43u, Crc32CastagnoliChecksum.Compute(allOnes));

        byte[] sequential = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        Assert.Equal(0x46DD794Eu, Crc32CastagnoliChecksum.Compute(sequential));

        byte[] large = new byte[4096];
        for (int i = 0; i < large.Length; i++)
        {
            large[i] = (byte)((i * 37 + 11) & 0xFF);
        }

        uint oneShot = Crc32CastagnoliChecksum.Compute(large);
        Crc32CastagnoliChecksum streaming = new();
        int[] chunkSizes = [1, 3, 7, 8, 17, 64, 513];
        int offset = 0;
        int stepIndex = 0;
        while (offset < large.Length)
        {
            int take = Math.Min(chunkSizes[stepIndex % chunkSizes.Length], large.Length - offset);
            streaming.Append(large.AsSpan(offset, take));
            offset += take;
            stepIndex++;
        }

        Assert.Equal(large.Length, streaming.BytesProcessed);
        Assert.Equal(oneShot, streaming.GetCurrentChecksum());
        Assert.True(Crc32CastagnoliChecksum.Verify(large, oneShot));

        Span<byte> smallOut = stackalloc byte[2];
        Span<byte> exactOut = stackalloc byte[4];
        Assert.False(streaming.TryWriteChecksum(smallOut));
        Assert.True(streaming.TryWriteChecksum(exactOut));
        Assert.Equal(oneShot, BinaryPrimitives.ReadUInt32LittleEndian(exactOut));

        streaming.Reset();
        Assert.Equal(0L, streaming.BytesProcessed);
        Assert.Equal(0u, streaming.CurrentChecksum);
    }

    [Fact]
    public void Crc32CastagnoliChecksum_ShouldMaskCombineAndValidatePageChecksums()
    {
        byte[] partA = Encoding.UTF8.GetBytes("strata-header-segment-01");
        byte[] partB = new byte[257];
        for (int i = 0; i < partB.Length; i++)
        {
            partB[i] = (byte)((i * 19 + 5) & 0xFF);
        }

        byte[] combinedBytes = partA.Concat(partB).ToArray();
        uint crcA = Crc32CastagnoliChecksum.Compute(partA);
        uint crcB = Crc32CastagnoliChecksum.Compute(partB);
        Assert.Equal(Crc32CastagnoliChecksum.Compute(combinedBytes), Crc32CastagnoliChecksum.Combine(crcA, crcB, partB.Length));
        Assert.Equal(crcA, Crc32CastagnoliChecksum.Combine(crcA, 0u, 0));

        uint masked = Crc32CastagnoliChecksum.Mask(crcA);
        Assert.NotEqual(crcA, masked);
        Assert.Equal(crcA, Crc32CastagnoliChecksum.Unmask(masked));
        Assert.Equal(masked, Crc32CastagnoliChecksum.ComputeMasked(partA));

        byte[] page = new byte[PageManager.PageSize];
        BinaryPrimitives.WriteInt32LittleEndian(page.AsSpan(0, 4), 42);
        Encoding.ASCII.GetBytes("PAYLOAD-OK").CopyTo(page.AsSpan(64));

        uint stamped = Crc32CastagnoliChecksum.StampPageChecksum(page, checksumOffset: 16, pageIdSeed: 42);
        Crc32VerificationResult ok = Crc32CastagnoliChecksum.VerifyPageChecksum(page, checksumOffset: 16, pageIdSeed: 42);
        Assert.True(ok.IsValid);
        Assert.Equal(stamped, ok.ExpectedChecksum);
        Assert.Equal(stamped, ok.ActualChecksum);

        Crc32VerificationResult wrongPageId = Crc32CastagnoliChecksum.VerifyPageChecksum(page, checksumOffset: 16, pageIdSeed: 43);
        Assert.False(wrongPageId.IsValid);

        page[500] ^= 0x04;
        Assert.False(Crc32CastagnoliChecksum.VerifyPageChecksum(page, checksumOffset: 16, pageIdSeed: 42).IsValid);

        Assert.Equal("ST6101", Assert.Throws<StrataStorageException>(() => Crc32CastagnoliChecksum.ComputeWithZeroedSlice(page, 4094, 4)).Code);
        Assert.Equal("ST6102", Assert.Throws<StrataStorageException>(() => Crc32CastagnoliChecksum.Combine(crcA, crcB, -1)).Code);
        Assert.Equal("ST6103", Assert.Throws<StrataStorageException>(() => Crc32CastagnoliChecksum.StampPageChecksum(page, PageManager.PageSize - 2)).Code);
        Assert.Equal("ST6104", Assert.Throws<StrataStorageException>(() => Crc32CastagnoliChecksum.VerifyOrThrow(partA, crcA ^ 1u, context: "cabecalho")).Code);
    }

    [Fact]
    public void XxHash64Verifier_ShouldMatchCanonicalVectorsAndStreamFrames()
    {
        Assert.Equal(0xEF46DB3751D8E999UL, XxHash64Verifier.Compute(ReadOnlySpan<byte>.Empty, 0UL));
        Assert.Equal(0x4BD2F5DA96D170FAUL, XxHash64Verifier.Compute(ReadOnlySpan<byte>.Empty, 99UL));
        Assert.Equal(0x8CB841DB40E6AE83UL, XxHash64Verifier.Compute(Encoding.ASCII.GetBytes("123456789"), 0UL));

        byte[] seq64 = Enumerable.Range(0, 64).Select(i => (byte)((i * 7) & 0xFF)).ToArray();
        Assert.Equal(0xBF3052E3445775D0UL, XxHash64Verifier.Compute(seq64, 0UL));

        byte[] seq37 = Enumerable.Range(0, 37).Select(i => (byte)((i * 13) & 0xFF)).ToArray();
        Assert.Equal(0x0D037D58902EE461UL, XxHash64Verifier.Compute(seq37, 123UL));
        Assert.Equal("0d037d58902ee461", XxHash64Verifier.ComputeHex(seq37, 123UL));
        Assert.True(XxHash64Verifier.VerifyHex(seq37, "0D037D58902EE461", 123UL));

        XxHash64Verifier streaming = new(123UL);
        streaming.Append(seq37.AsSpan(0, 5));
        streaming.Append(seq37.AsSpan(5, 19));
        streaming.Append(seq37.AsSpan(24));
        Assert.Equal(0x0D037D58902EE461UL, streaming.GetCurrentDigest());
        Assert.Equal(37L, streaming.TotalBytesProcessed);

        byte[] walData = new byte[1500];
        for (int i = 0; i < walData.Length; i++)
        {
            walData[i] = (byte)((i * 41 + 3) & 0xFF);
        }

        ulong expectedStreamDigest = XxHash64Verifier.Compute(walData, 777UL);
        using MemoryStream ms = new(walData);
        XxHash64VerificationResult streamResult = XxHash64Verifier.VerifyStream(ms, expectedStreamDigest, 777UL, bufferSize: 128);
        Assert.True(streamResult.IsValid);
        Assert.Equal(walData.Length, streamResult.BytesVerified);

        byte[] frame = new byte[256];
        walData.AsSpan(0, 200).CopyTo(frame.AsSpan(16));
        ulong frameDigest = XxHash64Verifier.StampFrameDigest(frame, digestOffset: 8, seed: 55UL);
        Assert.True(XxHash64Verifier.VerifyFrameDigest(frame, digestOffset: 8, seed: 55UL).IsValid);
        Assert.Equal(frameDigest, BinaryPrimitives.ReadUInt64LittleEndian(frame.AsSpan(8, 8)));

        frame[199] ^= 0x80;
        Assert.False(XxHash64Verifier.VerifyFrameDigest(frame, digestOffset: 8, seed: 55UL).IsValid);

        Assert.Throws<ArgumentNullException>(() => XxHash64Verifier.ComputeStream(null!));
        Assert.Equal("ST6201", Assert.Throws<StrataStorageException>(() => XxHash64Verifier.VerifyOrThrow(seq64, 1UL)).Code);
        Assert.Equal("ST6202", Assert.Throws<StrataStorageException>(() => XxHash64Verifier.ParseHexDigest("zzzz")).Code);
        Assert.Equal("ST6204", Assert.Throws<StrataStorageException>(() => XxHash64Verifier.ComputeStream(new MemoryStream(walData), bufferSize: 16)).Code);
        Assert.Equal("ST6205", Assert.Throws<StrataStorageException>(() => XxHash64Verifier.StampFrameDigest(frame, frame.Length - 4)).Code);
    }

    [Fact]
    public void PageTornWriteDetector_ShouldProtectRestoreDetectTornSectorsAndRecoverMirror()
    {
        PageTornWriteDetector detector = new();
        byte[] page = new byte[PageManager.PageSize];
        Span<byte> payload = detector.GetPayloadSpan(page);
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)((i * 23 + 0xA3) & 0xFF);
        }
        byte[] originalPayload = payload.ToArray();

        byte[] staleWritePage = (byte[])page.Clone();
        detector.ProtectPage(staleWritePage, new PageId(12), writeLsn: 100);
        detector.ProtectPage(page, new PageId(12), writeLsn: 101);

        Assert.Equal((byte)0x01, PageTornWriteDetector.SelectTornPatternForLsn(100));
        Assert.Equal((byte)0x02, PageTornWriteDetector.SelectTornPatternForLsn(101));
        Assert.True(detector.VerifyPage(page, new PageId(12)).IsIntact);

        byte[] restoredCopy = (byte[])page.Clone();
        TornWriteVerificationResult restoreResult = detector.VerifyAndRestorePage(restoredCopy, new PageId(12));
        Assert.True(restoreResult.IsIntact);
        Assert.Equal(TornWriteStatus.Intact, restoreResult.Status);
        Assert.Equal(originalPayload, detector.GetPayloadReadOnlySpan(restoredCopy).ToArray());

        byte[] middleTorn = (byte[])page.Clone();
        Array.Copy(staleWritePage, 3 * 512, middleTorn, 3 * 512, 512);
        Array.Copy(staleWritePage, 5 * 512, middleTorn, 5 * 512, 512);
        TornWriteVerificationResult tornRes = detector.VerifyPage(middleTorn, new PageId(12));
        Assert.False(tornRes.IsIntact);
        Assert.Equal(TornWriteStatus.TornSectorTag, tornRes.Status);
        Assert.Equal(new[] { 3, 5 }, tornRes.CorruptedSectors.ToArray());

        byte[] tailTorn = (byte[])page.Clone();
        Array.Copy(staleWritePage, 7 * 512, tailTorn, 7 * 512, 512);
        TornWriteVerificationResult lsnRes = detector.VerifyPage(tailTorn, new PageId(12));
        Assert.False(lsnRes.IsIntact);
        Assert.Equal(TornWriteStatus.HeaderFooterLsnMismatch, lsnRes.Status);

        byte[] silentFlip = (byte[])page.Clone();
        silentFlip[2 * 512 + 40] ^= 0x10;
        TornWriteVerificationResult crcRes = detector.VerifyPage(silentFlip, new PageId(12));
        Assert.False(crcRes.IsIntact);
        Assert.Equal(TornWriteStatus.ChecksumMismatch, crcRes.Status);

        Assert.Equal(TornWriteStatus.PageIdMismatch, detector.VerifyPage(page, new PageId(99)).Status);

        DualCopyComparisonResult cmp = detector.CompareDualCopies(middleTorn, page);
        Assert.False(cmp.AreIdentical);
        Assert.Equal(3, cmp.FirstDivergentSector);
        Assert.Equal(new[] { 3, 5 }, cmp.DivergentSectors.ToArray());

        byte[] recovered = new byte[PageManager.PageSize];
        TornWriteVerificationResult recRes = detector.RecoverFromDualCopy(middleTorn, page, recovered, new PageId(12));
        Assert.True(recRes.IsIntact);
        Assert.Equal(originalPayload, detector.GetPayloadReadOnlySpan(recovered).ToArray());

        Assert.Equal("ST6303", Assert.Throws<StrataStorageException>(() =>
            detector.RecoverFromDualCopy(middleTorn, tailTorn, recovered, new PageId(12))).Code);
        Assert.Equal("ST6301", Assert.Throws<StrataStorageException>(() =>
            new PageTornWriteDetector(pageSize: 1024, sectorSize: 500)).Code);
        Assert.Equal("ST6302", Assert.Throws<StrataStorageException>(() =>
            detector.ProtectPage(page, PageId.Invalid, writeLsn: 1)).Code);
    }

    [Fact]
    public void PageAlignmentValidator_ShouldValidateIoLayoutsWindowsAndFileGeometry()
    {
        PageAlignmentValidator validator = new(pageSize: 4096, sectorSize: 512, extentPages: 8);

        Assert.True(PageAlignmentValidator.IsPowerOfTwo(4096));
        Assert.False(PageAlignmentValidator.IsPowerOfTwo(3072));
        Assert.Equal(4096L, PageAlignmentValidator.AlignDown(4600, 4096));
        Assert.Equal(8192L, PageAlignmentValidator.AlignUp(4097, 4096));
        Assert.Equal(384L, PageAlignmentValidator.ComputePaddingBytes(128, 512));
        Assert.True(validator.IsExtentAligned(32768));
        Assert.False(validator.IsExtentAligned(4096));
        Assert.Equal(12288L, validator.GetPageFileOffset(3));
        Assert.Equal(3, validator.GetPageIdForOffset(12288L));

        PageIoLayout spanningLayout = validator.ValidateIoRequest(
            fileOffset: 7 * 4096,
            byteLength: 3 * 4096,
            requirePageAlignment: true);
        Assert.Equal(7, spanningLayout.StartPageId);
        Assert.Equal(3, spanningLayout.PageCount);
        Assert.Equal(10, spanningLayout.EndPageIdExclusive);
        Assert.Equal(0, spanningLayout.StartExtentId);
        Assert.Equal(7, spanningLayout.ExtentOffsetPages);
        Assert.True(spanningLayout.SpansExtentBoundary);

        PageIoLayout sectorSpan = validator.ValidateIoRequest(
            fileOffset: 3584,
            byteLength: 4096,
            requirePageAlignment: false);
        Assert.Equal(0, sectorSpan.StartPageId);
        Assert.Equal(2, sectorSpan.PageCount);

        Assert.Equal(AlignmentFailureReason.NotSectorAligned, validator.TryValidateIoRequest(500, 4096).FailureReason);
        Assert.Equal(AlignmentFailureReason.NotPageAligned, validator.TryValidateIoRequest(512, 4096).FailureReason);
        Assert.Equal(AlignmentFailureReason.NotExtentAligned, validator.TryValidateIoRequest(4096, 4096, true, true).FailureReason);

        AlignedSectorWindow rmw = validator.DecomposeToAlignedWindow(logicalOffset: 4100, logicalLength: 600, alignToPage: false);
        Assert.Equal(4096L, rmw.AlignedStartOffset);
        Assert.Equal(1024, rmw.AlignedByteLength);
        Assert.Equal(4, rmw.LeadingTrimBytes);
        Assert.Equal(420, rmw.TrailingPadBytes);
        Assert.Equal(1, rmw.AffectedPageStart);
        Assert.Equal(1, rmw.AffectedPageCount);

        FileAlignmentReport healthy = validator.ValidateFileGeometry(10L * 4096, expectedPageCount: 10);
        Assert.True(healthy.IsValid);
        Assert.Equal(1L, healthy.CompleteExtents);
        Assert.Equal(2, healthy.ResidualPagesInLastExtent);

        FileAlignmentReport truncated = validator.ValidateFileGeometry(4096 + 700, expectedPageCount: 2);
        Assert.False(truncated.IsValid);
        Assert.True(truncated.HasPartialSector);
        Assert.Equal(700L, truncated.TrailingUnalignedBytes);
        Assert.Equal(3, truncated.Issues.Count);

        Assert.Equal("ST6401", Assert.Throws<StrataStorageException>(() => new PageAlignmentValidator(pageSize: 3000)).Code);
        Assert.Equal("ST6402", Assert.Throws<StrataStorageException>(() => PageAlignmentValidator.AlignUp(100, 300)).Code);
        Assert.Equal("ST6403", Assert.Throws<StrataStorageException>(() => PageAlignmentValidator.AlignUp(long.MaxValue - 10, 4096)).Code);
        Assert.Equal("ST6405", Assert.Throws<StrataStorageException>(() => validator.ValidateIoRequest(-1, 4096)).Code);
    }

    [Fact]
    public void SparsePageSerializer_ShouldRoundTripZeroSparseDenseAndRejectCorruption()
    {
        SparsePageSerializer serializer = new(pageSize: PageManager.PageSize, chunkSize: 64);

        byte[] emptyPage = new byte[PageManager.PageSize];
        byte[] emptyEncoded = serializer.Serialize(emptyPage, new PageId(1));
        SparsePageMetadata emptyMeta = serializer.InspectMetadata(emptyEncoded);
        Assert.Equal(SparseEncodingMode.AllZero, emptyMeta.Mode);
        Assert.Equal(SparsePageSerializer.HeaderSize + SparsePageSerializer.FooterSize, emptyEncoded.Length);
        Assert.True(emptyMeta.SpaceSavingsRatio > 0.99);
        Assert.Equal(emptyPage, serializer.Deserialize(emptyEncoded, out PageId restoredZeroId));
        Assert.Equal(1, restoredZeroId.Value);

        byte[] sparsePage = new byte[PageManager.PageSize];
        Encoding.UTF8.GetBytes("header-chunk").CopyTo(sparsePage.AsSpan(0));
        Encoding.UTF8.GetBytes("middle-chunk").CopyTo(sparsePage.AsSpan(17 * 64 + 8));
        Encoding.UTF8.GetBytes("tail-chunk").CopyTo(sparsePage.AsSpan(63 * 64 + 12));

        PageSparsityStats stats = serializer.AnalyzeSparsity(sparsePage);
        Assert.Equal(61, stats.ZeroChunks);
        Assert.Equal(SparseEncodingMode.ChunkedSparse, stats.RecommendedMode);

        byte[] sparseEncoded = serializer.Serialize(sparsePage, new PageId(27));
        SparsePageMetadata sparseMeta = serializer.InspectMetadata(sparseEncoded);
        Assert.Equal(SparseEncodingMode.ChunkedSparse, sparseMeta.Mode);
        Assert.Equal(3, sparseMeta.NonZeroChunkCount);
        Assert.Equal(SparsePageSerializer.HeaderSize + 8 + 3 * 64 + SparsePageSerializer.FooterSize, sparseEncoded.Length);

        byte[] dest = new byte[PageManager.PageSize];
        serializer.DeserializeInto(sparseEncoded, dest, out PageId restoredSparseId);
        Assert.Equal(27, restoredSparseId.Value);
        Assert.Equal(sparsePage, dest);
        Assert.True(serializer.VerifyEnvelopeAndPayload(sparseEncoded));

        byte[] densePage = Enumerable.Range(0, PageManager.PageSize).Select(i => (byte)((i % 250) + 1)).ToArray();
        byte[] denseEncoded = serializer.Serialize(densePage, new PageId(88), allowRawFallback: true);
        Assert.Equal(SparseEncodingMode.RawDense, serializer.InspectMetadata(denseEncoded).Mode);
        Assert.Equal(densePage, serializer.Deserialize(denseEncoded, out _));

        byte[] tamperedEnvelope = (byte[])sparseEncoded.Clone();
        tamperedEnvelope[SparsePageSerializer.HeaderSize + 10] ^= 0x01;
        Assert.False(serializer.VerifyEnvelopeAndPayload(tamperedEnvelope));
        Assert.Equal("ST6505", Assert.Throws<StrataStorageException>(() => serializer.InspectMetadata(tamperedEnvelope)).Code);

        SparsePageSerializer nonByteAlignedBitmap = new(pageSize: 640, chunkSize: 32);
        byte[] p640 = new byte[640];
        p640[5] = 0x7F;
        byte[] enc640 = nonByteAlignedBitmap.Serialize(p640, new PageId(3));
        byte[] badTailBitmap = (byte[])enc640.Clone();
        badTailBitmap[SparsePageSerializer.HeaderSize + 2] |= 0x80;
        uint recomputedCrc = Crc32CastagnoliChecksum.Compute(badTailBitmap.AsSpan(0, badTailBitmap.Length - 4));
        BinaryPrimitives.WriteUInt32LittleEndian(badTailBitmap.AsSpan(badTailBitmap.Length - 4, 4), recomputedCrc);
        Assert.Equal("ST6506", Assert.Throws<StrataStorageException>(() => nonByteAlignedBitmap.Deserialize(badTailBitmap, out _)).Code);

        Assert.Equal("ST6501", Assert.Throws<StrataStorageException>(() => serializer.Serialize(new byte[512])).Code);
        Assert.Equal("ST6502", Assert.Throws<StrataStorageException>(() => serializer.InspectMetadata(new byte[10])).Code);
    }
}
