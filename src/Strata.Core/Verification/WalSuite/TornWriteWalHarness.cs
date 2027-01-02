using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace Strata.Core.Verification.WalSuite;

public enum TornWriteMode
{
    TruncateTail,
    BitFlip,
    ZeroTail,
    CorruptMagic,
    CorruptLength
}

public sealed record TornWalFrame(
    long Lsn,
    long TxId,
    byte FrameType,
    ReadOnlyMemory<byte> Payload);

public sealed record TornWriteRecoveryResult(
    IReadOnlyList<TornWalFrame> RecoveredFrames,
    long LastValidLsn,
    int ValidByteOffset,
    bool TornFrameDetected,
    string? Diagnostic);

public sealed class TornWriteWalHarness
{
    public const uint FrameMagic = 0x5354574Cu;
    public const byte FormatVersion = 1;
    public const int HeaderSize = 28;
    public const int FooterSize = 4;
    public const int MaxPayloadSize = 16 * 1024 * 1024;

    private static readonly uint[] s_crcTable = BuildCrc32Table();

    public byte[] EncodeFrame(TornWalFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Lsn <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(frame), "Frame LSN must be positive.");
        }

        if (frame.Payload.Length > MaxPayloadSize)
        {
            throw new ArgumentOutOfRangeException(nameof(frame), "Payload exceeds maximum supported frame size.");
        }

        int totalSize = HeaderSize + frame.Payload.Length + FooterSize;
        byte[] buffer = new byte[totalSize];
        Span<byte> span = buffer.AsSpan();

        BinaryPrimitives.WriteUInt32LittleEndian(span[0..4], FrameMagic);
        span[4] = FormatVersion;
        span[5] = frame.FrameType;
        span[6] = 0;
        span[7] = 0;
        BinaryPrimitives.WriteInt64LittleEndian(span[8..16], frame.Lsn);
        BinaryPrimitives.WriteInt64LittleEndian(span[16..24], frame.TxId);
        BinaryPrimitives.WriteInt32LittleEndian(span[24..28], frame.Payload.Length);

        frame.Payload.Span.CopyTo(span[HeaderSize..(HeaderSize + frame.Payload.Length)]);

        uint crc = ComputeCrc32(span[0..(HeaderSize + frame.Payload.Length)]);
        BinaryPrimitives.WriteUInt32LittleEndian(span[(HeaderSize + frame.Payload.Length)..totalSize], crc);
        return buffer;
    }

    public byte[] SerializeLog(IEnumerable<TornWalFrame> frames)
    {
        ArgumentNullException.ThrowIfNull(frames);
        List<byte> combined = [];
        long previousLsn = 0;

        foreach (TornWalFrame frame in frames)
        {
            if (frame.Lsn <= previousLsn)
            {
                throw new InvalidOperationException(
                    $"LSN must be strictly increasing; saw {frame.Lsn} after {previousLsn}.");
            }

            combined.AddRange(EncodeFrame(frame));
            previousLsn = frame.Lsn;
        }

        return [.. combined];
    }

    public byte[] InjectTornWrite(byte[] logBytes, TornWriteMode mode, int frameIndex, int parameter)
    {
        ArgumentNullException.ThrowIfNull(logBytes);
        if (logBytes.Length == 0)
        {
            throw new ArgumentException("Log buffer cannot be empty.", nameof(logBytes));
        }

        int frameOffset = LocateFrameOffset(logBytes, frameIndex);
        int payloadLen = BinaryPrimitives.ReadInt32LittleEndian(logBytes.AsSpan(frameOffset + 24, 4));
        int frameLen = HeaderSize + payloadLen + FooterSize;
        byte[] mutated = (byte[])logBytes.Clone();

        switch (mode)
        {
            case TornWriteMode.TruncateTail:
                int keepInFrame = Math.Clamp(parameter, 1, frameLen - 1);
                return mutated[..(frameOffset + keepInFrame)];

            case TornWriteMode.BitFlip:
                int flipOffset = frameOffset + Math.Clamp(parameter, 0, frameLen - 1);
                mutated[flipOffset] ^= 0x5A;
                return mutated;

            case TornWriteMode.ZeroTail:
                int zeroStart = frameOffset + Math.Clamp(parameter, 0, frameLen - 1);
                Array.Clear(mutated, zeroStart, mutated.Length - zeroStart);
                return mutated;

            case TornWriteMode.CorruptMagic:
                mutated[frameOffset] ^= 0xFF;
                return mutated;

            case TornWriteMode.CorruptLength:
                int bogusLength = Math.Max(payloadLen + Math.Max(parameter, 64), MaxPayloadSize + 1);
                BinaryPrimitives.WriteInt32LittleEndian(mutated.AsSpan(frameOffset + 24, 4), bogusLength);
                return mutated;

            default:
                throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported torn write mode.");
        }
    }

    public TornWriteRecoveryResult Recover(ReadOnlySpan<byte> logBytes)
    {
        List<TornWalFrame> recovered = [];
        int offset = 0;
        long lastValidLsn = 0;

        while (offset < logBytes.Length)
        {
            int remaining = logBytes.Length - offset;
            if (remaining < HeaderSize + FooterSize)
            {
                return new TornWriteRecoveryResult(
                    recovered, lastValidLsn, offset, true,
                    $"Truncated header at byte offset {offset} ({remaining} bytes remaining).");
            }

            ReadOnlySpan<byte> header = logBytes[offset..(offset + HeaderSize)];
            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(header[0..4]);
            if (magic != FrameMagic)
            {
                return new TornWriteRecoveryResult(
                    recovered, lastValidLsn, offset, true,
                    $"Invalid frame magic 0x{magic:X8} at byte offset {offset}.");
            }

            byte version = header[4];
            if (version != FormatVersion)
            {
                return new TornWriteRecoveryResult(
                    recovered, lastValidLsn, offset, true,
                    $"Unsupported frame version {version} at byte offset {offset}.");
            }

            int payloadLength = BinaryPrimitives.ReadInt32LittleEndian(header[24..28]);
            if (payloadLength < 0 || payloadLength > MaxPayloadSize)
            {
                return new TornWriteRecoveryResult(
                    recovered, lastValidLsn, offset, true,
                    $"Corrupt payload length {payloadLength} at byte offset {offset}.");
            }

            int frameSize = HeaderSize + payloadLength + FooterSize;
            if (remaining < frameSize)
            {
                return new TornWriteRecoveryResult(
                    recovered, lastValidLsn, offset, true,
                    $"Truncated frame payload at offset {offset}; expected {frameSize} bytes, found {remaining}.");
            }

            uint expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(
                logBytes[(offset + HeaderSize + payloadLength)..(offset + frameSize)]);
            uint actualCrc = ComputeCrc32(logBytes[offset..(offset + HeaderSize + payloadLength)]);
            if (actualCrc != expectedCrc)
            {
                return new TornWriteRecoveryResult(
                    recovered, lastValidLsn, offset, true,
                    $"CRC mismatch at offset {offset}; expected 0x{expectedCrc:X8}, computed 0x{actualCrc:X8}.");
            }

            long lsn = BinaryPrimitives.ReadInt64LittleEndian(header[8..16]);
            if (lsn <= lastValidLsn)
            {
                return new TornWriteRecoveryResult(
                    recovered, lastValidLsn, offset, true,
                    $"Non-monotonic LSN {lsn} after {lastValidLsn} at offset {offset}.");
            }

            long txId = BinaryPrimitives.ReadInt64LittleEndian(header[16..24]);
            byte frameType = header[5];
            byte[] payloadCopy = logBytes[(offset + HeaderSize)..(offset + HeaderSize + payloadLength)].ToArray();

            recovered.Add(new TornWalFrame(lsn, txId, frameType, payloadCopy));
            lastValidLsn = lsn;
            offset += frameSize;
        }

        return new TornWriteRecoveryResult(recovered, lastValidLsn, offset, false, null);
    }

    public bool VerifyPrefixIntegrity(IReadOnlyList<TornWalFrame> expected, TornWriteRecoveryResult actual)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(actual);
        if (actual.RecoveredFrames.Count > expected.Count)
        {
            return false;
        }

        for (int i = 0; i < actual.RecoveredFrames.Count; i++)
        {
            TornWalFrame exp = expected[i];
            TornWalFrame got = actual.RecoveredFrames[i];
            if (exp.Lsn != got.Lsn || exp.TxId != got.TxId || exp.FrameType != got.FrameType)
            {
                return false;
            }

            if (!exp.Payload.Span.SequenceEqual(got.Payload.Span))
            {
                return false;
            }
        }

        return true;
    }

    public static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data)
        {
            uint index = (crc ^ b) & 0xFFu;
            crc = (crc >> 8) ^ s_crcTable[index];
        }

        return crc ^ 0xFFFFFFFFu;
    }

    private static int LocateFrameOffset(byte[] logBytes, int targetIndex)
    {
        if (targetIndex < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(targetIndex), "Frame index must be non-negative.");
        }

        int offset = 0;
        int currentIndex = 0;
        while (offset + HeaderSize + FooterSize <= logBytes.Length)
        {
            if (currentIndex == targetIndex)
            {
                return offset;
            }

            int payloadLen = BinaryPrimitives.ReadInt32LittleEndian(logBytes.AsSpan(offset + 24, 4));
            if (payloadLen < 0 || payloadLen > MaxPayloadSize)
            {
                throw new InvalidOperationException($"Encountered corrupt length while locating frame {targetIndex}.");
            }

            offset += HeaderSize + payloadLen + FooterSize;
            currentIndex++;
        }

        throw new ArgumentOutOfRangeException(nameof(targetIndex), $"Frame index {targetIndex} not found in log.");
    }

    private static uint[] BuildCrc32Table()
    {
        uint[] table = new uint[256];
        const uint poly = 0xEDB88320u;
        for (uint i = 0; i < 256; i++)
        {
            uint value = i;
            for (int bit = 0; bit < 8; bit++)
            {
                value = (value & 1u) != 0 ? (value >> 1) ^ poly : value >> 1;
            }

            table[i] = value;
        }

        return table;
    }
}
