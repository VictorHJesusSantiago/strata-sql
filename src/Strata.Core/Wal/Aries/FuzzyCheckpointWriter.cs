using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using Strata.Core.Storage;

namespace Strata.Core.Wal.Aries;

public sealed record FuzzyCheckpointPayload(
    long BeginCheckpointLsn,
    long EndCheckpointLsn,
    IReadOnlyList<AriesTransactionEntry> ActiveTransactions,
    IReadOnlyList<AriesDirtyPageEntry> DirtyPages,
    long MinDirtyPageRecLsn,
    long MinActiveTransactionLsn,
    long SafeTruncationLsn,
    DateTimeOffset CapturedUtc);

public sealed record MasterCheckpointRecord(
    long LastBeginCheckpointLsn,
    long LastEndCheckpointLsn,
    long SafeTruncationLsn,
    int ActiveTransactionCount,
    int DirtyPageCount);

public sealed record FuzzyCheckpointPair(
    AriesLogRecord BeginRecord,
    AriesLogRecord EndRecord,
    FuzzyCheckpointPayload Payload);

/// <summary>
/// Emite e serializa pares de checkpoint fuzzy (BeginCheckpoint / EndCheckpoint) no modelo ARIES
/// sem bloquear transações concorrentes e calcula o piso seguro de truncamento do WAL.
/// </summary>
public sealed class FuzzyCheckpointWriter
{
    public const uint BinaryMagic = 0x31434641u;
    public const int BinaryFormatVersion = 1;
    private const int HeaderBytes = 64;
    private const int TxRecordBytes = 37;
    private const int DirtyPageRecordBytes = 24;
    private const int TrailerChecksumBytes = 4;

    private readonly List<FuzzyCheckpointPayload> _completedHistory = new();
    private long? _pendingBeginCheckpointLsn;
    private MasterCheckpointRecord? _masterRecord;

    public bool HasPendingCheckpoint => _pendingBeginCheckpointLsn.HasValue;
    public long? PendingBeginCheckpointLsn => _pendingBeginCheckpointLsn;
    public MasterCheckpointRecord? MasterRecord => _masterRecord;
    public int CompletedCheckpointCount => _completedHistory.Count;
    public IReadOnlyList<FuzzyCheckpointPayload> CompletedHistory => _completedHistory;

    public AriesLogRecord BeginFuzzyCheckpoint(long beginCheckpointLsn)
    {
        if (beginCheckpointLsn <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(beginCheckpointLsn), "Checkpoint LSN must be positive.");
        }
        if (_pendingBeginCheckpointLsn.HasValue)
        {
            throw new StrataStorageException(
                "ST7004",
                $"Já existe um BeginCheckpoint pendente no LSN {_pendingBeginCheckpointLsn.Value}.");
        }
        if (_masterRecord is not null && beginCheckpointLsn <= _masterRecord.LastEndCheckpointLsn)
        {
            throw new StrataStorageException(
                "ST7004",
                $"LSN do novo BeginCheckpoint ({beginCheckpointLsn}) deve ser maior que o último EndCheckpoint ({_masterRecord.LastEndCheckpointLsn}).");
        }

        _pendingBeginCheckpointLsn = beginCheckpointLsn;
        return AriesLogRecord.BeginCheckpoint(beginCheckpointLsn);
    }

    public (AriesLogRecord EndRecord, FuzzyCheckpointPayload Payload) EndFuzzyCheckpoint(
        long endCheckpointLsn,
        TransactionTableSnapshot transactionTable,
        DirtyPageTableBuilder dirtyPageTable,
        DateTimeOffset? capturedUtc = null)
    {
        ArgumentNullException.ThrowIfNull(transactionTable);
        ArgumentNullException.ThrowIfNull(dirtyPageTable);

        if (!_pendingBeginCheckpointLsn.HasValue)
        {
            throw new StrataStorageException(
                "ST7004",
                "Não há BeginCheckpoint aberto para concluir o EndCheckpoint fuzzy.");
        }

        long beginLsn = _pendingBeginCheckpointLsn.Value;
        if (endCheckpointLsn <= beginLsn)
        {
            throw new ArgumentOutOfRangeException(
                nameof(endCheckpointLsn),
                $"EndCheckpoint LSN ({endCheckpointLsn}) must exceed BeginCheckpoint LSN ({beginLsn}).");
        }

        IReadOnlyList<AriesTransactionEntry> txSnapshot = transactionTable.TakeSnapshot();
        IReadOnlyList<AriesDirtyPageEntry> dptSnapshot = dirtyPageTable.BuildSnapshot();
        long minDirtyRecLsn = dirtyPageTable.GetRedoStartLsn() ?? endCheckpointLsn;
        long minActiveTxLsn = transactionTable.GetEarliestActiveLsn() ?? endCheckpointLsn;
        long safeFloor = ComputeSafeTruncationLsn(beginLsn, minDirtyRecLsn, minActiveTxLsn);
        DateTimeOffset timestamp = (capturedUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();

        FuzzyCheckpointPayload payload = new(
            beginLsn,
            endCheckpointLsn,
            txSnapshot,
            dptSnapshot,
            minDirtyRecLsn,
            minActiveTxLsn,
            safeFloor,
            timestamp);

        byte[] serialized = SerializePayload(payload);
        AriesLogRecord endRecord = AriesLogRecord.EndCheckpoint(endCheckpointLsn, serialized);

        _pendingBeginCheckpointLsn = null;
        _masterRecord = new MasterCheckpointRecord(
            beginLsn,
            endCheckpointLsn,
            safeFloor,
            txSnapshot.Count,
            dptSnapshot.Count);
        _completedHistory.Add(payload);

        return (endRecord, payload);
    }

    public FuzzyCheckpointPair WriteFullFuzzyCheckpoint(
        long beginCheckpointLsn,
        long endCheckpointLsn,
        TransactionTableSnapshot transactionTable,
        DirtyPageTableBuilder dirtyPageTable,
        DateTimeOffset? capturedUtc = null)
    {
        AriesLogRecord beginRecord = BeginFuzzyCheckpoint(beginCheckpointLsn);
        (AriesLogRecord endRecord, FuzzyCheckpointPayload payload) = EndFuzzyCheckpoint(
            endCheckpointLsn,
            transactionTable,
            dirtyPageTable,
            capturedUtc);
        return new FuzzyCheckpointPair(beginRecord, endRecord, payload);
    }

    public bool CancelPendingCheckpoint()
    {
        if (!_pendingBeginCheckpointLsn.HasValue)
        {
            return false;
        }
        _pendingBeginCheckpointLsn = null;
        return true;
    }

    public bool CanSafelyTruncateThrough(long targetLsn)
    {
        if (targetLsn < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(targetLsn), "Target LSN cannot be negative.");
        }
        if (_masterRecord is null)
        {
            return false;
        }
        return targetLsn < _masterRecord.SafeTruncationLsn;
    }

    public static long ComputeSafeTruncationLsn(
        long beginCheckpointLsn,
        long minDirtyPageRecLsn,
        long minActiveTransactionLsn)
    {
        if (beginCheckpointLsn <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(beginCheckpointLsn), "BeginCheckpoint LSN must be positive.");
        }
        if (minDirtyPageRecLsn <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minDirtyPageRecLsn), "Min dirty RecLSN must be positive.");
        }
        if (minActiveTransactionLsn <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minActiveTransactionLsn), "Min active transaction LSN must be positive.");
        }

        return Math.Min(beginCheckpointLsn, Math.Min(minDirtyPageRecLsn, minActiveTransactionLsn));
    }

    public static byte[] SerializePayload(FuzzyCheckpointPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        int txCount = payload.ActiveTransactions.Count;
        int dptCount = payload.DirtyPages.Count;
        int totalBytes = HeaderBytes + (txCount * TxRecordBytes) + (dptCount * DirtyPageRecordBytes) + TrailerChecksumBytes;
        byte[] buffer = new byte[totalBytes];

        Span<byte> span = buffer.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(0, 4), BinaryMagic);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(4, 4), BinaryFormatVersion);
        BinaryPrimitives.WriteInt64LittleEndian(span.Slice(8, 8), payload.BeginCheckpointLsn);
        BinaryPrimitives.WriteInt64LittleEndian(span.Slice(16, 8), payload.EndCheckpointLsn);
        BinaryPrimitives.WriteInt64LittleEndian(span.Slice(24, 8), payload.MinDirtyPageRecLsn);
        BinaryPrimitives.WriteInt64LittleEndian(span.Slice(32, 8), payload.MinActiveTransactionLsn);
        BinaryPrimitives.WriteInt64LittleEndian(span.Slice(40, 8), payload.SafeTruncationLsn);
        BinaryPrimitives.WriteInt64LittleEndian(span.Slice(48, 8), payload.CapturedUtc.UtcTicks);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(56, 4), txCount);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(60, 4), dptCount);

        int pos = HeaderBytes;
        foreach (AriesTransactionEntry tx in payload.ActiveTransactions)
        {
            BinaryPrimitives.WriteInt64LittleEndian(span.Slice(pos, 8), tx.TransactionId);
            span[pos + 8] = (byte)tx.Status;
            BinaryPrimitives.WriteInt64LittleEndian(span.Slice(pos + 9, 8), tx.FirstLsn);
            BinaryPrimitives.WriteInt64LittleEndian(span.Slice(pos + 17, 8), tx.LastLsn);
            BinaryPrimitives.WriteInt64LittleEndian(span.Slice(pos + 25, 8), tx.UndoNextLsn);
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(pos + 33, 4), tx.OperationCount);
            pos += TxRecordBytes;
        }

        foreach (AriesDirtyPageEntry page in payload.DirtyPages)
        {
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(pos, 4), page.PageId.Value);
            BinaryPrimitives.WriteInt64LittleEndian(span.Slice(pos + 4, 8), page.RecLsn);
            BinaryPrimitives.WriteInt64LittleEndian(span.Slice(pos + 12, 8), page.LastUpdateLsn);
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(pos + 20, 4), page.MutationCount);
            pos += DirtyPageRecordBytes;
        }

        uint crc = ComputeFnv1a(span.Slice(0, pos));
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(pos, 4), crc);
        return buffer;
    }

    public static FuzzyCheckpointPayload DeserializePayload(ReadOnlySpan<byte> data)
    {
        if (data.Length < HeaderBytes + TrailerChecksumBytes)
        {
            throw new StrataStorageException(
                "ST7005",
                $"Payload de EndCheckpoint truncado ({data.Length} bytes).");
        }

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(0, 4));
        if (magic != BinaryMagic)
        {
            throw new StrataStorageException("ST7005", "Assinatura mágica inválida no payload de EndCheckpoint.");
        }

        int version = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(4, 4));
        if (version != BinaryFormatVersion)
        {
            throw new StrataStorageException("ST7005", $"Versão de payload de checkpoint não suportada: {version}.");
        }

        long beginLsn = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(8, 8));
        long endLsn = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(16, 8));
        long minDirtyRecLsn = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(24, 8));
        long minActiveTxLsn = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(32, 8));
        long safeTruncationLsn = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(40, 8));
        long utcTicks = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(48, 8));
        int txCount = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(56, 4));
        int dptCount = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(60, 4));

        if (txCount < 0 || dptCount < 0)
        {
            throw new StrataStorageException("ST7005", "Contagens negativas no payload de EndCheckpoint.");
        }

        long expectedLen = HeaderBytes + ((long)txCount * TxRecordBytes) + ((long)dptCount * DirtyPageRecordBytes) + TrailerChecksumBytes;
        if (data.Length != expectedLen)
        {
            throw new StrataStorageException(
                "ST7005",
                $"Tamanho inconsistente de payload EndCheckpoint: esperado={expectedLen}, atual={data.Length}.");
        }

        int checksumOffset = data.Length - TrailerChecksumBytes;
        uint storedCrc = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(checksumOffset, 4));
        uint actualCrc = ComputeFnv1a(data.Slice(0, checksumOffset));
        if (storedCrc != actualCrc)
        {
            throw new StrataStorageException("ST7005", "Checksum inválido no payload de EndCheckpoint.");
        }

        int pos = HeaderBytes;
        List<AriesTransactionEntry> txEntries = new(txCount);
        for (int i = 0; i < txCount; i++)
        {
            long txId = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(pos, 8));
            AriesTransactionStatus status = (AriesTransactionStatus)data[pos + 8];
            if (status is not (AriesTransactionStatus.Running
                or AriesTransactionStatus.Committing
                or AriesTransactionStatus.Aborting))
            {
                throw new StrataStorageException("ST7005", $"Estado de transação inválido ({data[pos + 8]}) no checkpoint.");
            }
            long firstLsn = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(pos + 9, 8));
            long lastLsn = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(pos + 17, 8));
            long undoNextLsn = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(pos + 25, 8));
            int opCount = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos + 33, 4));
            if (opCount < 0)
            {
                throw new StrataStorageException("ST7005", "Contagem negativa de operações no payload de checkpoint.");
            }
            txEntries.Add(new AriesTransactionEntry(txId, status, firstLsn, lastLsn, undoNextLsn, opCount));
            pos += TxRecordBytes;
        }

        List<AriesDirtyPageEntry> dptEntries = new(dptCount);
        for (int i = 0; i < dptCount; i++)
        {
            PageId pageId = new(BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos, 4)));
            long recLsn = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(pos + 4, 8));
            long lastUpdateLsn = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(pos + 12, 8));
            int mutationCount = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos + 20, 4));
            dptEntries.Add(new AriesDirtyPageEntry(pageId, recLsn, lastUpdateLsn, mutationCount));
            pos += DirtyPageRecordBytes;
        }

        return new FuzzyCheckpointPayload(
            beginLsn,
            endLsn,
            txEntries,
            dptEntries,
            minDirtyRecLsn,
            minActiveTxLsn,
            safeTruncationLsn,
            new DateTimeOffset(utcTicks, TimeSpan.Zero));
    }

    public FuzzyCheckpointPair? FindLatestCompleteCheckpoint(IReadOnlyList<AriesLogRecord> logRecords)
    {
        ArgumentNullException.ThrowIfNull(logRecords);
        for (int endIdx = logRecords.Count - 1; endIdx >= 0; endIdx--)
        {
            AriesLogRecord endRecord = logRecords[endIdx];
            if (endRecord.Type != AriesLogRecordType.EndCheckpoint)
            {
                continue;
            }

            FuzzyCheckpointPayload payload = DeserializePayload(endRecord.AfterImage);
            if (payload.EndCheckpointLsn != endRecord.Lsn)
            {
                throw new StrataStorageException(
                    "ST7005",
                    $"EndCheckpoint LSN divergente no WAL ({endRecord.Lsn} vs {payload.EndCheckpointLsn}).");
            }

            for (int beginIdx = endIdx - 1; beginIdx >= 0; beginIdx--)
            {
                AriesLogRecord candidateBegin = logRecords[beginIdx];
                if (candidateBegin.Type == AriesLogRecordType.BeginCheckpoint &&
                    candidateBegin.Lsn == payload.BeginCheckpointLsn)
                {
                    return new FuzzyCheckpointPair(candidateBegin, endRecord, payload);
                }
            }
        }

        return null;
    }

    private static uint ComputeFnv1a(ReadOnlySpan<byte> data)
    {
        uint hash = 2166136261u;
        foreach (byte b in data)
        {
            hash ^= b;
            hash *= 16777619u;
        }
        return hash;
    }
}
