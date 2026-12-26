using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using Strata.Core.Storage;

namespace Strata.Core.Storage.Compression;

public sealed record Lz4FrameHeader(
    bool IsCompressed,
    int UncompressedSize,
    int PayloadSize,
    uint StoredChecksum,
    bool IsChecksumValid,
    double CompressionRatio);

/// <summary>
/// Compressor de páginas estilo LZ4 em bloco com tabela hash de 4.096 entradas,
/// enquadramento binário com fallback automático para armazenamento raw e verificação FNV-1a.
/// </summary>
public sealed class Lz4LitePageCompressor
{
    public const int DefaultMaxUncompressedBytes = 1024 * 1024;
    public const int FrameHeaderSize = 13;
    public const int FrameTrailerSize = 4;
    public const int FrameOverheadBytes = FrameHeaderSize + FrameTrailerSize;

    private const byte FlagRaw = 0x00;
    private const byte FlagCompressed = 0x01;
    private const int MinMatch = 4;
    private const int LastLiterals = 5;
    private const int MinCompressLength = 13;
    private const int MaxDistance = 65535;
    private const int HashLog = 12;
    private const int HashTableSize = 1 << HashLog;
    private static readonly byte[] Magic = [0x53, 0x4C, 0x5A, 0x34];

    private readonly int _maxUncompressedBytes;

    public Lz4LitePageCompressor(int maxUncompressedBytes = DefaultMaxUncompressedBytes)
    {
        if (maxUncompressedBytes < PageManager.PageSize || maxUncompressedBytes > 64 * 1024 * 1024)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxUncompressedBytes),
                "Max uncompressed size must be between 4096 bytes and 64 MiB.");
        }
        _maxUncompressedBytes = maxUncompressedBytes;
    }

    public int MaxUncompressedBytes => _maxUncompressedBytes;

    public byte[] CompressPage(ReadOnlySpan<byte> pageData, bool allowRawFallback = true)
    {
        if (pageData.Length > _maxUncompressedBytes)
        {
            throw new StrataStorageException(
                "ST6601",
                $"Page payload size ({pageData.Length} bytes) exceeds maximum ({_maxUncompressedBytes} bytes).");
        }

        if (pageData.Length == 0)
        {
            return BuildFrame(FlagRaw, 0, ReadOnlySpan<byte>.Empty);
        }

        byte[] compressed = CompressBlock(pageData);
        if (allowRawFallback && compressed.Length >= pageData.Length)
        {
            return BuildFrame(FlagRaw, pageData.Length, pageData);
        }

        return BuildFrame(FlagCompressed, pageData.Length, compressed);
    }

    public byte[] DecompressPage(ReadOnlySpan<byte> compressedFrame)
    {
        if (!TryParseFrame(
                compressedFrame,
                verifyChecksum: true,
                out bool isCompressed,
                out int uncompressedSize,
                out int payloadSize,
                out _,
                out bool checksumValid,
                out string errorCode,
                out string errorMessage))
        {
            throw new StrataStorageException(errorCode, errorMessage);
        }

        if (!checksumValid)
        {
            throw new StrataStorageException("ST6604", "LZ4 page frame FNV-1a checksum mismatch.");
        }

        ReadOnlySpan<byte> payload = compressedFrame.Slice(FrameHeaderSize, payloadSize);
        if (!isCompressed)
        {
            if (payload.Length != uncompressedSize)
            {
                throw new StrataStorageException(
                    "ST6603",
                    $"Raw LZ4 page payload length ({payload.Length}) mismatches header length ({uncompressedSize}).");
            }
            return payload.ToArray();
        }

        return DecompressBlock(payload, uncompressedSize);
    }

    public bool TryDecompressPage(ReadOnlySpan<byte> compressedFrame, out byte[] decompressed)
    {
        if (!TryParseFrame(
                compressedFrame,
                verifyChecksum: true,
                out bool isCompressed,
                out int uncompressedSize,
                out int payloadSize,
                out _,
                out bool checksumValid,
                out _,
                out _) || !checksumValid)
        {
            decompressed = Array.Empty<byte>();
            return false;
        }

        ReadOnlySpan<byte> payload = compressedFrame.Slice(FrameHeaderSize, payloadSize);
        if (!isCompressed)
        {
            if (payload.Length != uncompressedSize)
            {
                decompressed = Array.Empty<byte>();
                return false;
            }
            decompressed = payload.ToArray();
            return true;
        }

        return TryDecompressBlock(payload, uncompressedSize, out decompressed, out _, out _);
    }

    public byte[] CompressBlock(ReadOnlySpan<byte> input)
    {
        if (input.Length > _maxUncompressedBytes)
        {
            throw new StrataStorageException(
                "ST6601",
                $"Input block size ({input.Length} bytes) exceeds maximum ({_maxUncompressedBytes} bytes).");
        }

        if (input.Length == 0)
        {
            return Array.Empty<byte>();
        }

        if (input.Length < MinCompressLength)
        {
            byte[] tiny = new byte[1 + input.Length];
            tiny[0] = (byte)(input.Length << 4);
            input.CopyTo(tiny.AsSpan(1));
            return tiny;
        }

        List<byte> output = new(Math.Max(32, input.Length / 2));
        int[] hashTable = new int[HashTableSize];
        Array.Fill(hashTable, -1);

        int anchor = 0;
        int ip = 1;
        int matchLimit = input.Length - LastLiterals;
        int ipLimit = input.Length - 9;
        hashTable[HashSequence(input, 0)] = 0;

        while (ip <= ipLimit)
        {
            int hash = HashSequence(input, ip);
            int refPos = hashTable[hash];
            hashTable[hash] = ip;

            if (refPos < 0 || ip - refPos > MaxDistance || !MatchFourBytes(input, refPos, ip))
            {
                ip++;
                continue;
            }

            int matchStart = ip;
            while (matchStart > anchor && refPos > 0 && input[matchStart - 1] == input[refPos - 1])
            {
                matchStart--;
                refPos--;
            }

            int litLen = matchStart - anchor;
            int matchEnd = ip + MinMatch;
            int refEnd = refPos + (ip - matchStart) + MinMatch;
            while (matchEnd < matchLimit && input[matchEnd] == input[refEnd])
            {
                matchEnd++;
                refEnd++;
            }

            int matchLen = matchEnd - matchStart;
            int extraMatch = matchLen - MinMatch;
            int offset = matchStart - refPos;

            byte litNib = (byte)Math.Min(litLen, 15);
            byte matchNib = (byte)Math.Min(extraMatch, 15);
            output.Add((byte)((litNib << 4) | matchNib));

            if (litLen >= 15)
            {
                WriteExtraLength(output, litLen - 15);
            }

            AppendSpan(output, input.Slice(anchor, litLen));
            output.Add((byte)(offset & 0xFF));
            output.Add((byte)((offset >> 8) & 0xFF));

            if (extraMatch >= 15)
            {
                WriteExtraLength(output, extraMatch - 15);
            }

            ip = matchEnd;
            anchor = ip;
            if (ip <= ipLimit && ip - 2 >= 0)
            {
                hashTable[HashSequence(input, ip - 2)] = ip - 2;
            }
        }

        int lastLitLen = input.Length - anchor;
        byte lastLitNib = (byte)Math.Min(lastLitLen, 15);
        output.Add((byte)(lastLitNib << 4));
        if (lastLitLen >= 15)
        {
            WriteExtraLength(output, lastLitLen - 15);
        }
        AppendSpan(output, input.Slice(anchor, lastLitLen));

        return output.ToArray();
    }

    public byte[] DecompressBlock(ReadOnlySpan<byte> compressedBlock, int expectedUncompressedLength)
    {
        if (!TryDecompressBlock(
                compressedBlock,
                expectedUncompressedLength,
                out byte[] result,
                out string errorCode,
                out string errorMessage))
        {
            throw new StrataStorageException(errorCode, errorMessage);
        }
        return result;
    }

    public Lz4FrameHeader InspectFrame(ReadOnlySpan<byte> compressedFrame)
    {
        if (!TryParseFrame(
                compressedFrame,
                verifyChecksum: true,
                out bool isCompressed,
                out int uncompressedSize,
                out int payloadSize,
                out uint storedChecksum,
                out bool checksumValid,
                out string errorCode,
                out string errorMessage))
        {
            throw new StrataStorageException(errorCode, errorMessage);
        }

        double ratio = ComputeCompressionRatio(uncompressedSize, compressedFrame.Length);
        return new Lz4FrameHeader(isCompressed, uncompressedSize, payloadSize, storedChecksum, checksumValid, ratio);
    }

    public bool VerifyChecksum(ReadOnlySpan<byte> compressedFrame)
    {
        return TryParseFrame(
            compressedFrame,
            verifyChecksum: true,
            out _,
            out _,
            out _,
            out _,
            out bool checksumValid,
            out _,
            out _) && checksumValid;
    }

    public static double ComputeCompressionRatio(int uncompressedSize, int compressedSize)
    {
        if (uncompressedSize < 0 || compressedSize < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(uncompressedSize), "Sizes must be non-negative.");
        }
        if (compressedSize == 0)
        {
            return uncompressedSize == 0 ? 1.0 : 0.0;
        }
        return (double)uncompressedSize / compressedSize;
    }

    private bool TryDecompressBlock(
        ReadOnlySpan<byte> compressed,
        int expectedLength,
        out byte[] result,
        out string errorCode,
        out string errorMessage)
    {
        result = Array.Empty<byte>();
        errorCode = string.Empty;
        errorMessage = string.Empty;

        if (expectedLength < 0 || expectedLength > _maxUncompressedBytes)
        {
            errorCode = "ST6605";
            errorMessage = $"Invalid expected uncompressed length: {expectedLength}.";
            return false;
        }

        if (expectedLength == 0)
        {
            if (!compressed.IsEmpty)
            {
                errorCode = "ST6606";
                errorMessage = "Expected empty uncompressed block, but compressed payload is non-empty.";
                return false;
            }
            return true;
        }

        if (compressed.IsEmpty)
        {
            errorCode = "ST6606";
            errorMessage = "Compressed LZ4 block is empty for non-empty target size.";
            return false;
        }

        byte[] output = new byte[expectedLength];
        int inPos = 0;
        int outPos = 0;

        while (inPos < compressed.Length)
        {
            byte token = compressed[inPos++];
            int litLen = token >> 4;
            if (litLen == 15)
            {
                if (!TryReadExtraLength(compressed, ref inPos, ref litLen, expectedLength - outPos))
                {
                    errorCode = "ST6607";
                    errorMessage = "Truncated or overflowing literal length in LZ4 block.";
                    return false;
                }
            }

            if (litLen > compressed.Length - inPos || litLen > expectedLength - outPos)
            {
                errorCode = "ST6607";
                errorMessage = "LZ4 literal run exceeds input or output bounds.";
                return false;
            }

            compressed.Slice(inPos, litLen).CopyTo(output.AsSpan(outPos, litLen));
            inPos += litLen;
            outPos += litLen;

            if (inPos == compressed.Length)
            {
                break;
            }

            if (outPos == expectedLength || inPos + 2 > compressed.Length)
            {
                errorCode = "ST6608";
                errorMessage = "Truncated or misplaced match offset in LZ4 block.";
                return false;
            }

            ushort offset = BinaryPrimitives.ReadUInt16LittleEndian(compressed.Slice(inPos, 2));
            inPos += 2;
            if (offset == 0 || offset > outPos)
            {
                errorCode = "ST6608";
                errorMessage = $"Invalid LZ4 match back-reference offset ({offset}) at output position {outPos}.";
                return false;
            }

            int matchLen = (token & 0x0F) + MinMatch;
            if ((token & 0x0F) == 15)
            {
                if (!TryReadExtraLength(compressed, ref inPos, ref matchLen, expectedLength - outPos))
                {
                    errorCode = "ST6609";
                    errorMessage = "Truncated or overflowing match length in LZ4 block.";
                    return false;
                }
            }

            if (matchLen > expectedLength - outPos)
            {
                errorCode = "ST6609";
                errorMessage = "LZ4 match run exceeds expected uncompressed size.";
                return false;
            }

            for (int i = 0; i < matchLen; i++)
            {
                output[outPos + i] = output[outPos - offset + i];
            }
            outPos += matchLen;

            if (inPos == compressed.Length)
            {
                break;
            }
            if (outPos == expectedLength)
            {
                errorCode = "ST6606";
                errorMessage = "Unexpected trailing bytes after full LZ4 block decompression.";
                return false;
            }
        }

        if (outPos != expectedLength)
        {
            errorCode = "ST6606";
            errorMessage = $"Decompressed size ({outPos}) does not match expected size ({expectedLength}).";
            return false;
        }

        result = output;
        return true;
    }

    private bool TryParseFrame(
        ReadOnlySpan<byte> frame,
        bool verifyChecksum,
        out bool isCompressed,
        out int uncompressedSize,
        out int payloadSize,
        out uint storedChecksum,
        out bool checksumValid,
        out string errorCode,
        out string errorMessage)
    {
        isCompressed = false;
        uncompressedSize = 0;
        payloadSize = 0;
        storedChecksum = 0;
        checksumValid = false;
        errorCode = string.Empty;
        errorMessage = string.Empty;

        if (frame.Length < FrameOverheadBytes)
        {
            errorCode = "ST6602";
            errorMessage = $"LZ4 page frame truncated ({frame.Length} bytes, minimum {FrameOverheadBytes}).";
            return false;
        }

        if (!frame[..4].SequenceEqual(Magic))
        {
            errorCode = "ST6602";
            errorMessage = "Invalid LZ4 page frame magic header.";
            return false;
        }

        byte flags = frame[4];
        if (flags != FlagRaw && flags != FlagCompressed)
        {
            errorCode = "ST6602";
            errorMessage = $"Unsupported LZ4 page frame flags: 0x{flags:X2}.";
            return false;
        }

        isCompressed = flags == FlagCompressed;
        uncompressedSize = BinaryPrimitives.ReadInt32LittleEndian(frame.Slice(5, 4));
        payloadSize = BinaryPrimitives.ReadInt32LittleEndian(frame.Slice(9, 4));

        if (uncompressedSize < 0 || uncompressedSize > _maxUncompressedBytes || payloadSize < 0)
        {
            errorCode = "ST6603";
            errorMessage = $"Invalid sizes in LZ4 page frame (uncompressed={uncompressedSize}, payload={payloadSize}).";
            return false;
        }

        long expectedTotal = (long)FrameOverheadBytes + payloadSize;
        if (frame.Length != expectedTotal)
        {
            errorCode = "ST6603";
            errorMessage = $"LZ4 frame size ({frame.Length}) mismatches declared total ({expectedTotal}).";
            return false;
        }

        int trailerOffset = FrameHeaderSize + payloadSize;
        storedChecksum = BinaryPrimitives.ReadUInt32LittleEndian(frame.Slice(trailerOffset, 4));
        if (verifyChecksum)
        {
            uint computed = ComputeFnv1a32(frame[..trailerOffset]);
            checksumValid = storedChecksum == computed;
        }
        else
        {
            checksumValid = true;
        }

        return true;
    }

    private static byte[] BuildFrame(byte flags, int uncompressedSize, ReadOnlySpan<byte> payload)
    {
        byte[] frame = new byte[FrameOverheadBytes + payload.Length];
        Magic.AsSpan().CopyTo(frame.AsSpan(0, 4));
        frame[4] = flags;
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(5, 4), uncompressedSize);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(9, 4), payload.Length);
        payload.CopyTo(frame.AsSpan(FrameHeaderSize));
        int trailerOffset = FrameHeaderSize + payload.Length;
        uint checksum = ComputeFnv1a32(frame.AsSpan(0, trailerOffset));
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(trailerOffset, 4), checksum);
        return frame;
    }

    private static int HashSequence(ReadOnlySpan<byte> input, int pos)
    {
        uint val = BinaryPrimitives.ReadUInt32LittleEndian(input.Slice(pos, 4));
        return (int)((val * 2654435761U) >> (32 - HashLog));
    }

    private static bool MatchFourBytes(ReadOnlySpan<byte> input, int a, int b)
    {
        return BinaryPrimitives.ReadUInt32LittleEndian(input.Slice(a, 4)) ==
               BinaryPrimitives.ReadUInt32LittleEndian(input.Slice(b, 4));
    }

    private static void WriteExtraLength(List<byte> output, int remainder)
    {
        while (remainder >= 255)
        {
            output.Add(255);
            remainder -= 255;
        }
        output.Add((byte)remainder);
    }

    private static bool TryReadExtraLength(
        ReadOnlySpan<byte> input,
        ref int pos,
        ref int length,
        int maxAllowed)
    {
        byte b;
        do
        {
            if (pos >= input.Length)
            {
                return false;
            }
            b = input[pos++];
            if (b > maxAllowed - length)
            {
                return false;
            }
            length += b;
        }
        while (b == 255);
        return true;
    }

    private static void AppendSpan(List<byte> output, ReadOnlySpan<byte> slice)
    {
        for (int i = 0; i < slice.Length; i++)
        {
            output.Add(slice[i]);
        }
    }

    private static uint ComputeFnv1a32(ReadOnlySpan<byte> data)
    {
        uint hash = 2166136261U;
        for (int i = 0; i < data.Length; i++)
        {
            hash ^= data[i];
            hash *= 16777619U;
        }
        return hash;
    }
}
