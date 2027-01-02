using System;
using System.Buffers.Binary;
using System.IO;

namespace Strata.Core.TimeSeries.Compression;

/// <summary>
/// Describes metadata persisted inside a fixed-size time-series chunk footer.
/// </summary>
public readonly record struct ChunkFooterMetadata(
    ushort Version,
    ushort CodecId,
    uint Flags,
    int SampleCount,
    int PayloadLength,
    long MinTimestamp,
    long MaxTimestamp,
    uint Checksum);

/// <summary>
/// Validation outcome returned when inspecting a serialized time-series chunk footer.
/// </summary>
public enum ChunkValidationStatus
{
    Valid,
    InvalidMagic,
    UnsupportedVersion,
    LengthMismatch,
    ChecksumMismatch,
    InvalidTimestampRange,
    InvalidSampleCount
}

/// <summary>
/// Appends, parses, and validates CRC32C-protected footers for compressed time-series chunks.
/// </summary>
public sealed class ChunkFooterChecksumCodec
{
    public const int FooterSize = 40;
    public const ushort CurrentVersion = 1;
    private const uint MagicValue = 0x4B435354U; // "TSCK" in little-endian
    private const int ChecksumOffset = 36;
    private const uint Crc32CPolynomial = 0x82F63B78U;

    private static readonly uint[] CrcTable = BuildCrcTable();

    /// <summary>
    /// Computes the CRC32C (Castagnoli) checksum over a single byte span.
    /// </summary>
    public static uint ComputeCrc32C(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFU;
        crc = UpdateCrc(crc, data);
        return ~crc;
    }

    /// <summary>
    /// Computes the CRC32C (Castagnoli) checksum across two contiguous logical spans.
    /// </summary>
    public static uint ComputeCrc32C(ReadOnlySpan<byte> part1, ReadOnlySpan<byte> part2)
    {
        uint crc = 0xFFFFFFFFU;
        crc = UpdateCrc(crc, part1);
        crc = UpdateCrc(crc, part2);
        return ~crc;
    }

    /// <summary>
    /// Returns a new byte array containing the payload followed by a checksummed chunk footer.
    /// </summary>
    public byte[] AppendFooter(ReadOnlySpan<byte> payload, ChunkFooterMetadata metadata)
    {
        byte[] result = new byte[payload.Length + FooterSize];
        payload.CopyTo(result);
        WriteFooter(result.AsSpan(payload.Length, FooterSize), payload, metadata);
        return result;
    }

    /// <summary>
    /// Writes a serialized footer with a freshly computed CRC32C checksum into <paramref name="destination"/>.
    /// </summary>
    public void WriteFooter(Span<byte> destination, ReadOnlySpan<byte> payload, ChunkFooterMetadata metadata)
    {
        if (destination.Length < FooterSize)
        {
            throw new ArgumentException($"Destination span must be at least {FooterSize} bytes.", nameof(destination));
        }

        if (metadata.Version != CurrentVersion)
        {
            throw new ArgumentOutOfRangeException(
                nameof(metadata),
                $"Unsupported chunk footer version {metadata.Version}; expected {CurrentVersion}.");
        }

        if (metadata.SampleCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(metadata), "SampleCount cannot be negative.");
        }

        if (metadata.SampleCount > 0 && metadata.MinTimestamp > metadata.MaxTimestamp)
        {
            throw new ArgumentException("MinTimestamp cannot exceed MaxTimestamp when SampleCount > 0.", nameof(metadata));
        }

        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(0, 4), MagicValue);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(4, 2), metadata.Version);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(6, 2), metadata.CodecId);
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(8, 4), metadata.Flags);
        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(12, 4), metadata.SampleCount);
        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(16, 4), payload.Length);
        BinaryPrimitives.WriteInt64LittleEndian(destination.Slice(20, 8), metadata.MinTimestamp);
        BinaryPrimitives.WriteInt64LittleEndian(destination.Slice(28, 8), metadata.MaxTimestamp);

        uint checksum = ComputeCrc32C(payload, destination.Slice(0, ChecksumOffset));
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(ChecksumOffset, 4), checksum);
    }

    /// <summary>
    /// Parses and validates a chunk containing a trailing footer without throwing on corruption.
    /// </summary>
    public bool TryReadFooter(
        ReadOnlySpan<byte> chunk,
        out ChunkFooterMetadata metadata,
        out ReadOnlySpan<byte> payload,
        out ChunkValidationStatus status)
    {
        metadata = default;
        payload = ReadOnlySpan<byte>.Empty;

        if (chunk.Length < FooterSize)
        {
            status = ChunkValidationStatus.LengthMismatch;
            return false;
        }

        int footerStart = chunk.Length - FooterSize;
        ReadOnlySpan<byte> footer = chunk.Slice(footerStart, FooterSize);

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(footer.Slice(0, 4));
        if (magic != MagicValue)
        {
            status = ChunkValidationStatus.InvalidMagic;
            return false;
        }

        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(footer.Slice(4, 2));
        if (version != CurrentVersion)
        {
            status = ChunkValidationStatus.UnsupportedVersion;
            return false;
        }

        ushort codecId = BinaryPrimitives.ReadUInt16LittleEndian(footer.Slice(6, 2));
        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(footer.Slice(8, 4));
        int sampleCount = BinaryPrimitives.ReadInt32LittleEndian(footer.Slice(12, 4));
        int payloadLength = BinaryPrimitives.ReadInt32LittleEndian(footer.Slice(16, 4));
        long minTimestamp = BinaryPrimitives.ReadInt64LittleEndian(footer.Slice(20, 8));
        long maxTimestamp = BinaryPrimitives.ReadInt64LittleEndian(footer.Slice(28, 8));
        uint storedChecksum = BinaryPrimitives.ReadUInt32LittleEndian(footer.Slice(ChecksumOffset, 4));

        metadata = new ChunkFooterMetadata(
            version,
            codecId,
            flags,
            sampleCount,
            payloadLength,
            minTimestamp,
            maxTimestamp,
            storedChecksum);

        if (payloadLength < 0 || payloadLength != footerStart)
        {
            status = ChunkValidationStatus.LengthMismatch;
            return false;
        }

        if (sampleCount < 0)
        {
            status = ChunkValidationStatus.InvalidSampleCount;
            return false;
        }

        if (sampleCount > 0 && minTimestamp > maxTimestamp)
        {
            status = ChunkValidationStatus.InvalidTimestampRange;
            return false;
        }

        ReadOnlySpan<byte> candidatePayload = chunk.Slice(0, payloadLength);
        uint computedChecksum = ComputeCrc32C(candidatePayload, footer.Slice(0, ChecksumOffset));
        if (computedChecksum != storedChecksum)
        {
            status = ChunkValidationStatus.ChecksumMismatch;
            return false;
        }

        payload = candidatePayload;
        status = ChunkValidationStatus.Valid;
        return true;
    }

    /// <summary>
    /// Reads and validates a chunk footer, throwing <see cref="InvalidDataException"/> on any failure.
    /// </summary>
    public ChunkFooterMetadata ReadAndVerify(ReadOnlySpan<byte> chunk, out ReadOnlySpan<byte> payload)
    {
        if (!TryReadFooter(chunk, out ChunkFooterMetadata metadata, out payload, out ChunkValidationStatus status))
        {
            throw new InvalidDataException($"Invalid time-series chunk footer: {status}.");
        }

        return metadata;
    }

    private static uint UpdateCrc(uint crc, ReadOnlySpan<byte> data)
    {
        for (int i = 0; i < data.Length; i++)
        {
            crc = CrcTable[(crc ^ data[i]) & 0xFFU] ^ (crc >> 8);
        }

        return crc;
    }

    private static uint[] BuildCrcTable()
    {
        uint[] table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            uint crc = i;
            for (int bit = 0; bit < 8; bit++)
            {
                if ((crc & 1U) != 0)
                {
                    crc = (crc >> 1) ^ Crc32CPolynomial;
                }
                else
                {
                    crc >>= 1;
                }
            }

            table[i] = crc;
        }

        return table;
    }
}
