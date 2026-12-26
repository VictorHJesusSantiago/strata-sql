using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Strata.Core.Storage;
using Strata.Core.Storage.Checksums;
using Strata.Core.Wal;

namespace Strata.Core.Wal.GroupCommit;

public enum WalCorruptionReason : byte
{
    TruncatedHeader = 1,
    InvalidLength = 2,
    TruncatedPayload = 3,
    ChecksumMismatch = 4,
    LsnRegression = 5,
    InvalidRecordType = 6,
    MalformedTableName = 7,
    MalformedFieldBounds = 8
}

public enum QuarantineSeverity : byte
{
    Warning = 1,
    Error = 2,
    Critical = 3
}

public enum QuarantineResolutionState : byte
{
    PendingReview = 0,
    Acknowledged = 1,
    Purged = 2
}

public enum StreamResyncMode : byte
{
    StopAtFirstCorruption = 0,
    ScanForwardToNextValidFrame = 1
}

public enum WalFrameChecksumKind : byte
{
    Fnv1a = 0,
    Crc32Castagnoli = 1
}

public sealed record QuarantinedWalFrame(
    long QuarantineId,
    long StreamOffset,
    int DeclaredLength,
    int CapturedByteCount,
    uint? ExpectedChecksum,
    uint? ActualChecksum,
    long? SuspectedLsn,
    long? SuspectedTxId,
    WalCorruptionReason Reason,
    QuarantineSeverity Severity,
    QuarantineResolutionState ResolutionState,
    long QuarantinedAtTicks,
    string FrameDigestHex,
    byte[] SnippetBytes,
    string Details,
    string? OperatorNote);

public sealed record StreamQuarantineScanResult(
    int ValidRecordCount,
    int QuarantinedFrameCount,
    int ResyncSkips,
    long BytesScanned,
    long LastValidLsn,
    bool StoppedOnTornTail,
    IReadOnlyList<WalRecord> ValidRecords,
    IReadOnlyList<QuarantinedWalFrame> NewlyQuarantined);

public sealed record QuarantineSummary(
    int ActiveEntryCount,
    int PendingReviewCount,
    int AcknowledgedCount,
    int PurgedCount,
    long TotalCapturedBytes,
    long TotalQuarantinedEver,
    long EvictedCount,
    IReadOnlyDictionary<WalCorruptionReason, int> CountsByReason);

/// <summary>
/// Scans WAL frame streams for corruption, LSN regressions, and torn tails,
/// isolating forensic snapshots into a bounded quarantine ledger with optional stream resync.
/// </summary>
public sealed class CorruptFrameQuarantine
{
    public const int MinRecordBodyBytes = 33;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private sealed class QuarantineEntryState
    {
        public QuarantineEntryState(
            long quarantineId,
            long streamOffset,
            int declaredLength,
            int capturedByteCount,
            uint? expectedChecksum,
            uint? actualChecksum,
            long? suspectedLsn,
            long? suspectedTxId,
            WalCorruptionReason reason,
            QuarantineSeverity severity,
            long quarantinedAtTicks,
            string frameDigestHex,
            byte[] snippetBytes,
            string details)
        {
            QuarantineId = quarantineId;
            StreamOffset = streamOffset;
            DeclaredLength = declaredLength;
            CapturedByteCount = capturedByteCount;
            ExpectedChecksum = expectedChecksum;
            ActualChecksum = actualChecksum;
            SuspectedLsn = suspectedLsn;
            SuspectedTxId = suspectedTxId;
            Reason = reason;
            Severity = severity;
            ResolutionState = QuarantineResolutionState.PendingReview;
            QuarantinedAtTicks = quarantinedAtTicks;
            FrameDigestHex = frameDigestHex;
            SnippetBytes = snippetBytes;
            Details = details;
        }

        public long QuarantineId { get; }
        public long StreamOffset { get; }
        public int DeclaredLength { get; }
        public int CapturedByteCount { get; }
        public uint? ExpectedChecksum { get; }
        public uint? ActualChecksum { get; }
        public long? SuspectedLsn { get; }
        public long? SuspectedTxId { get; }
        public WalCorruptionReason Reason { get; }
        public QuarantineSeverity Severity { get; }
        public QuarantineResolutionState ResolutionState { get; set; }
        public long QuarantinedAtTicks { get; }
        public string FrameDigestHex { get; }
        public byte[] SnippetBytes { get; }
        public string Details { get; }
        public string? OperatorNote { get; set; }

        public QuarantinedWalFrame ToSnapshot()
        {
            byte[] snippetCopy = new byte[SnippetBytes.Length];
            SnippetBytes.CopyTo(snippetCopy, 0);
            return new QuarantinedWalFrame(
                QuarantineId,
                StreamOffset,
                DeclaredLength,
                CapturedByteCount,
                ExpectedChecksum,
                ActualChecksum,
                SuspectedLsn,
                SuspectedTxId,
                Reason,
                Severity,
                ResolutionState,
                QuarantinedAtTicks,
                FrameDigestHex,
                snippetCopy,
                Details,
                OperatorNote);
        }
    }

    private sealed record FrameFailure(
        WalCorruptionReason Reason,
        QuarantineSeverity Severity,
        int DeclaredLength,
        int SuspectSpanBytes,
        uint? ExpectedChecksum,
        uint? ActualChecksum,
        long? SuspectedLsn,
        long? SuspectedTxId,
        string Details);

    private readonly object _sync = new();
    private readonly int _maxEntries;
    private readonly long _maxTotalCapturedBytes;
    private readonly int _maxSnippetBytes;
    private readonly int _maxFrameBodyBytes;
    private readonly bool _evictOldestWhenFull;
    private readonly WalFrameChecksumKind _checksumKind;

    private readonly List<QuarantineEntryState> _entries = new();
    private readonly Dictionary<(long Offset, string Digest), long> _dedupMap = new();
    private long _nextQuarantineId = 1;
    private long _totalCapturedBytes;
    private long _totalQuarantinedEver;
    private long _evictedCount;

    public CorruptFrameQuarantine(
        int maxEntries = 256,
        long maxTotalCapturedBytes = 1024 * 1024,
        int maxSnippetBytes = 4096,
        int maxFrameBodyBytes = 16 * 1024 * 1024,
        bool evictOldestWhenFull = true,
        WalFrameChecksumKind checksumKind = WalFrameChecksumKind.Fnv1a)
    {
        if (maxEntries < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEntries), "Max entries must be >= 1.");
        }
        if (maxSnippetBytes < 16)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSnippetBytes), "Max snippet bytes must be >= 16.");
        }
        if (maxTotalCapturedBytes < maxSnippetBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxTotalCapturedBytes),
                "Max total captured bytes must be >= maxSnippetBytes.");
        }
        if (maxFrameBodyBytes < MinRecordBodyBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxFrameBodyBytes),
                $"Max frame body bytes must be >= {MinRecordBodyBytes}.");
        }
        if (!Enum.IsDefined(checksumKind))
        {
            throw new ArgumentOutOfRangeException(nameof(checksumKind), "Invalid WAL frame checksum kind.");
        }

        _maxEntries = maxEntries;
        _maxTotalCapturedBytes = maxTotalCapturedBytes;
        _maxSnippetBytes = maxSnippetBytes;
        _maxFrameBodyBytes = maxFrameBodyBytes;
        _evictOldestWhenFull = evictOldestWhenFull;
        _checksumKind = checksumKind;
    }

    public int MaxEntries => _maxEntries;
    public long MaxTotalCapturedBytes => _maxTotalCapturedBytes;
    public int MaxSnippetBytes => _maxSnippetBytes;
    public WalFrameChecksumKind ChecksumKind => _checksumKind;

    public StreamQuarantineScanResult ScanStreamAndQuarantine(
        ReadOnlySpan<byte> walStream,
        long baseStreamOffset = 0,
        long expectedMinLsn = 1,
        long currentTicks = 0,
        StreamResyncMode resyncMode = StreamResyncMode.StopAtFirstCorruption)
    {
        if (baseStreamOffset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(baseStreamOffset), "Base stream offset cannot be negative.");
        }
        if (expectedMinLsn < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(expectedMinLsn), "Expected minimum LSN must be >= 1.");
        }
        if (currentTicks < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTicks), "Timestamp cannot be negative.");
        }
        if (!Enum.IsDefined(resyncMode))
        {
            throw new ArgumentOutOfRangeException(nameof(resyncMode), "Invalid stream resync mode.");
        }

        List<WalRecord> validRecords = new();
        List<QuarantinedWalFrame> newlyQuarantined = new();
        long lastValidLsn = expectedMinLsn - 1;
        int pos = 0;
        int resyncSkips = 0;
        bool stoppedOnTornTail = false;

        while (pos < walStream.Length)
        {
            if (TryParseFrameAt(
                    walStream,
                    pos,
                    lastValidLsn,
                    out WalRecord? validRecord,
                    out int frameLen,
                    out FrameFailure? failure))
            {
                validRecords.Add(validRecord!);
                lastValidLsn = validRecord!.Lsn;
                pos += frameLen;
                continue;
            }

            FrameFailure fail = failure!;
            if (resyncMode == StreamResyncMode.StopAtFirstCorruption)
            {
                int remaining = walStream.Length - pos;
                int captureLen = Math.Min(remaining, Math.Max(4, fail.SuspectSpanBytes));
                QuarantinedWalFrame entry = RecordQuarantineInternal(
                    walStream.Slice(pos, captureLen),
                    baseStreamOffset + pos,
                    fail.DeclaredLength,
                    captureLen,
                    fail.ExpectedChecksum,
                    fail.ActualChecksum,
                    fail.SuspectedLsn,
                    fail.SuspectedTxId,
                    fail.Reason,
                    fail.Severity,
                    currentTicks,
                    fail.Details);
                newlyQuarantined.Add(entry);
                stoppedOnTornTail = fail.Reason is WalCorruptionReason.TruncatedHeader
                    or WalCorruptionReason.TruncatedPayload;
                pos = walStream.Length;
                break;
            }

            int nextValidPos = FindNextValidFrameOffset(walStream, pos + 1, lastValidLsn);
            int corruptSpan = nextValidPos - pos;
            QuarantinedWalFrame resyncEntry = RecordQuarantineInternal(
                walStream.Slice(pos, corruptSpan),
                baseStreamOffset + pos,
                fail.DeclaredLength,
                corruptSpan,
                fail.ExpectedChecksum,
                fail.ActualChecksum,
                fail.SuspectedLsn,
                fail.SuspectedTxId,
                fail.Reason,
                fail.Severity,
                currentTicks,
                fail.Details);
            newlyQuarantined.Add(resyncEntry);

            if (nextValidPos < walStream.Length)
            {
                resyncSkips += 1;
            }
            else
            {
                stoppedOnTornTail = fail.Reason is WalCorruptionReason.TruncatedHeader
                    or WalCorruptionReason.TruncatedPayload;
            }

            pos = nextValidPos;
        }

        return new StreamQuarantineScanResult(
            validRecords.Count,
            newlyQuarantined.Count,
            resyncSkips,
            walStream.Length,
            lastValidLsn,
            stoppedOnTornTail,
            validRecords,
            newlyQuarantined);
    }

    public QuarantinedWalFrame QuarantineFrame(
        ReadOnlySpan<byte> frameBytes,
        long streamOffset,
        int declaredLength,
        WalCorruptionReason reason,
        QuarantineSeverity severity,
        long currentTicks,
        string details,
        uint? expectedChecksum = null,
        uint? actualChecksum = null,
        long? suspectedLsn = null,
        long? suspectedTxId = null)
    {
        if (streamOffset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(streamOffset), "Stream offset cannot be negative.");
        }
        if (currentTicks < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTicks), "Timestamp cannot be negative.");
        }
        if (!Enum.IsDefined(reason))
        {
            throw new ArgumentOutOfRangeException(nameof(reason), "Invalid corruption reason.");
        }
        if (!Enum.IsDefined(severity))
        {
            throw new ArgumentOutOfRangeException(nameof(severity), "Invalid severity.");
        }
        if (string.IsNullOrWhiteSpace(details))
        {
            throw new ArgumentException("Details cannot be empty.", nameof(details));
        }

        return RecordQuarantineInternal(
            frameBytes,
            streamOffset,
            declaredLength,
            frameBytes.Length,
            expectedChecksum,
            actualChecksum,
            suspectedLsn,
            suspectedTxId,
            reason,
            severity,
            currentTicks,
            details);
    }

    public bool TryGetEntry(long quarantineId, out QuarantinedWalFrame? entry)
    {
        lock (_sync)
        {
            QuarantineEntryState? found = _entries.FirstOrDefault(e => e.QuarantineId == quarantineId);
            if (found is null)
            {
                entry = null;
                return false;
            }
            entry = found.ToSnapshot();
            return true;
        }
    }

    public IReadOnlyList<QuarantinedWalFrame> GetAllEntries(QuarantineResolutionState? stateFilter = null)
    {
        if (stateFilter.HasValue && !Enum.IsDefined(stateFilter.Value))
        {
            throw new ArgumentOutOfRangeException(nameof(stateFilter), "Invalid resolution state filter.");
        }

        lock (_sync)
        {
            IEnumerable<QuarantineEntryState> query = _entries;
            if (stateFilter.HasValue)
            {
                query = query.Where(e => e.ResolutionState == stateFilter.Value);
            }
            return query.Select(static e => e.ToSnapshot()).ToList();
        }
    }

    public bool Acknowledge(long quarantineId, string? operatorNote = null)
    {
        lock (_sync)
        {
            QuarantineEntryState? found = _entries.FirstOrDefault(e => e.QuarantineId == quarantineId);
            if (found is null || found.ResolutionState == QuarantineResolutionState.Purged)
            {
                return false;
            }

            found.ResolutionState = QuarantineResolutionState.Acknowledged;
            found.OperatorNote = string.IsNullOrWhiteSpace(operatorNote) ? found.OperatorNote : operatorNote.Trim();
            return true;
        }
    }

    public bool MarkPurged(long quarantineId)
    {
        lock (_sync)
        {
            QuarantineEntryState? found = _entries.FirstOrDefault(e => e.QuarantineId == quarantineId);
            if (found is null)
            {
                return false;
            }
            found.ResolutionState = QuarantineResolutionState.Purged;
            return true;
        }
    }

    public int PurgeResolved(long olderThanOrEqualTicks)
    {
        if (olderThanOrEqualTicks < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(olderThanOrEqualTicks), "Timestamp cannot be negative.");
        }

        lock (_sync)
        {
            int removed = 0;
            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                QuarantineEntryState item = _entries[i];
                if (item.ResolutionState != QuarantineResolutionState.PendingReview
                    && item.QuarantinedAtTicks <= olderThanOrEqualTicks)
                {
                    RemoveEntryAtUnsafe(i);
                    removed += 1;
                }
            }
            return removed;
        }
    }

    public QuarantineSummary GetSummary()
    {
        lock (_sync)
        {
            int pending = 0;
            int acked = 0;
            int purged = 0;
            Dictionary<WalCorruptionReason, int> byReason = new();

            foreach (QuarantineEntryState entry in _entries)
            {
                switch (entry.ResolutionState)
                {
                    case QuarantineResolutionState.PendingReview:
                        pending += 1;
                        break;
                    case QuarantineResolutionState.Acknowledged:
                        acked += 1;
                        break;
                    case QuarantineResolutionState.Purged:
                        purged += 1;
                        break;
                }
                byReason[entry.Reason] = byReason.GetValueOrDefault(entry.Reason) + 1;
            }

            return new QuarantineSummary(
                _entries.Count,
                pending,
                acked,
                purged,
                _totalCapturedBytes,
                _totalQuarantinedEver,
                _evictedCount,
                byReason);
        }
    }

    public string FormatForensicReport(long quarantineId)
    {
        if (!TryGetEntry(quarantineId, out QuarantinedWalFrame? entry) || entry is null)
        {
            throw new KeyNotFoundException($"Quarantine entry {quarantineId} was not found.");
        }

        StringBuilder sb = new();
        sb.AppendLine($"=== WAL Corrupt Frame Quarantine #{entry.QuarantineId} ===");
        sb.AppendLine($"Offset         : {entry.StreamOffset}");
        sb.AppendLine($"Reason/Severity: {entry.Reason} ({entry.Severity})");
        sb.AppendLine($"State          : {entry.ResolutionState}");
        sb.AppendLine($"Lengths        : Declared={entry.DeclaredLength}, Captured={entry.CapturedByteCount}, Snippet={entry.SnippetBytes.Length}");
        sb.AppendLine($"Suspected LSN  : {(entry.SuspectedLsn.HasValue ? entry.SuspectedLsn.Value.ToString() : "N/A")}");
        sb.AppendLine($"Checksum       : Expected={FormatChecksum(entry.ExpectedChecksum)}, Actual={FormatChecksum(entry.ActualChecksum)}");
        sb.AppendLine($"Digest (SHA256): {entry.FrameDigestHex}");
        sb.AppendLine($"Details        : {entry.Details}");
        sb.AppendLine($"Hex Snippet    : {Convert.ToHexString(entry.SnippetBytes)}");
        return sb.ToString().TrimEnd();
    }

    public static byte[] BuildValidWalFrame(
        WalRecord record,
        WalFrameChecksumKind checksumKind = WalFrameChecksumKind.Fnv1a)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (!Enum.IsDefined(checksumKind))
        {
            throw new ArgumentOutOfRangeException(nameof(checksumKind), "Invalid WAL frame checksum kind.");
        }
        byte[] tableBytes = Encoding.UTF8.GetBytes(record.TableName ?? string.Empty);
        byte[] payload = record.Payload ?? Array.Empty<byte>();
        int bodyLen = 8 + 8 + 1 + 4 + tableBytes.Length + 8 + 4 + payload.Length;
        byte[] frame = new byte[4 + bodyLen + 4];

        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), bodyLen);
        int pos = 4;
        BinaryPrimitives.WriteInt64LittleEndian(frame.AsSpan(pos, 8), record.Lsn);
        pos += 8;
        BinaryPrimitives.WriteInt64LittleEndian(frame.AsSpan(pos, 8), record.TransactionId);
        pos += 8;
        frame[pos++] = (byte)record.Type;
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(pos, 4), tableBytes.Length);
        pos += 4;
        tableBytes.CopyTo(frame.AsSpan(pos));
        pos += tableBytes.Length;
        BinaryPrimitives.WriteInt64LittleEndian(frame.AsSpan(pos, 8), record.Key);
        pos += 8;
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(pos, 4), payload.Length);
        pos += 4;
        payload.CopyTo(frame.AsSpan(pos));
        pos += payload.Length;

        uint checksum = ComputeChecksum(frame.AsSpan(4, bodyLen), checksumKind);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(pos, 4), checksum);
        return frame;
    }

    private QuarantinedWalFrame RecordQuarantineInternal(
        ReadOnlySpan<byte> rawBytes,
        long streamOffset,
        int declaredLength,
        int capturedByteCount,
        uint? expectedChecksum,
        uint? actualChecksum,
        long? suspectedLsn,
        long? suspectedTxId,
        WalCorruptionReason reason,
        QuarantineSeverity severity,
        long currentTicks,
        string details)
    {
        int snippetLen = Math.Min(rawBytes.Length, _maxSnippetBytes);
        byte[] snippet = rawBytes.Slice(0, snippetLen).ToArray();
        string digestHex = Convert.ToHexString(SHA256.HashData(rawBytes));

        lock (_sync)
        {
            if (_dedupMap.TryGetValue((streamOffset, digestHex), out long existingId))
            {
                QuarantineEntryState? existing = _entries.FirstOrDefault(e => e.QuarantineId == existingId);
                if (existing is not null)
                {
                    return existing.ToSnapshot();
                }
                _dedupMap.Remove((streamOffset, digestHex));
            }

            EnsureCapacityForUnsafe(snippet.Length);

            long id = _nextQuarantineId++;
            QuarantineEntryState state = new(
                id,
                streamOffset,
                declaredLength,
                capturedByteCount,
                expectedChecksum,
                actualChecksum,
                suspectedLsn,
                suspectedTxId,
                reason,
                severity,
                currentTicks,
                digestHex,
                snippet,
                details);

            _entries.Add(state);
            _dedupMap[(streamOffset, digestHex)] = id;
            _totalCapturedBytes += snippet.Length;
            _totalQuarantinedEver += 1;
            return state.ToSnapshot();
        }
    }

    private void EnsureCapacityForUnsafe(int incomingSnippetBytes)
    {
        while (_entries.Count >= _maxEntries || _totalCapturedBytes + incomingSnippetBytes > _maxTotalCapturedBytes)
        {
            if (!_evictOldestWhenFull)
            {
                throw new StrataStorageException(
                    "ST7301",
                    $"Corrupt frame quarantine capacity exhausted ({_entries.Count}/{_maxEntries} entries, {_totalCapturedBytes}/{_maxTotalCapturedBytes} bytes).");
            }

            if (_entries.Count == 0)
            {
                break;
            }

            int victimIndex = _entries.FindIndex(static e => e.ResolutionState == QuarantineResolutionState.Purged);
            if (victimIndex < 0)
            {
                victimIndex = _entries.FindIndex(static e => e.ResolutionState == QuarantineResolutionState.Acknowledged);
            }
            if (victimIndex < 0)
            {
                victimIndex = 0;
            }

            RemoveEntryAtUnsafe(victimIndex);
            _evictedCount += 1;
        }
    }

    private void RemoveEntryAtUnsafe(int index)
    {
        QuarantineEntryState victim = _entries[index];
        _totalCapturedBytes -= victim.SnippetBytes.Length;
        _dedupMap.Remove((victim.StreamOffset, victim.FrameDigestHex));
        _entries.RemoveAt(index);
    }

    private int FindNextValidFrameOffset(ReadOnlySpan<byte> stream, int startPos, long lastValidLsn)
    {
        for (int pos = startPos; pos < stream.Length; pos++)
        {
            if (TryParseFrameAt(stream, pos, lastValidLsn, out _, out _, out _))
            {
                return pos;
            }
        }
        return stream.Length;
    }

    private bool TryParseFrameAt(
        ReadOnlySpan<byte> stream,
        int offset,
        long lastValidLsn,
        out WalRecord? record,
        out int totalFrameBytes,
        out FrameFailure? failure)
    {
        record = null;
        totalFrameBytes = 0;
        int remaining = stream.Length - offset;

        if (remaining < 4)
        {
            failure = new FrameFailure(
                WalCorruptionReason.TruncatedHeader,
                QuarantineSeverity.Warning,
                0,
                remaining,
                null,
                null,
                null,
                null,
                $"Only {remaining} header byte(s) remaining at offset {offset}.");
            return false;
        }

        int bodyLen = BinaryPrimitives.ReadInt32LittleEndian(stream.Slice(offset, 4));
        if (bodyLen < MinRecordBodyBytes || bodyLen > _maxFrameBodyBytes)
        {
            failure = new FrameFailure(
                WalCorruptionReason.InvalidLength,
                QuarantineSeverity.Error,
                bodyLen,
                Math.Min(remaining, 64),
                null,
                null,
                null,
                null,
                $"Declared frame body length {bodyLen} outside [{MinRecordBodyBytes}..{_maxFrameBodyBytes}].");
            return false;
        }

        long fullFrameLenLong = 4L + bodyLen + 4L;
        if (fullFrameLenLong > remaining)
        {
            long? partialLsn = remaining >= 12 ? BinaryPrimitives.ReadInt64LittleEndian(stream.Slice(offset + 4, 8)) : null;
            long? partialTx = remaining >= 20 ? BinaryPrimitives.ReadInt64LittleEndian(stream.Slice(offset + 12, 8)) : null;
            failure = new FrameFailure(
                WalCorruptionReason.TruncatedPayload,
                QuarantineSeverity.Warning,
                bodyLen,
                remaining,
                null,
                null,
                partialLsn,
                partialTx,
                $"Frame declares {fullFrameLenLong} bytes but only {remaining} byte(s) remain.");
            return false;
        }

        int fullFrameLen = (int)fullFrameLenLong;
        ReadOnlySpan<byte> body = stream.Slice(offset + 4, bodyLen);
        uint storedCrc = BinaryPrimitives.ReadUInt32LittleEndian(stream.Slice(offset + 4 + bodyLen, 4));
        uint actualCrc = ComputeChecksum(body, _checksumKind);

        long lsn = BinaryPrimitives.ReadInt64LittleEndian(body.Slice(0, 8));
        long txId = BinaryPrimitives.ReadInt64LittleEndian(body.Slice(8, 8));

        if (storedCrc != actualCrc)
        {
            failure = new FrameFailure(
                WalCorruptionReason.ChecksumMismatch,
                QuarantineSeverity.Error,
                bodyLen,
                fullFrameLen,
                storedCrc,
                actualCrc,
                lsn,
                txId,
                $"Frame checksum mismatch ({_checksumKind}): expected 0x{storedCrc:X8}, actual 0x{actualCrc:X8}.");
            return false;
        }

        int pos = 16;
        WalRecordType recType = (WalRecordType)body[pos++];
        if (!Enum.IsDefined(recType))
        {
            failure = new FrameFailure(
                WalCorruptionReason.InvalidRecordType,
                QuarantineSeverity.Error,
                bodyLen,
                fullFrameLen,
                storedCrc,
                actualCrc,
                lsn,
                txId,
                $"Invalid WAL record type byte 0x{(byte)recType:X2}.");
            return false;
        }

        int tableLen = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(pos, 4));
        pos += 4;
        if (tableLen < 0 || pos + tableLen + 12 > bodyLen)
        {
            failure = new FrameFailure(
                WalCorruptionReason.MalformedFieldBounds,
                QuarantineSeverity.Error,
                bodyLen,
                fullFrameLen,
                storedCrc,
                actualCrc,
                lsn,
                txId,
                $"Table length {tableLen} exceeds frame body bounds ({bodyLen}).");
            return false;
        }

        string tableName;
        try
        {
            tableName = StrictUtf8.GetString(body.Slice(pos, tableLen));
        }
        catch (DecoderFallbackException)
        {
            failure = new FrameFailure(
                WalCorruptionReason.MalformedTableName,
                QuarantineSeverity.Error,
                bodyLen,
                fullFrameLen,
                storedCrc,
                actualCrc,
                lsn,
                txId,
                "Invalid UTF-8 byte sequence in WAL record table name.");
            return false;
        }

        pos += tableLen;
        long key = BinaryPrimitives.ReadInt64LittleEndian(body.Slice(pos, 8));
        pos += 8;
        int dataLen = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(pos, 4));
        pos += 4;

        if (dataLen < 0 || pos + dataLen != bodyLen)
        {
            failure = new FrameFailure(
                WalCorruptionReason.MalformedFieldBounds,
                QuarantineSeverity.Error,
                bodyLen,
                fullFrameLen,
                storedCrc,
                actualCrc,
                lsn,
                txId,
                $"Payload length {dataLen} does not match remaining body bytes ({bodyLen - pos}).");
            return false;
        }

        if (lsn <= lastValidLsn)
        {
            failure = new FrameFailure(
                WalCorruptionReason.LsnRegression,
                QuarantineSeverity.Critical,
                bodyLen,
                fullFrameLen,
                storedCrc,
                actualCrc,
                lsn,
                txId,
                $"LSN regression detected: frame LSN {lsn} <= previous valid LSN {lastValidLsn}.");
            return false;
        }

        byte[] payload = body.Slice(pos, dataLen).ToArray();
        record = new WalRecord(lsn, txId, recType, tableName, key, payload);
        totalFrameBytes = fullFrameLen;
        failure = null;
        return true;
    }

    private static uint ComputeChecksum(ReadOnlySpan<byte> data, WalFrameChecksumKind kind)
    {
        if (kind == WalFrameChecksumKind.Crc32Castagnoli)
        {
            return Crc32CastagnoliChecksum.Compute(data);
        }

        uint hash = 2166136261u;
        foreach (byte b in data)
        {
            hash ^= b;
            hash *= 16777619u;
        }
        return hash;
    }

    private static string FormatChecksum(uint? checksum)
    {
        return checksum.HasValue ? $"0x{checksum.Value:X8}" : "N/A";
    }
}
