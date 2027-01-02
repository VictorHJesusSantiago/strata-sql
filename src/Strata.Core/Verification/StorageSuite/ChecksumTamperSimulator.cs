using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using Strata.Core.Storage;
using Strata.Core.Storage.Checksums;

namespace Strata.Core.Verification.StorageSuite;

public enum TamperMode
{
    SingleBitFlip = 0,
    ByteBurst = 1,
    HeaderMagicCorrupt = 2,
    SectorTailFlip = 3,
    FooterLsnDrift = 4,
    PageIdSwap = 5
}

public sealed record TamperTrialResult(
    TamperMode Mode,
    bool CrcDetected,
    bool XxHashDetected,
    bool TornDetectorFlagged,
    bool DualCopyRecovered,
    TornWriteStatus ReportedStatus);

public sealed record TamperSuiteReport(
    int TotalTrials,
    int CrcDetections,
    int XxHashDetections,
    int TornDetections,
    int DualCopyRecoveries,
    bool MaskRoundTripOk,
    bool Passed,
    IReadOnlyList<TamperTrialResult> Trials);

public sealed class ChecksumTamperSimulator
{
    private const int ChecksumOffset = 0;
    private const int DigestOffset = 8;

    public TamperTrialResult RunTrial(TamperMode mode, int pageIdValue = 5, long writeLsn = 1024, int seed = 303)
    {
        Random rng = new(seed + (int)mode * 17);
        PageTornWriteDetector detector = new();
        PageId pageId = new(pageIdValue);

        byte[] cleanPage = new byte[PageManager.PageSize];
        Span<byte> payload = detector.GetPayloadSpan(cleanPage);
        rng.NextBytes(payload);
        detector.ProtectPage(cleanPage, pageId, writeLsn);

        byte[] crcPage = new byte[PageManager.PageSize];
        rng.NextBytes(crcPage);
        uint crcOriginal = Crc32CastagnoliChecksum.StampPageChecksum(crcPage, ChecksumOffset, pageIdValue);
        ulong xxOriginal = XxHash64Verifier.StampFrameDigest(crcPage, DigestOffset, (ulong)pageIdValue);

        byte[] tamperedTorn = (byte[])cleanPage.Clone();
        byte[] tamperedDigest = (byte[])crcPage.Clone();
        ApplyTamper(tamperedTorn, mode, writeLsn);
        ApplyTamper(tamperedDigest, mode, writeLsn);

        bool crcDetected = !Crc32CastagnoliChecksum.VerifyPageChecksum(tamperedDigest, ChecksumOffset, pageIdValue).IsValid
            || Crc32CastagnoliChecksum.Verify(tamperedDigest, crcOriginal, Crc32CastagnoliChecksum.DerivePageSeed(pageIdValue)) == false;
        bool xxDetected = !XxHash64Verifier.VerifyFrameDigest(tamperedDigest, DigestOffset, (ulong)pageIdValue).IsValid
            || !XxHash64Verifier.Verify(tamperedDigest, xxOriginal, (ulong)pageIdValue);

        TornWriteVerificationResult tornResult = detector.VerifyPage(tamperedTorn, pageId);
        bool tornFlagged = !tornResult.IsIntact;

        byte[] recovered = new byte[PageManager.PageSize];
        TornWriteVerificationResult recoverResult = detector.RecoverFromDualCopy(
            tamperedTorn,
            cleanPage,
            recovered,
            pageId);
        bool recoveredOk = recoverResult.IsIntact;

        return new TamperTrialResult(
            mode,
            crcDetected,
            xxDetected,
            tornFlagged,
            recoveredOk,
            tornResult.Status);
    }

    public TamperSuiteReport RunAllModes(int seed = 303)
    {
        TamperMode[] modes = Enum.GetValues<TamperMode>();
        List<TamperTrialResult> trials = new(modes.Length);
        int crcHits = 0;
        int xxHits = 0;
        int tornHits = 0;
        int recoveries = 0;

        foreach (TamperMode mode in modes)
        {
            TamperTrialResult result = RunTrial(mode, pageIdValue: 9, writeLsn: 4096, seed: seed);
            trials.Add(result);
            if (result.CrcDetected) crcHits++;
            if (result.XxHashDetected) xxHits++;
            if (result.TornDetectorFlagged) tornHits++;
            if (result.DualCopyRecovered) recoveries++;
        }

        bool maskOk = VerifyMaskRoundTrip(seed);
        bool passed = crcHits == modes.Length
            && xxHits == modes.Length
            && tornHits == modes.Length
            && recoveries == modes.Length
            && maskOk;

        return new TamperSuiteReport(
            modes.Length,
            crcHits,
            xxHits,
            tornHits,
            recoveries,
            maskOk,
            passed,
            trials);
    }

    public static bool VerifyMaskRoundTrip(int seed)
    {
        Random rng = new(seed);
        byte[] sample = new byte[256];
        rng.NextBytes(sample);
        uint raw = Crc32CastagnoliChecksum.Compute(sample);
        uint masked = Crc32CastagnoliChecksum.Mask(raw);
        uint unmasked = Crc32CastagnoliChecksum.Unmask(masked);
        return raw == unmasked && masked != raw;
    }

    private static void ApplyTamper(byte[] page, TamperMode mode, long writeLsn)
    {
        int footerStart = page.Length - PageTornWriteDetector.FooterReservedBytes;
        switch (mode)
        {
            case TamperMode.SingleBitFlip:
                page[512] ^= 0x01;
                break;
            case TamperMode.ByteBurst:
                for (int i = 600; i < 616; i++)
                {
                    page[i] ^= 0xA5;
                }
                break;
            case TamperMode.HeaderMagicCorrupt:
                page[0] ^= 0xFF;
                break;
            case TamperMode.SectorTailFlip:
                int sectorTail = PageTornWriteDetector.DefaultSectorSize * 2 - 1;
                page[sectorTail] ^= 0x03;
                break;
            case TamperMode.FooterLsnDrift:
                BinaryPrimitives.WriteInt64LittleEndian(page.AsSpan(footerStart, 8), writeLsn + 99);
                break;
            case TamperMode.PageIdSwap:
                int currentPageId = BinaryPrimitives.ReadInt32LittleEndian(page.AsSpan(4, 4));
                BinaryPrimitives.WriteInt32LittleEndian(page.AsSpan(4, 4), currentPageId + 1);
                BinaryPrimitives.WriteInt32LittleEndian(page.AsSpan(footerStart + 8, 4), currentPageId + 1);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported tamper mode.");
        }
    }
}
