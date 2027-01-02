using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Strata.Core.Storage.Checksums;

namespace Strata.Core.Storage.Forensics;

public enum CorruptionPatternKind
{
    None = 0,
    SingleBitFlip = 1,
    MultiBitBurst = 2,
    ZeroedRegion = 3,
    UniformFill = 4,
    LocalizedBlock = 5,
    WidespreadCorruption = 6
}

public sealed record ChecksumVerificationResult(
    int PageId,
    bool IsValid,
    uint ExpectedChecksum,
    uint ActualChecksum,
    int BytesInspected);

public sealed record SectorMismatchDetail(
    int SectorIndex,
    int StartOffset,
    int EndOffset,
    uint ExpectedChecksum,
    uint ActualChecksum);

public sealed record SectorMismatchReport(
    int PageId,
    bool IsIntact,
    int TotalSectors,
    int SectorSize,
    IReadOnlyList<SectorMismatchDetail> CorruptSectors);

public sealed record ByteDiffRange(
    int StartOffset,
    int EndOffsetExclusive,
    int FlippedBitCount,
    bool AllActualBytesZero,
    bool AllActualBytesUniform)
{
    public int Length => EndOffsetExclusive - StartOffset;
}

public sealed class ChecksumMismatchLocator
{
    public const int DefaultSectorSize = 512;

    private readonly int _sectorSize;

    public ChecksumMismatchLocator(int sectorSize = DefaultSectorSize)
    {
        if (sectorSize < 64 || !BitOperations.IsPow2((uint)sectorSize))
        {
            throw new ArgumentOutOfRangeException(
                nameof(sectorSize),
                sectorSize,
                "Sector size must be a power of two and at least 64 bytes.");
        }

        _sectorSize = sectorSize;
    }

    public int SectorSize => _sectorSize;

    public ChecksumVerificationResult VerifyPage(
        ReadOnlySpan<byte> pageBuffer,
        uint expectedPageChecksum,
        int pageId = -1)
    {
        uint actual = Crc32CastagnoliChecksum.Compute(pageBuffer);
        return new ChecksumVerificationResult(pageId, actual == expectedPageChecksum, expectedPageChecksum, actual, pageBuffer.Length);
    }

    public uint[] ComputeSectorChecksums(ReadOnlySpan<byte> pageBuffer)
    {
        if (pageBuffer.IsEmpty)
        {
            return Array.Empty<uint>();
        }

        int sectorCount = (pageBuffer.Length + _sectorSize - 1) / _sectorSize;
        uint[] checksums = new uint[sectorCount];

        for (int i = 0; i < sectorCount; i++)
        {
            int start = i * _sectorSize;
            int length = Math.Min(_sectorSize, pageBuffer.Length - start);
            checksums[i] = Crc32CastagnoliChecksum.Compute(pageBuffer.Slice(start, length));
        }

        return checksums;
    }

    public SectorMismatchReport LocateCorruptSectors(
        ReadOnlySpan<byte> pageBuffer,
        ReadOnlySpan<uint> expectedSectorChecksums,
        int pageId = -1)
    {
        uint[] actualChecksums = ComputeSectorChecksums(pageBuffer);
        if (actualChecksums.Length != expectedSectorChecksums.Length)
        {
            throw new ArgumentException(
                $"Expected {actualChecksums.Length} sector checksums for a {pageBuffer.Length}-byte buffer, received {expectedSectorChecksums.Length}.",
                nameof(expectedSectorChecksums));
        }

        List<SectorMismatchDetail> corrupt = new();
        for (int i = 0; i < actualChecksums.Length; i++)
        {
            if (actualChecksums[i] != expectedSectorChecksums[i])
            {
                int start = i * _sectorSize;
                int end = Math.Min(start + _sectorSize, pageBuffer.Length);
                corrupt.Add(new SectorMismatchDetail(i, start, end, expectedSectorChecksums[i], actualChecksums[i]));
            }
        }

        return new SectorMismatchReport(pageId, corrupt.Count == 0, actualChecksums.Length, _sectorSize, corrupt);
    }

    public static int FindFirstMismatchOffset(ReadOnlySpan<byte> actual, ReadOnlySpan<byte> reference)
    {
        int minLength = Math.Min(actual.Length, reference.Length);
        for (int i = 0; i < minLength; i++)
        {
            if (actual[i] != reference[i])
            {
                return i;
            }
        }

        return actual.Length == reference.Length ? -1 : minLength;
    }

    public static IReadOnlyList<ByteDiffRange> LocateByteDiffRanges(
        ReadOnlySpan<byte> actual,
        ReadOnlySpan<byte> reference,
        int mergeGapBytes = 0)
    {
        if (actual.Length != reference.Length)
        {
            throw new ArgumentException(
                $"Buffer length mismatch: actual={actual.Length}, reference={reference.Length}.");
        }
        if (mergeGapBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(mergeGapBytes), mergeGapBytes, "Merge gap cannot be negative.");
        }

        List<ByteDiffRange> ranges = new();
        int index = 0;

        while (index < actual.Length)
        {
            if (actual[index] == reference[index])
            {
                index++;
                continue;
            }

            int start = index;
            int end = index + 1;
            int flippedBits = 0;
            bool allZero = true;
            bool allUniform = true;
            byte uniformByte = actual[start];

            while (index < actual.Length)
            {
                if (actual[index] != reference[index])
                {
                    int delta = actual[index] ^ reference[index];
                    flippedBits += BitOperations.PopCount((uint)delta);
                    if (actual[index] != 0)
                    {
                        allZero = false;
                    }
                    if (actual[index] != uniformByte)
                    {
                        allUniform = false;
                    }

                    end = index + 1;
                    index++;
                    continue;
                }

                int nextDiff = index;
                while (nextDiff < actual.Length && nextDiff - end <= mergeGapBytes && actual[nextDiff] == reference[nextDiff])
                {
                    nextDiff++;
                }

                if (nextDiff < actual.Length && nextDiff - end <= mergeGapBytes)
                {
                    for (int g = index; g < nextDiff; g++)
                    {
                        if (actual[g] != 0)
                        {
                            allZero = false;
                        }
                        if (actual[g] != uniformByte)
                        {
                            allUniform = false;
                        }
                    }
                    index = nextDiff;
                }
                else
                {
                    break;
                }
            }

            ranges.Add(new ByteDiffRange(start, end, flippedBits, allZero, allUniform));
        }

        return ranges;
    }

    public static CorruptionPatternKind ClassifyCorruptionPattern(
        IReadOnlyList<ByteDiffRange> diffRanges,
        int pageSize)
    {
        ArgumentNullException.ThrowIfNull(diffRanges);
        if (pageSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pageSize), pageSize, "Page size must be positive.");
        }

        if (diffRanges.Count == 0)
        {
            return CorruptionPatternKind.None;
        }

        int totalChangedBytes = diffRanges.Sum(static r => r.Length);
        int totalFlippedBits = diffRanges.Sum(static r => r.FlippedBitCount);

        if (totalFlippedBits == 1 && diffRanges.Count == 1)
        {
            return CorruptionPatternKind.SingleBitFlip;
        }

        if (diffRanges.Count == 1 && diffRanges[0].Length >= 16 && diffRanges[0].AllActualBytesZero)
        {
            return CorruptionPatternKind.ZeroedRegion;
        }

        if (diffRanges.Count == 1 && diffRanges[0].Length >= 16 && diffRanges[0].AllActualBytesUniform)
        {
            return CorruptionPatternKind.UniformFill;
        }

        if (totalChangedBytes <= 8 && diffRanges.Count == 1)
        {
            return CorruptionPatternKind.MultiBitBurst;
        }

        double ratio = (double)totalChangedBytes / pageSize;
        if (ratio <= 0.25 && diffRanges.Count <= 2)
        {
            return CorruptionPatternKind.LocalizedBlock;
        }

        return CorruptionPatternKind.WidespreadCorruption;
    }
}
