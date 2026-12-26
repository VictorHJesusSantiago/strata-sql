using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;
using Strata.Core.Storage;
using Strata.Core.Storage.Checksums;

namespace Strata.Core.Wal.Replication;

public enum WalFrameKind : byte
{
    DataBatch = 1,
    Keepalive = 2,
    TimelineSwitch = 3,
    CheckpointMarker = 4,
    EndOfStream = 5
}

public enum WalFrameReadStatus : byte
{
    Ok = 0,
    NeedMoreData = 1,
    InvalidMagic = 2,
    UnsupportedVersion = 3,
    InvalidHeaderChecksum = 4,
    PayloadTooLarge = 5,
    InvalidPayloadChecksum = 6,
    InvalidFrameMetadata = 7
}

public sealed record WalFrameHeader(
    ushort Version,
    WalFrameKind Kind,
    byte Flags,
    int TimelineId,
    long SequenceNumber,
    long StartLsn,
    long EndLsn,
    int PayloadLength,
    uint HeaderChecksum,
    uint PayloadChecksum);

public sealed record DecodedWalFrame(
    WalFrameHeader Header,
    byte[] Payload,
    IReadOnlyList<WalRecord> Records);

/// <summary>
/// Frames WAL replication batches, keepalives, and timeline-switch markers into
/// length-prefixed binary packets protected by independent header and payload CRC-32C checksums,
/// with incremental stream reassembly for fragmented network reads.
/// </summary>
public sealed class WalStreamChecksumFraming
{
    public const uint FrameMagic = 0x4C575453u;
    public const ushort FormatVersion = 1;
    public const int HeaderSizeBytes = 44;
    public const int TrailerSizeBytes = 4;
    public const int DefaultMaxPayloadBytes = 16 * 1024 * 1024;
    public const int MaxRecordsPerFrame = 65_536;
    public const byte FlagRequiresAck = 0x01;
    public const byte FlagEndOfBatch = 0x02;
    public const byte FlagTimelineBoundary = 0x04;

    private readonly int _maxPayloadBytes;
    private byte[] _rxBuffer;
    private int _rxReadOffset;
    private int _rxWriteOffset;
    private long _framesEncoded;
    private long _framesDecoded;
    private long _bytesFramed;
    private long _checksumFailures;

    public WalStreamChecksumFraming(int maxPayloadBytes = DefaultMaxPayloadBytes)
    {
        if (maxPayloadBytes < 256 || maxPayloadBytes > 64 * 1024 * 1024)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxPayloadBytes),
                "Max payload bytes must be between 256 bytes and 64 MiB.");
        }

        _maxPayloadBytes = maxPayloadBytes;
        _rxBuffer = new byte[4096];
        _rxReadOffset = 0;
        _rxWriteOffset = 0;
    }

    public int MaxPayloadBytes => _maxPayloadBytes;
    public long FramesEncoded => _framesEncoded;
    public long FramesDecoded => _framesDecoded;
    public long BytesFramed => _bytesFramed;
    public long ChecksumFailures => _checksumFailures;
    public int PendingBufferedBytes => _rxWriteOffset - _rxReadOffset;

    public byte[] EncodeRecordsFrame(
        int timelineId,
        long sequenceNumber,
        IReadOnlyList<WalRecord> records,
        byte flags = FlagEndOfBatch)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (records.Count == 0)
        {
            throw new ArgumentException("At least one WAL record is required for a data batch frame.", nameof(records));
        }

        byte[] payload = EncodeRecordsPayload(records);
        long startLsn = records[0].Lsn;
        long endLsn = records[records.Count - 1].Lsn;
        return EncodeRawFrame(
            WalFrameKind.DataBatch,
            timelineId,
            sequenceNumber,
            startLsn,
            endLsn,
            payload,
            flags);
    }

    public byte[] EncodeKeepaliveFrame(
        int timelineId,
        long sequenceNumber,
        long primaryHeadLsn,
        bool requestAck = true)
    {
        if (primaryHeadLsn < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(primaryHeadLsn), "Primary head LSN cannot be negative.");
        }

        Span<byte> payload = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(payload, primaryHeadLsn);
        byte flags = requestAck ? FlagRequiresAck : (byte)0;
        return EncodeRawFrame(
            WalFrameKind.Keepalive,
            timelineId,
            sequenceNumber,
            primaryHeadLsn,
            primaryHeadLsn,
            payload,
            flags);
    }

    public byte[] EncodeTimelineSwitchFrame(
        int newTimelineId,
        long sequenceNumber,
        int previousTimelineId,
        long switchLsn)
    {
        if (previousTimelineId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(previousTimelineId), "Previous timeline ID must be positive.");
        }
        if (newTimelineId <= previousTimelineId)
        {
            throw new ArgumentOutOfRangeException(
                nameof(newTimelineId),
                "New timeline ID must exceed previous timeline ID.");
        }
        if (switchLsn < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(switchLsn), "Switch LSN cannot be negative.");
        }

        Span<byte> payload = stackalloc byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(payload.Slice(0, 4), previousTimelineId);
        BinaryPrimitives.WriteInt64LittleEndian(payload.Slice(4, 8), switchLsn);
        return EncodeRawFrame(
            WalFrameKind.TimelineSwitch,
            newTimelineId,
            sequenceNumber,
            switchLsn,
            switchLsn,
            payload,
            FlagTimelineBoundary | FlagRequiresAck);
    }

    public byte[] EncodeEndOfStreamFrame(int timelineId, long sequenceNumber, long finalLsn)
    {
        if (finalLsn < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(finalLsn), "Final LSN cannot be negative.");
        }

        Span<byte> payload = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(payload, finalLsn);
        return EncodeRawFrame(
            WalFrameKind.EndOfStream,
            timelineId,
            sequenceNumber,
            finalLsn,
            finalLsn,
            payload,
            FlagEndOfBatch | FlagRequiresAck);
    }

    public byte[] EncodeRawFrame(
        WalFrameKind kind,
        int timelineId,
        long sequenceNumber,
        long startLsn,
        long endLsn,
        ReadOnlySpan<byte> payload,
        byte flags = 0)
    {
        if (!Enum.IsDefined<WalFrameKind>(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), $"Unsupported WAL frame kind: {kind}.");
        }
        if (timelineId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(timelineId), "Timeline ID must be positive.");
        }
        if (sequenceNumber < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sequenceNumber), "Sequence number cannot be negative.");
        }
        if (startLsn < 0 || endLsn < startLsn)
        {
            throw new ArgumentOutOfRangeException(nameof(endLsn), "Frame LSN range is invalid.");
        }
        if (payload.Length > _maxPayloadBytes)
        {
            throw new StrataStorageException(
                "ST7401",
                $"WAL frame payload ({payload.Length} bytes) exceeds limit of {_maxPayloadBytes} bytes.");
        }

        int totalLength = HeaderSizeBytes + payload.Length + TrailerSizeBytes;
        byte[] frame = new byte[totalLength];
        Span<byte> span = frame.AsSpan();

        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(0, 4), FrameMagic);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(4, 2), FormatVersion);
        span[6] = (byte)kind;
        span[7] = flags;
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(8, 4), timelineId);
        BinaryPrimitives.WriteInt64LittleEndian(span.Slice(12, 8), sequenceNumber);
        BinaryPrimitives.WriteInt64LittleEndian(span.Slice(20, 8), startLsn);
        BinaryPrimitives.WriteInt64LittleEndian(span.Slice(28, 8), endLsn);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(36, 4), payload.Length);

        uint headerCrc = Crc32CastagnoliChecksum.Compute(span.Slice(0, 40));
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(40, 4), headerCrc);

        if (!payload.IsEmpty)
        {
            payload.CopyTo(span.Slice(HeaderSizeBytes, payload.Length));
        }

        uint payloadSeed = DerivePayloadSeed(timelineId, sequenceNumber);
        uint payloadCrc = Crc32CastagnoliChecksum.Compute(payload, payloadSeed);
        BinaryPrimitives.WriteUInt32LittleEndian(
            span.Slice(HeaderSizeBytes + payload.Length, TrailerSizeBytes),
            payloadCrc);

        _framesEncoded++;
        _bytesFramed += totalLength;
        return frame;
    }

    public void AppendIncomingChunk(ReadOnlySpan<byte> chunk)
    {
        if (chunk.IsEmpty)
        {
            return;
        }

        EnsureCapacity(chunk.Length);
        chunk.CopyTo(_rxBuffer.AsSpan(_rxWriteOffset, chunk.Length));
        _rxWriteOffset += chunk.Length;
    }

    public void ResetReceiveBuffer()
    {
        _rxReadOffset = 0;
        _rxWriteOffset = 0;
    }

    public WalFrameReadStatus TryReadNextFrame(
        out DecodedWalFrame? frame,
        out string? errorMessage)
    {
        frame = null;
        errorMessage = null;

        int available = _rxWriteOffset - _rxReadOffset;
        if (available < HeaderSizeBytes)
        {
            return WalFrameReadStatus.NeedMoreData;
        }

        ReadOnlySpan<byte> window = _rxBuffer.AsSpan(_rxReadOffset, available);
        WalFrameReadStatus status = TryParseFrameFromSpan(
            window,
            out DecodedWalFrame? parsed,
            out int consumedBytes,
            out string? parseError);

        if (status == WalFrameReadStatus.NeedMoreData)
        {
            return WalFrameReadStatus.NeedMoreData;
        }

        if (status != WalFrameReadStatus.Ok)
        {
            if (status == WalFrameReadStatus.InvalidHeaderChecksum || status == WalFrameReadStatus.InvalidPayloadChecksum)
            {
                _checksumFailures++;
            }
            if (consumedBytes > 0 && consumedBytes <= available)
            {
                ConsumeBytes(consumedBytes);
            }
            errorMessage = parseError;
            return status;
        }

        ConsumeBytes(consumedBytes);
        _framesDecoded++;
        frame = parsed!;
        return WalFrameReadStatus.Ok;
    }

    public IReadOnlyList<DecodedWalFrame> DrainAllFramesOrThrow(bool requireEmptyRemainder = false)
    {
        List<DecodedWalFrame> frames = new();
        while (true)
        {
            WalFrameReadStatus status = TryReadNextFrame(out DecodedWalFrame? frame, out string? errorMessage);
            if (status == WalFrameReadStatus.Ok)
            {
                frames.Add(frame!);
                continue;
            }
            if (status == WalFrameReadStatus.NeedMoreData)
            {
                break;
            }

            throw new StrataStorageException(
                MapStatusToErrorCode(status),
                errorMessage ?? $"Failed to decode WAL stream frame ({status}).");
        }

        if (requireEmptyRemainder && PendingBufferedBytes > 0)
        {
            throw new StrataStorageException(
                "ST7406",
                $"Incomplete trailing WAL stream fragment ({PendingBufferedBytes} bytes remaining).");
        }

        return frames;
    }

    public DecodedWalFrame DecodeSingleFrameOrThrow(ReadOnlySpan<byte> frameBytes)
    {
        WalFrameReadStatus status = TryParseFrameFromSpan(
            frameBytes,
            out DecodedWalFrame? parsed,
            out int consumedBytes,
            out string? parseError);

        if (status == WalFrameReadStatus.NeedMoreData)
        {
            throw new StrataStorageException(
                "ST7406",
                $"WAL frame is truncated (received {frameBytes.Length} bytes).");
        }
        if (status != WalFrameReadStatus.Ok)
        {
            if (status == WalFrameReadStatus.InvalidHeaderChecksum || status == WalFrameReadStatus.InvalidPayloadChecksum)
            {
                _checksumFailures++;
            }
            throw new StrataStorageException(
                MapStatusToErrorCode(status),
                parseError ?? $"Corrupted WAL frame ({status}).");
        }
        if (consumedBytes != frameBytes.Length)
        {
            throw new StrataStorageException(
                "ST7406",
                $"Unexpected trailing bytes after single WAL frame: expected {consumedBytes}, got {frameBytes.Length}.");
        }

        _framesDecoded++;
        return parsed!;
    }

    public static byte[] EncodeRecordsPayload(IReadOnlyList<WalRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (records.Count == 0 || records.Count > MaxRecordsPerFrame)
        {
            throw new ArgumentOutOfRangeException(
                nameof(records),
                $"Record count must be between 1 and {MaxRecordsPerFrame}.");
        }

        int totalSize = 4;
        long prevLsn = 0;
        byte[][] encodedNames = new byte[records.Count][];
        for (int i = 0; i < records.Count; i++)
        {
            WalRecord rec = records[i] ?? throw new ArgumentException($"Record at index {i} cannot be null.", nameof(records));
            if (rec.Lsn <= 0 || rec.Lsn <= prevLsn)
            {
                throw new StrataStorageException(
                    "ST7405",
                    $"WAL batch records must have strictly increasing positive LSNs (got {rec.Lsn} after {prevLsn}).");
            }
            if (!Enum.IsDefined<WalRecordType>(rec.Type))
            {
                throw new StrataStorageException("ST7405", $"Unknown WAL record type '{rec.Type}'.");
            }
            prevLsn = rec.Lsn;

            byte[] nameBytes = Encoding.UTF8.GetBytes(rec.TableName ?? string.Empty);
            encodedNames[i] = nameBytes;
            int payloadLen = rec.Payload?.Length ?? 0;
            totalSize += 8 + 8 + 1 + 4 + nameBytes.Length + 8 + 4 + payloadLen;
        }

        byte[] buffer = new byte[totalSize];
        Span<byte> span = buffer.AsSpan();
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(0, 4), records.Count);
        int pos = 4;

        for (int i = 0; i < records.Count; i++)
        {
            WalRecord rec = records[i];
            byte[] nameBytes = encodedNames[i];
            byte[] recPayload = rec.Payload ?? Array.Empty<byte>();

            BinaryPrimitives.WriteInt64LittleEndian(span.Slice(pos, 8), rec.Lsn);
            pos += 8;
            BinaryPrimitives.WriteInt64LittleEndian(span.Slice(pos, 8), rec.TransactionId);
            pos += 8;
            span[pos++] = (byte)rec.Type;
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(pos, 4), nameBytes.Length);
            pos += 4;
            if (nameBytes.Length > 0)
            {
                nameBytes.CopyTo(span.Slice(pos, nameBytes.Length));
                pos += nameBytes.Length;
            }
            BinaryPrimitives.WriteInt64LittleEndian(span.Slice(pos, 8), rec.Key);
            pos += 8;
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(pos, 4), recPayload.Length);
            pos += 4;
            if (recPayload.Length > 0)
            {
                recPayload.CopyTo(span.Slice(pos, recPayload.Length));
                pos += recPayload.Length;
            }
        }

        return buffer;
    }

    public static IReadOnlyList<WalRecord> DecodeRecordsPayload(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 4)
        {
            throw new StrataStorageException("ST7405", "WAL batch payload is truncated before record count.");
        }

        int recordCount = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(0, 4));
        if (recordCount <= 0 || recordCount > MaxRecordsPerFrame)
        {
            throw new StrataStorageException("ST7405", $"Invalid WAL batch record count: {recordCount}.");
        }

        List<WalRecord> records = new(recordCount);
        int pos = 4;
        long prevLsn = 0;

        for (int i = 0; i < recordCount; i++)
        {
            if (pos + 21 > payload.Length)
            {
                throw new StrataStorageException("ST7405", $"WAL batch record {i} header is truncated.");
            }

            long lsn = BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(pos, 8));
            pos += 8;
            long txId = BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(pos, 8));
            pos += 8;
            WalRecordType type = (WalRecordType)payload[pos++];
            if (!Enum.IsDefined<WalRecordType>(type))
            {
                throw new StrataStorageException("ST7405", $"Corrupted WAL record type {(byte)type} at index {i}.");
            }

            int tableLen = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(pos, 4));
            pos += 4;
            if (tableLen < 0 || pos + tableLen + 12 > payload.Length)
            {
                throw new StrataStorageException("ST7405", $"Invalid WAL table name length ({tableLen}) at index {i}.");
            }

            string tableName = Encoding.UTF8.GetString(payload.Slice(pos, tableLen));
            pos += tableLen;
            long key = BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(pos, 8));
            pos += 8;
            int dataLen = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(pos, 4));
            pos += 4;
            if (dataLen < 0 || pos + dataLen > payload.Length)
            {
                throw new StrataStorageException("ST7405", $"Invalid WAL record payload length ({dataLen}) at index {i}.");
            }

            byte[] recPayload = dataLen == 0 ? Array.Empty<byte>() : payload.Slice(pos, dataLen).ToArray();
            pos += dataLen;

            if (lsn <= 0 || lsn <= prevLsn)
            {
                throw new StrataStorageException(
                    "ST7405",
                    $"Non-monotonic WAL record LSN {lsn} following {prevLsn} inside frame.");
            }
            prevLsn = lsn;
            records.Add(new WalRecord(lsn, txId, type, tableName, key, recPayload));
        }

        if (pos != payload.Length)
        {
            throw new StrataStorageException(
                "ST7405",
                $"WAL batch payload has {payload.Length - pos} unexpected trailing bytes.");
        }

        return records;
    }

    public static uint DerivePayloadSeed(int timelineId, long sequenceNumber)
    {
        uint low = unchecked((uint)sequenceNumber);
        uint high = unchecked((uint)(sequenceNumber >> 32));
        return unchecked(((uint)timelineId * 0x9E3779B1u) ^ low ^ (high * 0x85EBCA6Bu));
    }

    private WalFrameReadStatus TryParseFrameFromSpan(
        ReadOnlySpan<byte> buffer,
        out DecodedWalFrame? frame,
        out int consumedBytes,
        out string? errorMessage)
    {
        frame = null;
        consumedBytes = 0;
        errorMessage = null;

        if (buffer.Length < HeaderSizeBytes)
        {
            return WalFrameReadStatus.NeedMoreData;
        }

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(0, 4));
        if (magic != FrameMagic)
        {
            errorMessage = $"Invalid WAL frame magic 0x{magic:X8} (expected 0x{FrameMagic:X8}).";
            return WalFrameReadStatus.InvalidMagic;
        }

        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(4, 2));
        if (version != FormatVersion)
        {
            errorMessage = $"Unsupported WAL frame version {version}.";
            return WalFrameReadStatus.UnsupportedVersion;
        }

        uint expectedHeaderCrc = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(40, 4));
        uint actualHeaderCrc = Crc32CastagnoliChecksum.Compute(buffer.Slice(0, 40));
        if (expectedHeaderCrc != actualHeaderCrc)
        {
            errorMessage = $"WAL frame header CRC-32C mismatch: expected 0x{expectedHeaderCrc:X8}, computed 0x{actualHeaderCrc:X8}.";
            return WalFrameReadStatus.InvalidHeaderChecksum;
        }

        WalFrameKind kind = (WalFrameKind)buffer[6];
        byte flags = buffer[7];
        int timelineId = BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(8, 4));
        long sequenceNumber = BinaryPrimitives.ReadInt64LittleEndian(buffer.Slice(12, 8));
        long startLsn = BinaryPrimitives.ReadInt64LittleEndian(buffer.Slice(20, 8));
        long endLsn = BinaryPrimitives.ReadInt64LittleEndian(buffer.Slice(28, 8));
        int payloadLength = BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(36, 4));

        if (!Enum.IsDefined<WalFrameKind>(kind) || timelineId <= 0 || sequenceNumber < 0 || startLsn < 0 || endLsn < startLsn)
        {
            errorMessage = "WAL frame header metadata failed structural validation.";
            return WalFrameReadStatus.InvalidFrameMetadata;
        }
        if (payloadLength < 0 || payloadLength > _maxPayloadBytes)
        {
            errorMessage = $"WAL frame payload length {payloadLength} exceeds max allowed {_maxPayloadBytes}.";
            return WalFrameReadStatus.PayloadTooLarge;
        }

        int totalBytes = HeaderSizeBytes + payloadLength + TrailerSizeBytes;
        if (buffer.Length < totalBytes)
        {
            return WalFrameReadStatus.NeedMoreData;
        }

        ReadOnlySpan<byte> payloadSpan = buffer.Slice(HeaderSizeBytes, payloadLength);
        uint expectedPayloadCrc = BinaryPrimitives.ReadUInt32LittleEndian(
            buffer.Slice(HeaderSizeBytes + payloadLength, TrailerSizeBytes));
        uint payloadSeed = DerivePayloadSeed(timelineId, sequenceNumber);
        uint actualPayloadCrc = Crc32CastagnoliChecksum.Compute(payloadSpan, payloadSeed);

        if (expectedPayloadCrc != actualPayloadCrc)
        {
            consumedBytes = totalBytes;
            errorMessage = $"WAL frame payload CRC-32C mismatch at seq {sequenceNumber}: expected 0x{expectedPayloadCrc:X8}, computed 0x{actualPayloadCrc:X8}.";
            return WalFrameReadStatus.InvalidPayloadChecksum;
        }

        IReadOnlyList<WalRecord> records = Array.Empty<WalRecord>();
        if (kind == WalFrameKind.DataBatch)
        {
            try
            {
                records = DecodeRecordsPayload(payloadSpan);
            }
            catch (StrataStorageException ex)
            {
                consumedBytes = totalBytes;
                errorMessage = ex.Message;
                return WalFrameReadStatus.InvalidFrameMetadata;
            }

            if (records[0].Lsn != startLsn || records[records.Count - 1].Lsn != endLsn)
            {
                consumedBytes = totalBytes;
                errorMessage = $"WAL frame LSN header [{startLsn}..{endLsn}] mismatches decoded records [{records[0].Lsn}..{records[records.Count - 1].Lsn}].";
                return WalFrameReadStatus.InvalidFrameMetadata;
            }
        }

        WalFrameHeader header = new(
            version,
            kind,
            flags,
            timelineId,
            sequenceNumber,
            startLsn,
            endLsn,
            payloadLength,
            expectedHeaderCrc,
            expectedPayloadCrc);

        byte[] payloadCopy = payloadLength == 0 ? Array.Empty<byte>() : payloadSpan.ToArray();
        frame = new DecodedWalFrame(header, payloadCopy, records);
        consumedBytes = totalBytes;
        return WalFrameReadStatus.Ok;
    }

    private void EnsureCapacity(int incomingBytes)
    {
        int unread = _rxWriteOffset - _rxReadOffset;
        if (_rxReadOffset > 0 && (_rxBuffer.Length - _rxWriteOffset < incomingBytes))
        {
            if (unread > 0)
            {
                System.Buffer.BlockCopy(_rxBuffer, _rxReadOffset, _rxBuffer, 0, unread);
            }
            _rxReadOffset = 0;
            _rxWriteOffset = unread;
        }

        if (_rxBuffer.Length - _rxWriteOffset >= incomingBytes)
        {
            return;
        }

        int required = _rxWriteOffset + incomingBytes;
        int nextSize = _rxBuffer.Length;
        while (nextSize < required)
        {
            if (nextSize >= int.MaxValue / 2)
            {
                nextSize = required;
                break;
            }
            nextSize *= 2;
        }

        byte[] grown = new byte[nextSize];
        if (unread > 0)
        {
            System.Buffer.BlockCopy(_rxBuffer, _rxReadOffset, grown, 0, unread);
        }
        _rxBuffer = grown;
        _rxReadOffset = 0;
        _rxWriteOffset = unread;
    }

    private void ConsumeBytes(int count)
    {
        _rxReadOffset += count;
        if (_rxReadOffset == _rxWriteOffset)
        {
            _rxReadOffset = 0;
            _rxWriteOffset = 0;
        }
        else if (_rxReadOffset >= 4096 && _rxReadOffset >= _rxWriteOffset / 2)
        {
            int unread = _rxWriteOffset - _rxReadOffset;
            System.Buffer.BlockCopy(_rxBuffer, _rxReadOffset, _rxBuffer, 0, unread);
            _rxReadOffset = 0;
            _rxWriteOffset = unread;
        }
    }

    private static string MapStatusToErrorCode(WalFrameReadStatus status) => status switch
    {
        WalFrameReadStatus.InvalidMagic => "ST7402",
        WalFrameReadStatus.UnsupportedVersion => "ST7402",
        WalFrameReadStatus.InvalidHeaderChecksum => "ST7403",
        WalFrameReadStatus.InvalidPayloadChecksum => "ST7404",
        WalFrameReadStatus.PayloadTooLarge => "ST7401",
        WalFrameReadStatus.InvalidFrameMetadata => "ST7405",
        _ => "ST7406"
    };
}
