using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Text;
using Strata.Core.Storage;
using Strata.Core.Storage.Checksums;

namespace Strata.Core.Transactions.Distributed;

public enum ParticipantTxPhase : byte
{
    Prepared = 1,
    Committed = 2,
    Aborted = 3,
    HeuristicCommitted = 4,
    HeuristicAborted = 5
}

public enum ParticipantWalRecordType : byte
{
    Prepare = 1,
    Commit = 2,
    Abort = 3,
    HeuristicCommit = 4,
    HeuristicAbort = 5
}

public sealed record PreparedTxRecord(
    long Lsn,
    ParticipantWalRecordType RecordType,
    string GlobalTxId,
    string CoordinatorId,
    long LocalTxId,
    byte[] Payload,
    IReadOnlyList<string> LockResources,
    DateTimeOffset TimestampUtc);

public sealed record PreparedParticipantEntry(
    string GlobalTxId,
    string CoordinatorId,
    long LocalTxId,
    long PrepareLsn,
    long? TerminalLsn,
    ParticipantTxPhase Phase,
    byte[] PreparedPayload,
    IReadOnlyList<string> LockResources,
    DateTimeOffset PreparedAtUtc,
    DateTimeOffset? ResolvedAtUtc);

public sealed record ParticipantRecoverySummary(
    int RecordsReplayed,
    int RecoveredPreparedCount,
    int CommittedCount,
    int AbortedCount,
    int HeuristicCount,
    long HighestLsn,
    bool TruncatedTailSkipped);

/// <summary>
/// Durable participant-side WAL for 2PC prepared transactions, supporting binary
/// persistence with per-record CRC-32C checksums, safe compaction of resolved entries,
/// torn-tail truncation handling, and recovery of in-doubt prepared transactions.
/// </summary>
public sealed class PreparedTxParticipantLog
{
    public const uint LogMagic = 0x4C505450u; // "PTPL"
    public const ushort FormatVersion = 1;
    private const int HeaderSizeBytes = 20;
    private const int MaxFrameBodyBytes = 16 * 1024 * 1024;

    private sealed class MutableParticipantEntry
    {
        public MutableParticipantEntry(
            string globalTxId,
            string coordinatorId,
            long localTxId,
            long prepareLsn,
            byte[] preparedPayload,
            string[] lockResources,
            DateTimeOffset preparedAtUtc)
        {
            GlobalTxId = globalTxId;
            CoordinatorId = coordinatorId;
            LocalTxId = localTxId;
            PrepareLsn = prepareLsn;
            PreparedPayload = preparedPayload;
            LockResources = lockResources;
            PreparedAtUtc = preparedAtUtc;
            Phase = ParticipantTxPhase.Prepared;
        }

        public string GlobalTxId { get; }
        public string CoordinatorId { get; }
        public long LocalTxId { get; }
        public long PrepareLsn { get; }
        public long? TerminalLsn { get; set; }
        public ParticipantTxPhase Phase { get; set; }
        public byte[] PreparedPayload { get; }
        public string[] LockResources { get; }
        public DateTimeOffset PreparedAtUtc { get; }
        public DateTimeOffset? ResolvedAtUtc { get; set; }
    }

    private readonly object _sync = new();
    private readonly Func<DateTimeOffset> _clock;
    private readonly Dictionary<string, MutableParticipantEntry> _entries = new(StringComparer.Ordinal);
    private readonly List<PreparedTxRecord> _walRecords = new();
    private long _nextLsn;

    public PreparedTxParticipantLog(Func<DateTimeOffset>? clock = null)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public PreparedParticipantEntry LogPrepare(
        string globalTxId,
        string coordinatorId,
        long localTxId,
        ReadOnlySpan<byte> preparedPayload,
        IReadOnlyList<string>? lockResources = null)
    {
        string txKey = ValidateId(globalTxId, nameof(globalTxId));
        string coordKey = ValidateId(coordinatorId, nameof(coordinatorId));
        if (localTxId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(localTxId), "Local transaction id must be positive.");
        }

        string[] normalizedLocks = NormalizeLockResources(lockResources);
        byte[] payloadCopy = preparedPayload.ToArray();

        lock (_sync)
        {
            if (_entries.ContainsKey(txKey))
            {
                throw new StrataStorageException(
                    "ST8231",
                    $"Participant log already contains an entry for global transaction '{txKey}'.");
            }

            long lsn = ++_nextLsn;
            DateTimeOffset now = _clock();
            PreparedTxRecord record = new(
                lsn,
                ParticipantWalRecordType.Prepare,
                txKey,
                coordKey,
                localTxId,
                payloadCopy,
                normalizedLocks,
                now);
            _walRecords.Add(record);

            MutableParticipantEntry entry = new(
                txKey,
                coordKey,
                localTxId,
                lsn,
                payloadCopy,
                normalizedLocks,
                now);
            _entries[txKey] = entry;
            return ToSnapshot(entry);
        }
    }

    public PreparedParticipantEntry LogCommit(string globalTxId)
    {
        return ApplyPhaseTransition(
            globalTxId,
            ParticipantWalRecordType.Commit,
            ParticipantTxPhase.Committed,
            idempotentTargetPhase: ParticipantTxPhase.Committed);
    }

    public PreparedParticipantEntry LogAbort(string globalTxId)
    {
        return ApplyPhaseTransition(
            globalTxId,
            ParticipantWalRecordType.Abort,
            ParticipantTxPhase.Aborted,
            idempotentTargetPhase: ParticipantTxPhase.Aborted);
    }

    public PreparedParticipantEntry LogHeuristicDecision(string globalTxId, bool commitDecision)
    {
        ParticipantWalRecordType recType = commitDecision
            ? ParticipantWalRecordType.HeuristicCommit
            : ParticipantWalRecordType.HeuristicAbort;
        ParticipantTxPhase targetPhase = commitDecision
            ? ParticipantTxPhase.HeuristicCommitted
            : ParticipantTxPhase.HeuristicAborted;
        return ApplyPhaseTransition(globalTxId, recType, targetPhase, idempotentTargetPhase: targetPhase);
    }

    public bool TryGetEntry(string globalTxId, [NotNullWhen(true)] out PreparedParticipantEntry? entry)
    {
        if (string.IsNullOrWhiteSpace(globalTxId))
        {
            entry = null;
            return false;
        }
        lock (_sync)
        {
            if (_entries.TryGetValue(globalTxId.Trim(), out MutableParticipantEntry? found))
            {
                entry = ToSnapshot(found);
                return true;
            }
            entry = null;
            return false;
        }
    }

    public PreparedParticipantEntry GetEntryOrThrow(string globalTxId)
    {
        if (!TryGetEntry(globalTxId, out PreparedParticipantEntry? entry))
        {
            throw new StrataStorageException(
                "ST8232",
                $"Global transaction '{globalTxId}' was not found in participant log.");
        }
        return entry;
    }

    public IReadOnlyList<PreparedParticipantEntry> GetInDoubtTransactions()
    {
        lock (_sync)
        {
            return _entries.Values
                .Where(static e => e.Phase == ParticipantTxPhase.Prepared)
                .OrderBy(static e => e.PrepareLsn)
                .Select(ToSnapshot)
                .ToArray();
        }
    }

    public IReadOnlyList<PreparedParticipantEntry> GetInDoubtOlderThan(TimeSpan minimumAge)
    {
        if (minimumAge < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(minimumAge), "Minimum age cannot be negative.");
        }
        lock (_sync)
        {
            DateTimeOffset cutoff = _clock() - minimumAge;
            return _entries.Values
                .Where(e => e.Phase == ParticipantTxPhase.Prepared && e.PreparedAtUtc <= cutoff)
                .OrderBy(static e => e.PrepareLsn)
                .Select(ToSnapshot)
                .ToArray();
        }
    }

    public IReadOnlyList<PreparedTxRecord> GetWalRecords()
    {
        lock (_sync)
        {
            return _walRecords
                .Select(static r => r with
                {
                    Payload = r.Payload.ToArray(),
                    LockResources = r.LockResources.ToArray()
                })
                .ToArray();
        }
    }

    public int CompactResolvedEntries(bool includeHeuristicResolved = false)
    {
        lock (_sync)
        {
            List<string> toPurge = new();
            foreach (MutableParticipantEntry entry in _entries.Values)
            {
                bool isStandardResolved = entry.Phase == ParticipantTxPhase.Committed
                    || entry.Phase == ParticipantTxPhase.Aborted;
                bool isHeuristic = entry.Phase == ParticipantTxPhase.HeuristicCommitted
                    || entry.Phase == ParticipantTxPhase.HeuristicAborted;
                if (isStandardResolved || (includeHeuristicResolved && isHeuristic))
                {
                    toPurge.Add(entry.GlobalTxId);
                }
            }

            if (toPurge.Count == 0)
            {
                return 0;
            }

            HashSet<string> purgedSet = new(toPurge, StringComparer.Ordinal);
            foreach (string id in toPurge)
            {
                _entries.Remove(id);
            }
            _walRecords.RemoveAll(r => purgedSet.Contains(r.GlobalTxId));
            return toPurge.Count;
        }
    }

    public byte[] SerializeToBytes()
    {
        lock (_sync)
        {
            List<byte[]> encodedFrames = new(_walRecords.Count);
            int totalBytes = HeaderSizeBytes;
            foreach (PreparedTxRecord rec in _walRecords)
            {
                byte[] frame = EncodeRecordFrame(rec);
                encodedFrames.Add(frame);
                totalBytes += frame.Length;
            }

            byte[] buffer = new byte[totalBytes];
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(0, 4), LogMagic);
            BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(4, 2), FormatVersion);
            BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(6, 2), 0);
            BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(8, 8), _nextLsn);
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(16, 4), encodedFrames.Count);

            int offset = HeaderSizeBytes;
            foreach (byte[] frame in encodedFrames)
            {
                frame.CopyTo(buffer, offset);
                offset += frame.Length;
            }
            return buffer;
        }
    }

    public void SaveToFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new StrataStorageException("ST8230", "Participant log file path cannot be empty.");
        }
        string fullPath = Path.GetFullPath(filePath);
        string? dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        byte[] bytes = SerializeToBytes();
        File.WriteAllBytes(fullPath, bytes);
    }

    public static PreparedTxParticipantLog LoadFromFile(
        string filePath,
        out ParticipantRecoverySummary summary,
        bool allowTruncatedTail = false,
        Func<DateTimeOffset>? clock = null)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new StrataStorageException("ST8230", "Participant log file path cannot be empty.");
        }
        byte[] bytes = File.ReadAllBytes(Path.GetFullPath(filePath));
        return RecoverFromBytes(bytes, out summary, allowTruncatedTail, clock);
    }

    public static PreparedTxParticipantLog RecoverFromBytes(
        ReadOnlySpan<byte> data,
        out ParticipantRecoverySummary summary,
        bool allowTruncatedTail = false,
        Func<DateTimeOffset>? clock = null)
    {
        if (data.Length < HeaderSizeBytes)
        {
            throw new StrataStorageException("ST8234", "Truncated participant WAL header.");
        }

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(0, 4));
        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(4, 2));
        long headerNextLsn = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(8, 8));
        int recordCount = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(16, 4));

        if (magic != LogMagic)
        {
            throw new StrataStorageException("ST8236", $"Invalid participant WAL magic: 0x{magic:X8}.");
        }
        if (version != FormatVersion)
        {
            throw new StrataStorageException("ST8236", $"Unsupported participant WAL version: {version}.");
        }
        if (recordCount < 0 || headerNextLsn < 0)
        {
            throw new StrataStorageException("ST8236", "Corrupt participant WAL header metadata.");
        }

        PreparedTxParticipantLog recovered = new(clock);
        int offset = HeaderSizeBytes;
        int replayed = 0;
        bool truncatedTailSkipped = false;

        for (int i = 0; i < recordCount; i++)
        {
            if (offset + 4 > data.Length)
            {
                if (allowTruncatedTail)
                {
                    truncatedTailSkipped = true;
                    break;
                }
                throw new StrataStorageException("ST8234", $"Truncated participant WAL record length at index {i}.");
            }

            int bodyLen = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset, 4));
            if (bodyLen <= 0 || bodyLen > MaxFrameBodyBytes)
            {
                throw new StrataStorageException("ST8235", $"Invalid participant WAL record body length: {bodyLen}.");
            }

            int totalFrameLen = 4 + bodyLen + 4;
            if (offset + totalFrameLen > data.Length)
            {
                if (allowTruncatedTail)
                {
                    truncatedTailSkipped = true;
                    break;
                }
                throw new StrataStorageException("ST8234", $"Truncated participant WAL record payload at index {i}.");
            }

            uint expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset + 4 + bodyLen, 4));
            uint actualCrc = Crc32CastagnoliChecksum.Compute(data.Slice(offset, 4 + bodyLen));
            if (expectedCrc != actualCrc)
            {
                throw new StrataStorageException(
                    "ST8235",
                    $"Participant WAL record {i} failed CRC-32C verification (expected 0x{expectedCrc:X8}, got 0x{actualCrc:X8}).");
            }

            PreparedTxRecord record = DecodeRecordBody(data.Slice(offset + 4, bodyLen));
            recovered.ReplayRecord(record);
            replayed += 1;
            offset += totalFrameLen;
        }

        if (!truncatedTailSkipped && offset != data.Length)
        {
            throw new StrataStorageException("ST8235", "Unexpected trailing bytes after participant WAL records.");
        }

        recovered._nextLsn = Math.Max(recovered._nextLsn, headerNextLsn);
        summary = recovered.BuildRecoverySummary(replayed, truncatedTailSkipped);
        return recovered;
    }

    private PreparedParticipantEntry ApplyPhaseTransition(
        string globalTxId,
        ParticipantWalRecordType recordType,
        ParticipantTxPhase targetPhase,
        ParticipantTxPhase idempotentTargetPhase)
    {
        string txKey = ValidateId(globalTxId, nameof(globalTxId));
        lock (_sync)
        {
            if (!_entries.TryGetValue(txKey, out MutableParticipantEntry? entry))
            {
                throw new StrataStorageException(
                    "ST8232",
                    $"Global transaction '{txKey}' was not found in participant log.");
            }
            if (entry.Phase == idempotentTargetPhase)
            {
                return ToSnapshot(entry);
            }
            if (entry.Phase != ParticipantTxPhase.Prepared)
            {
                throw new StrataStorageException(
                    "ST8233",
                    $"Cannot transition global transaction '{txKey}' from {entry.Phase} to {targetPhase}.");
            }

            long lsn = ++_nextLsn;
            DateTimeOffset now = _clock();
            PreparedTxRecord record = new(
                lsn,
                recordType,
                txKey,
                entry.CoordinatorId,
                entry.LocalTxId,
                Array.Empty<byte>(),
                Array.Empty<string>(),
                now);
            _walRecords.Add(record);

            entry.Phase = targetPhase;
            entry.TerminalLsn = lsn;
            entry.ResolvedAtUtc = now;
            return ToSnapshot(entry);
        }
    }

    private void ReplayRecord(PreparedTxRecord record)
    {
        _walRecords.Add(record);
        if (record.Lsn > _nextLsn)
        {
            _nextLsn = record.Lsn;
        }

        switch (record.RecordType)
        {
            case ParticipantWalRecordType.Prepare:
                if (_entries.ContainsKey(record.GlobalTxId))
                {
                    throw new StrataStorageException(
                        "ST8235",
                        $"Duplicate Prepare record for '{record.GlobalTxId}' during WAL replay.");
                }
                _entries[record.GlobalTxId] = new MutableParticipantEntry(
                    record.GlobalTxId,
                    record.CoordinatorId,
                    record.LocalTxId,
                    record.Lsn,
                    record.Payload,
                    record.LockResources.ToArray(),
                    record.TimestampUtc);
                break;

            case ParticipantWalRecordType.Commit:
            case ParticipantWalRecordType.Abort:
            case ParticipantWalRecordType.HeuristicCommit:
            case ParticipantWalRecordType.HeuristicAbort:
                if (!_entries.TryGetValue(record.GlobalTxId, out MutableParticipantEntry? entry))
                {
                    throw new StrataStorageException(
                        "ST8235",
                        $"Orphan {record.RecordType} record for unknown transaction '{record.GlobalTxId}'.");
                }
                entry.Phase = record.RecordType switch
                {
                    ParticipantWalRecordType.Commit => ParticipantTxPhase.Committed,
                    ParticipantWalRecordType.Abort => ParticipantTxPhase.Aborted,
                    ParticipantWalRecordType.HeuristicCommit => ParticipantTxPhase.HeuristicCommitted,
                    ParticipantWalRecordType.HeuristicAbort => ParticipantTxPhase.HeuristicAborted,
                    _ => throw new StrataStorageException("ST8235", "Invalid participant WAL record type.")
                };
                entry.TerminalLsn = record.Lsn;
                entry.ResolvedAtUtc = record.TimestampUtc;
                break;

            default:
                throw new StrataStorageException("ST8235", $"Unsupported participant WAL record type: {record.RecordType}.");
        }
    }

    private ParticipantRecoverySummary BuildRecoverySummary(int replayed, bool truncatedTailSkipped)
    {
        int prepared = 0;
        int committed = 0;
        int aborted = 0;
        int heuristic = 0;
        foreach (MutableParticipantEntry entry in _entries.Values)
        {
            switch (entry.Phase)
            {
                case ParticipantTxPhase.Prepared:
                    prepared += 1;
                    break;
                case ParticipantTxPhase.Committed:
                    committed += 1;
                    break;
                case ParticipantTxPhase.Aborted:
                    aborted += 1;
                    break;
                case ParticipantTxPhase.HeuristicCommitted:
                case ParticipantTxPhase.HeuristicAborted:
                    heuristic += 1;
                    break;
            }
        }
        return new ParticipantRecoverySummary(replayed, prepared, committed, aborted, heuristic, _nextLsn, truncatedTailSkipped);
    }

    private static byte[] EncodeRecordFrame(PreparedTxRecord rec)
    {
        int txLen = Encoding.UTF8.GetByteCount(rec.GlobalTxId);
        int coordLen = Encoding.UTF8.GetByteCount(rec.CoordinatorId);
        int locksBytes = 4;
        foreach (string res in rec.LockResources)
        {
            locksBytes += 4 + Encoding.UTF8.GetByteCount(res);
        }

        int bodyLen = 8 + 1 + 8 + 8 + 4 + txLen + 4 + coordLen + 4 + rec.Payload.Length + locksBytes;
        byte[] frame = new byte[4 + bodyLen + 4];
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), bodyLen);

        int pos = 4;
        BinaryPrimitives.WriteInt64LittleEndian(frame.AsSpan(pos, 8), rec.Lsn);
        pos += 8;
        frame[pos++] = (byte)rec.RecordType;
        BinaryPrimitives.WriteInt64LittleEndian(frame.AsSpan(pos, 8), rec.LocalTxId);
        pos += 8;
        BinaryPrimitives.WriteInt64LittleEndian(frame.AsSpan(pos, 8), rec.TimestampUtc.ToUnixTimeMilliseconds());
        pos += 8;

        pos = WriteLengthPrefixedUtf8(frame, pos, rec.GlobalTxId);
        pos = WriteLengthPrefixedUtf8(frame, pos, rec.CoordinatorId);

        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(pos, 4), rec.Payload.Length);
        pos += 4;
        rec.Payload.CopyTo(frame, pos);
        pos += rec.Payload.Length;

        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(pos, 4), rec.LockResources.Count);
        pos += 4;
        foreach (string res in rec.LockResources)
        {
            pos = WriteLengthPrefixedUtf8(frame, pos, res);
        }

        uint crc = Crc32CastagnoliChecksum.Compute(frame.AsSpan(0, 4 + bodyLen));
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(4 + bodyLen, 4), crc);
        return frame;
    }

    private static PreparedTxRecord DecodeRecordBody(ReadOnlySpan<byte> body)
    {
        if (body.Length < 37)
        {
            throw new StrataStorageException("ST8235", "Corrupt participant WAL record body (too short).");
        }

        int pos = 0;
        long lsn = BinaryPrimitives.ReadInt64LittleEndian(body.Slice(pos, 8));
        pos += 8;
        ParticipantWalRecordType recType = (ParticipantWalRecordType)body[pos++];
        if (!Enum.IsDefined(recType))
        {
            throw new StrataStorageException("ST8235", $"Unknown participant WAL record type: {(byte)recType}.");
        }
        long localTxId = BinaryPrimitives.ReadInt64LittleEndian(body.Slice(pos, 8));
        pos += 8;
        long unixMs = BinaryPrimitives.ReadInt64LittleEndian(body.Slice(pos, 8));
        pos += 8;

        string globalTxId = ReadLengthPrefixedUtf8(body, ref pos);
        string coordinatorId = ReadLengthPrefixedUtf8(body, ref pos);

        if (pos + 4 > body.Length)
        {
            throw new StrataStorageException("ST8235", "Corrupt participant WAL record payload header.");
        }
        int payloadLen = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(pos, 4));
        pos += 4;
        if (payloadLen < 0 || pos + payloadLen + 4 > body.Length)
        {
            throw new StrataStorageException("ST8235", "Corrupt participant WAL record payload length.");
        }
        byte[] payload = body.Slice(pos, payloadLen).ToArray();
        pos += payloadLen;

        int lockCount = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(pos, 4));
        pos += 4;
        if (lockCount < 0)
        {
            throw new StrataStorageException("ST8235", "Corrupt participant WAL lock count.");
        }
        string[] locks = new string[lockCount];
        for (int i = 0; i < lockCount; i++)
        {
            locks[i] = ReadLengthPrefixedUtf8(body, ref pos);
        }
        if (pos != body.Length)
        {
            throw new StrataStorageException("ST8235", "Corrupt participant WAL record trailing bytes.");
        }

        return new PreparedTxRecord(
            lsn,
            recType,
            globalTxId,
            coordinatorId,
            localTxId,
            payload,
            locks,
            DateTimeOffset.FromUnixTimeMilliseconds(unixMs));
    }

    private static int WriteLengthPrefixedUtf8(byte[] buffer, int pos, string text)
    {
        int byteCount = Encoding.UTF8.GetByteCount(text);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(pos, 4), byteCount);
        pos += 4;
        Encoding.UTF8.GetBytes(text, buffer.AsSpan(pos, byteCount));
        return pos + byteCount;
    }

    private static string ReadLengthPrefixedUtf8(ReadOnlySpan<byte> body, ref int pos)
    {
        if (pos + 4 > body.Length)
        {
            throw new StrataStorageException("ST8235", "Truncated string length in participant WAL record.");
        }
        int len = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(pos, 4));
        pos += 4;
        if (len < 0 || pos + len > body.Length)
        {
            throw new StrataStorageException("ST8235", "Invalid string length in participant WAL record.");
        }
        string value = Encoding.UTF8.GetString(body.Slice(pos, len));
        pos += len;
        return value;
    }

    private static string ValidateId(string value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new StrataStorageException("ST8230", $"Identifier '{paramName}' cannot be null or whitespace.");
        }
        return value.Trim();
    }

    private static string[] NormalizeLockResources(IReadOnlyList<string>? lockResources)
    {
        if (lockResources is null || lockResources.Count == 0)
        {
            return Array.Empty<string>();
        }
        string[] result = new string[lockResources.Count];
        for (int i = 0; i < lockResources.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(lockResources[i]))
            {
                throw new StrataStorageException("ST8230", "Lock resource name cannot be null or whitespace.");
            }
            result[i] = lockResources[i].Trim();
        }
        return result;
    }

    private static PreparedParticipantEntry ToSnapshot(MutableParticipantEntry entry)
    {
        return new PreparedParticipantEntry(
            entry.GlobalTxId,
            entry.CoordinatorId,
            entry.LocalTxId,
            entry.PrepareLsn,
            entry.TerminalLsn,
            entry.Phase,
            entry.PreparedPayload.ToArray(),
            entry.LockResources.ToArray(),
            entry.PreparedAtUtc,
            entry.ResolvedAtUtc);
    }
}
