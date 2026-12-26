using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using Strata.Core.Storage;
using Strata.Core.Storage.Checksums;
using Strata.Core.Storage.Compression;
using Strata.Core.Wal;

namespace Strata.Core.Wal.GroupCommit;

public enum WalCompressionCodec : byte
{
    None = 0,
    ZeroRunRle = 1,
    Lz4Block = 2,
    AutoBest = 3
}

public enum WalCompressionOutcome : byte
{
    Compressed = 0,
    BypassedTooSmall = 1,
    BypassedRecordType = 2,
    BypassedIncompressible = 3,
    BypassedDisabled = 4
}

public sealed record WalFilteredPayload(
    WalCompressionCodec AppliedCodec,
    WalCompressionOutcome Outcome,
    int OriginalSize,
    int EncodedSize,
    byte[] EnvelopeBytes);

public sealed record WalFilteredRecordResult(
    WalRecord Record,
    WalCompressionCodec AppliedCodec,
    WalCompressionOutcome Outcome,
    int OriginalPayloadBytes,
    int ResultingPayloadBytes);

public sealed record WalCompressionStats(
    long EvaluatedCount,
    long CompressedCount,
    long BypassedTooSmallCount,
    long BypassedRecordTypeCount,
    long BypassedIncompressibleCount,
    long BypassedDisabledCount,
    long TotalInputBytes,
    long TotalOutputBytes,
    double OverallCompressionRatio);

/// <summary>
/// Selectively compresses WAL payloads and record batches using Zero-Run RLE or LZ4
/// when payloads exceed size and savings thresholds, framing output with CRC-32C.
/// </summary>
public sealed class WalCompressionFilter
{
    public const int EnvelopeHeaderSize = 14;
    public const int EnvelopeTrailerSize = 4;
    public const int EnvelopeOverheadBytes = EnvelopeHeaderSize + EnvelopeTrailerSize;
    private const byte EnvelopeVersion = 1;
    private static readonly byte[] EnvelopeMagic = [0x57, 0x43, 0x46, 0x31];

    private readonly object _sync = new();
    private readonly WalCompressionCodec _preferredCodec;
    private readonly int _minPayloadBytes;
    private readonly double _minSavingsRatio;
    private readonly int _maxPayloadBytes;
    private readonly HashSet<WalRecordType> _excludedTypes;
    private readonly Lz4LitePageCompressor _lz4;

    private long _evaluatedCount;
    private long _compressedCount;
    private long _bypassedTooSmallCount;
    private long _bypassedRecordTypeCount;
    private long _bypassedIncompressibleCount;
    private long _bypassedDisabledCount;
    private long _totalInputBytes;
    private long _totalOutputBytes;

    public WalCompressionFilter(
        WalCompressionCodec preferredCodec = WalCompressionCodec.AutoBest,
        int minPayloadBytes = 64,
        double minSavingsRatio = 0.10,
        int maxPayloadBytes = Lz4LitePageCompressor.DefaultMaxUncompressedBytes,
        IReadOnlyCollection<WalRecordType>? excludedRecordTypes = null)
    {
        if (!Enum.IsDefined(preferredCodec))
        {
            throw new ArgumentOutOfRangeException(nameof(preferredCodec), "Invalid WAL compression codec.");
        }
        if (minPayloadBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minPayloadBytes), "Min payload bytes cannot be negative.");
        }
        if (!double.IsFinite(minSavingsRatio) || minSavingsRatio < 0.0 || minSavingsRatio >= 1.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(minSavingsRatio),
                "Min savings ratio must be finite and in [0.0, 1.0).");
        }
        if (maxPayloadBytes < PageManager.PageSize || maxPayloadBytes > 64 * 1024 * 1024)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxPayloadBytes),
                "Max payload bytes must be between 4096 and 64 MiB.");
        }

        _preferredCodec = preferredCodec;
        _minPayloadBytes = minPayloadBytes;
        _minSavingsRatio = minSavingsRatio;
        _maxPayloadBytes = maxPayloadBytes;
        _lz4 = new Lz4LitePageCompressor(maxPayloadBytes);
        _excludedTypes = excludedRecordTypes is null
            ? new HashSet<WalRecordType> { WalRecordType.Begin, WalRecordType.Commit, WalRecordType.Abort }
            : new HashSet<WalRecordType>(excludedRecordTypes);
    }

    public WalCompressionCodec PreferredCodec => _preferredCodec;
    public int MinPayloadBytes => _minPayloadBytes;
    public double MinSavingsRatio => _minSavingsRatio;
    public int MaxPayloadBytes => _maxPayloadBytes;

    public WalFilteredPayload CompressToEnvelope(
        ReadOnlySpan<byte> payload,
        WalRecordType recordType = WalRecordType.Insert)
    {
        if (payload.Length > _maxPayloadBytes)
        {
            throw new StrataStorageException(
                "ST7201",
                $"WAL payload length ({payload.Length} bytes) exceeds max ({_maxPayloadBytes} bytes).");
        }

        if (!TrySelectCompression(
                payload,
                recordType,
                out WalCompressionCodec chosenCodec,
                out WalCompressionOutcome outcome,
                out byte[] encodedBody))
        {
            byte[] rawEnvelope = BuildEnvelope(WalCompressionCodec.None, payload.Length, payload);
            RecordTelemetry(outcome, payload.Length, rawEnvelope.Length);
            return new WalFilteredPayload(
                WalCompressionCodec.None,
                outcome,
                payload.Length,
                rawEnvelope.Length,
                rawEnvelope);
        }

        byte[] compressedEnvelope = BuildEnvelope(chosenCodec, payload.Length, encodedBody);
        RecordTelemetry(WalCompressionOutcome.Compressed, payload.Length, compressedEnvelope.Length);
        return new WalFilteredPayload(
            chosenCodec,
            WalCompressionOutcome.Compressed,
            payload.Length,
            compressedEnvelope.Length,
            compressedEnvelope);
    }

    public byte[] DecompressEnvelope(ReadOnlySpan<byte> envelopeBytes)
    {
        if (envelopeBytes.Length < EnvelopeOverheadBytes)
        {
            throw new StrataStorageException(
                "ST7202",
                $"WAL compression envelope length ({envelopeBytes.Length}) is too short.");
        }
        if (!envelopeBytes.Slice(0, 4).SequenceEqual(EnvelopeMagic))
        {
            throw new StrataStorageException("ST7202", "Invalid WAL compression envelope magic bytes.");
        }
        if (envelopeBytes[4] != EnvelopeVersion)
        {
            throw new StrataStorageException(
                "ST7202",
                $"Unsupported WAL compression envelope version {envelopeBytes[4]}.");
        }

        int crcOffset = envelopeBytes.Length - EnvelopeTrailerSize;
        uint storedCrc = BinaryPrimitives.ReadUInt32LittleEndian(envelopeBytes.Slice(crcOffset, EnvelopeTrailerSize));
        uint actualCrc = Crc32CastagnoliChecksum.Compute(envelopeBytes.Slice(0, crcOffset));
        if (storedCrc != actualCrc)
        {
            throw new StrataStorageException(
                "ST7203",
                $"WAL compression envelope CRC-32C mismatch (expected 0x{storedCrc:X8}, actual 0x{actualCrc:X8}).");
        }

        WalCompressionCodec codec = (WalCompressionCodec)envelopeBytes[5];
        int originalLength = BinaryPrimitives.ReadInt32LittleEndian(envelopeBytes.Slice(6, 4));
        int bodyLength = BinaryPrimitives.ReadInt32LittleEndian(envelopeBytes.Slice(10, 4));

        if (originalLength < 0 || originalLength > _maxPayloadBytes)
        {
            throw new StrataStorageException("ST7202", $"Invalid uncompressed payload length: {originalLength}.");
        }
        if (bodyLength < 0 || EnvelopeHeaderSize + bodyLength != crcOffset)
        {
            throw new StrataStorageException("ST7202", $"Corrupt WAL compression body length: {bodyLength}.");
        }

        ReadOnlySpan<byte> body = envelopeBytes.Slice(EnvelopeHeaderSize, bodyLength);
        return codec switch
        {
            WalCompressionCodec.None => DecodeRawBody(body, originalLength),
            WalCompressionCodec.ZeroRunRle => DecodeZeroRunRle(body, originalLength),
            WalCompressionCodec.Lz4Block => _lz4.DecompressBlock(body, originalLength),
            _ => throw new StrataStorageException("ST7202", $"Invalid stored compression codec {(byte)codec}.")
        };
    }

    public WalFilteredRecordResult FilterRecord(WalRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        ReadOnlySpan<byte> rawPayload = record.Payload ?? Array.Empty<byte>();
        if (rawPayload.Length > _maxPayloadBytes)
        {
            throw new StrataStorageException(
                "ST7201",
                $"WAL payload length ({rawPayload.Length} bytes) exceeds max ({_maxPayloadBytes} bytes).");
        }

        if (!TrySelectCompression(
                rawPayload,
                record.Type,
                out WalCompressionCodec chosenCodec,
                out WalCompressionOutcome outcome,
                out byte[] encodedBody))
        {
            byte[] copiedRaw = rawPayload.ToArray();
            RecordTelemetry(outcome, rawPayload.Length, copiedRaw.Length);
            WalRecord untouched = record with { Payload = copiedRaw };
            return new WalFilteredRecordResult(
                untouched,
                WalCompressionCodec.None,
                outcome,
                rawPayload.Length,
                copiedRaw.Length);
        }

        byte[] envelope = BuildEnvelope(chosenCodec, rawPayload.Length, encodedBody);
        RecordTelemetry(WalCompressionOutcome.Compressed, rawPayload.Length, envelope.Length);
        WalRecord compressed = record with { Payload = envelope };
        return new WalFilteredRecordResult(
            compressed,
            chosenCodec,
            WalCompressionOutcome.Compressed,
            rawPayload.Length,
            envelope.Length);
    }

    public WalRecord RestoreRecord(WalRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        byte[] payload = record.Payload ?? Array.Empty<byte>();
        if (HasEnvelopeMagic(payload))
        {
            byte[] restored = DecompressEnvelope(payload);
            return record with { Payload = restored };
        }

        return record with { Payload = payload.AsSpan().ToArray() };
    }

    public IReadOnlyList<WalFilteredRecordResult> FilterBatch(IEnumerable<WalRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        List<WalFilteredRecordResult> results = new();
        foreach (WalRecord record in records)
        {
            results.Add(FilterRecord(record));
        }
        return results;
    }

    public IReadOnlyList<WalRecord> RestoreBatch(IEnumerable<WalRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        List<WalRecord> results = new();
        foreach (WalRecord record in records)
        {
            results.Add(RestoreRecord(record));
        }
        return results;
    }

    public static bool HasEnvelopeMagic(ReadOnlySpan<byte> data)
    {
        return data.Length >= EnvelopeMagic.Length && data.Slice(0, 4).SequenceEqual(EnvelopeMagic);
    }

    public static byte[] EncodeZeroRunRle(ReadOnlySpan<byte> input)
    {
        if (input.IsEmpty)
        {
            return Array.Empty<byte>();
        }

        List<byte> output = new(Math.Max(16, input.Length / 2));
        int pos = 0;
        while (pos < input.Length)
        {
            if (input[pos] == 0)
            {
                int zeroRun = 1;
                while (pos + zeroRun < input.Length && input[pos + zeroRun] == 0 && zeroRun < 128)
                {
                    zeroRun += 1;
                }

                output.Add((byte)(zeroRun - 1));
                pos += zeroRun;
                continue;
            }

            int litStart = pos;
            int litCount = 0;
            while (pos < input.Length && litCount < 128)
            {
                if (input[pos] == 0)
                {
                    int consecutiveZeroes = 1;
                    while (pos + consecutiveZeroes < input.Length
                           && input[pos + consecutiveZeroes] == 0
                           && consecutiveZeroes < 3)
                    {
                        consecutiveZeroes += 1;
                    }
                    if (consecutiveZeroes >= 3 || litCount == 0)
                    {
                        break;
                    }
                }
                pos += 1;
                litCount += 1;
            }

            output.Add((byte)(0x80 | (litCount - 1)));
            for (int i = 0; i < litCount; i++)
            {
                output.Add(input[litStart + i]);
            }
        }

        return output.ToArray();
    }

    public static byte[] DecodeZeroRunRle(ReadOnlySpan<byte> encoded, int expectedLength)
    {
        if (expectedLength < 0)
        {
            throw new StrataStorageException("ST7202", $"Invalid expected RLE length: {expectedLength}.");
        }
        if (expectedLength == 0)
        {
            if (!encoded.IsEmpty)
            {
                throw new StrataStorageException("ST7202", "Expected empty RLE payload for zero target length.");
            }
            return Array.Empty<byte>();
        }

        byte[] output = new byte[expectedLength];
        int inPos = 0;
        int outPos = 0;

        while (inPos < encoded.Length)
        {
            byte token = encoded[inPos++];
            int runLength = (token & 0x7F) + 1;
            if ((token & 0x80) == 0)
            {
                if (outPos + runLength > expectedLength)
                {
                    throw new StrataStorageException("ST7202", "RLE zero-run overflows target buffer.");
                }
                outPos += runLength;
            }
            else
            {
                if (inPos + runLength > encoded.Length || outPos + runLength > expectedLength)
                {
                    throw new StrataStorageException("ST7202", "RLE literal run truncated or overflows target buffer.");
                }
                encoded.Slice(inPos, runLength).CopyTo(output.AsSpan(outPos, runLength));
                inPos += runLength;
                outPos += runLength;
            }
        }

        if (outPos != expectedLength)
        {
            throw new StrataStorageException(
                "ST7202",
                $"RLE decoded byte count ({outPos}) does not match expected length ({expectedLength}).");
        }

        return output;
    }

    public WalCompressionStats GetStats()
    {
        lock (_sync)
        {
            double ratio = _totalOutputBytes == 0
                ? (_totalInputBytes == 0 ? 1.0 : 0.0)
                : (double)_totalInputBytes / _totalOutputBytes;

            return new WalCompressionStats(
                _evaluatedCount,
                _compressedCount,
                _bypassedTooSmallCount,
                _bypassedRecordTypeCount,
                _bypassedIncompressibleCount,
                _bypassedDisabledCount,
                _totalInputBytes,
                _totalOutputBytes,
                ratio);
        }
    }

    public void ResetStats()
    {
        lock (_sync)
        {
            _evaluatedCount = 0;
            _compressedCount = 0;
            _bypassedTooSmallCount = 0;
            _bypassedRecordTypeCount = 0;
            _bypassedIncompressibleCount = 0;
            _bypassedDisabledCount = 0;
            _totalInputBytes = 0;
            _totalOutputBytes = 0;
        }
    }

    private bool TrySelectCompression(
        ReadOnlySpan<byte> payload,
        WalRecordType recordType,
        out WalCompressionCodec chosenCodec,
        out WalCompressionOutcome outcome,
        out byte[] encodedBody)
    {
        chosenCodec = WalCompressionCodec.None;
        encodedBody = Array.Empty<byte>();

        if (_preferredCodec == WalCompressionCodec.None)
        {
            outcome = WalCompressionOutcome.BypassedDisabled;
            return false;
        }
        if (_excludedTypes.Contains(recordType))
        {
            outcome = WalCompressionOutcome.BypassedRecordType;
            return false;
        }
        if (payload.Length < _minPayloadBytes || payload.Length == 0)
        {
            outcome = WalCompressionOutcome.BypassedTooSmall;
            return false;
        }

        byte[]? candidateBody = null;
        WalCompressionCodec candidateCodec = WalCompressionCodec.None;

        if (_preferredCodec == WalCompressionCodec.ZeroRunRle || _preferredCodec == WalCompressionCodec.AutoBest)
        {
            byte[] rle = EncodeZeroRunRle(payload);
            candidateBody = rle;
            candidateCodec = WalCompressionCodec.ZeroRunRle;
        }

        if (_preferredCodec == WalCompressionCodec.Lz4Block || _preferredCodec == WalCompressionCodec.AutoBest)
        {
            byte[] lz4 = _lz4.CompressBlock(payload);
            if (candidateBody is null || lz4.Length < candidateBody.Length)
            {
                candidateBody = lz4;
                candidateCodec = WalCompressionCodec.Lz4Block;
            }
        }

        if (candidateBody is null)
        {
            outcome = WalCompressionOutcome.BypassedIncompressible;
            return false;
        }

        int totalEnvelopeSize = EnvelopeOverheadBytes + candidateBody.Length;
        double maxAllowedSize = payload.Length * (1.0 - _minSavingsRatio);
        if (totalEnvelopeSize >= payload.Length || totalEnvelopeSize > maxAllowedSize)
        {
            outcome = WalCompressionOutcome.BypassedIncompressible;
            return false;
        }

        chosenCodec = candidateCodec;
        encodedBody = candidateBody;
        outcome = WalCompressionOutcome.Compressed;
        return true;
    }

    private static byte[] DecodeRawBody(ReadOnlySpan<byte> body, int originalLength)
    {
        if (body.Length != originalLength)
        {
            throw new StrataStorageException(
                "ST7202",
                $"Raw WAL envelope body length ({body.Length}) mismatches header length ({originalLength}).");
        }
        return body.ToArray();
    }

    private static byte[] BuildEnvelope(WalCompressionCodec codec, int originalLength, ReadOnlySpan<byte> body)
    {
        byte[] buffer = new byte[EnvelopeHeaderSize + body.Length + EnvelopeTrailerSize];
        EnvelopeMagic.CopyTo(buffer.AsSpan(0, 4));
        buffer[4] = EnvelopeVersion;
        buffer[5] = (byte)codec;
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(6, 4), originalLength);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(10, 4), body.Length);
        body.CopyTo(buffer.AsSpan(EnvelopeHeaderSize, body.Length));

        int crcOffset = EnvelopeHeaderSize + body.Length;
        uint crc = Crc32CastagnoliChecksum.Compute(buffer.AsSpan(0, crcOffset));
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(crcOffset, EnvelopeTrailerSize), crc);
        return buffer;
    }

    private void RecordTelemetry(WalCompressionOutcome outcome, int inputBytes, int outputBytes)
    {
        lock (_sync)
        {
            _evaluatedCount += 1;
            _totalInputBytes += inputBytes;
            _totalOutputBytes += outputBytes;

            switch (outcome)
            {
                case WalCompressionOutcome.Compressed:
                    _compressedCount += 1;
                    break;
                case WalCompressionOutcome.BypassedTooSmall:
                    _bypassedTooSmallCount += 1;
                    break;
                case WalCompressionOutcome.BypassedRecordType:
                    _bypassedRecordTypeCount += 1;
                    break;
                case WalCompressionOutcome.BypassedIncompressible:
                    _bypassedIncompressibleCount += 1;
                    break;
                case WalCompressionOutcome.BypassedDisabled:
                    _bypassedDisabledCount += 1;
                    break;
            }
        }
    }
}
